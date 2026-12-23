using System;
using System.Collections.Generic;
using System.Diagnostics;
using Mirage.Logging;
using Mirage.SocketLayer;

namespace Mirage.WebSockets
{
    /// <summary>
    /// How Mirage packets travel over a WebSocket, and what a closed WebSocket tells Mirage.
    /// <list type="bullet">
    /// <item>One binary WebSocket message carries one Mirage packet, after a 2 byte sequence number (little endian, from 0,
    /// one per message, each direction). WebSocket is reliable and ordered, so a gap only happens if a WebSocket
    /// implementation dropped a message: the browser's does when its inbound buffer is full (a page that stalls). With
    /// <see cref="Config.DisableReliableLayer"/> Mirage has no sequence of its own to notice that, so the receiver checks
    /// this one and ends the connection on a gap instead of carrying on with messages missing.</item>
    /// <item>A side whose Mirage disconnects (or rejects) a connection sends the disconnect (or reject) packet, waits for
    /// the other side to close the WebSocket, and closes it itself after <see cref="CloseWait"/> seconds, with code 4000 +
    /// the <see cref="DisconnectReason"/> (or 4100 + the <see cref="RejectReason"/>). A side that receives a disconnect or
    /// reject packet closes the WebSocket with 1000. Waiting for the receiver to close matters: messages that arrive in
    /// the same poll as a close frame can't be read from Godot's WebSocketPeer.</item>
    /// <item>A WebSocket that closes or fails before Mirage ended the connection becomes a disconnect command for Peer
    /// (a reject while Mirage is still connecting): its reason from a 40xx/41xx code, RequestedByRemotePeer for a normal
    /// close (1000, or 1001: a browser tab closing), ConnectionLost (ConnectFailed while connecting) for anything else.</item>
    /// </list>
    /// </summary>
    internal static class WebSocketProtocol
    {
        public const int HeaderSize = 2;

        public const int CloseNormal = 1000;
        public const int CloseGoingAway = 1001;
        public const int ClosePolicyViolation = 1008;
        public const int CloseDisconnectBase = 4000;
        public const int CloseRejectBase = 4100;

        /// <summary>Seconds a side that ended a connection waits for the other side to close it, before closing it itself</summary>
        public const double CloseWait = 2;
        /// <summary>Seconds a closing WebSocket gets to finish the close handshake (and to send what is queued) before it is dropped</summary>
        public const double CloseTimeout = 3;

        public static byte[] Command(Commands command, byte reason) => new[] { (byte)PacketType.Command, (byte)command, reason };

        /// <summary>Is <paramref name="packet"/> a command, and which</summary>
        public static bool IsCommand(ReadOnlySpan<byte> packet, Commands command)
            => packet.Length >= 2 && packet[0] == (byte)PacketType.Command && packet[1] == (byte)command;

        /// <summary>The reason byte of a disconnect or reject command (0, None, if it has none)</summary>
        public static byte ReasonOf(ReadOnlySpan<byte> packet) => packet.Length >= 3 ? packet[2] : (byte)0;

        /// <summary>What Peer should be told when a connection's WebSocket closed before Mirage ended it</summary>
        public static byte[] ClosedCommand(bool mirageConnected, int closeCode)
        {
            if (!mirageConnected)
            {
                var reject = closeCode >= CloseRejectBase && closeCode < CloseRejectBase + 100
                    ? (byte)(closeCode - CloseRejectBase)
                    : (byte)RejectReason.ConnectFailed;
                return Command(Commands.ConnectionRejected, reject);
            }

            DisconnectReason reason;
            if (closeCode >= CloseDisconnectBase && closeCode < CloseDisconnectBase + 100)
                reason = (DisconnectReason)(closeCode - CloseDisconnectBase);
            else if (closeCode == CloseNormal || closeCode == CloseGoingAway)
                reason = DisconnectReason.RequestedByRemotePeer;
            else
                reason = DisconnectReason.ConnectionLost;
            return Command(Commands.Disconnect, (byte)reason);
        }

        public static string DescribeClose(IWebSocket socket)
        {
            var code = socket.CloseCode;
            var reason = socket.CloseReason;
            if (code < 0)
                return "closed without a close frame (connection refused, dropped or failed)";
            return string.IsNullOrEmpty(reason) ? $"closed with code {code}" : $"closed with code {code} ({reason})";
        }
    }

    internal static class Clock
    {
        private static readonly Stopwatch stopwatch = Stopwatch.StartNew();
        public static double Now => stopwatch.Elapsed.TotalSeconds;
    }

    internal readonly struct WebSocketLimits
    {
        public readonly int MaxPacketSize;
        /// <summary>Bytes a connection may have queued, beyond what the OS took, before a send ends it</summary>
        public readonly int SendBufferSize;
        /// <summary>Messages a connection may have queued before a send ends it (WebSocketPeer.MaxQueuedPackets)</summary>
        public readonly int MaxQueuedPackets;

        public WebSocketLimits(int maxPacketSize, int sendBufferSize, int maxQueuedPackets)
        {
            MaxPacketSize = maxPacketSize;
            SendBufferSize = sendBufferSize;
            MaxQueuedPackets = maxQueuedPackets;
        }
    }

    /// <summary>A packet for Peer: a received message (after its header), or a command the socket made</summary>
    internal readonly struct ReceivedPacket
    {
        public readonly WebSocketConnection Connection;
        public readonly byte[] Data;
        public readonly int Offset;
        /// <summary>The WebSocket closed: the command is made when Peer takes it, from the connection's state then</summary>
        public readonly bool Closed;

        public ReceivedPacket(WebSocketConnection connection, byte[] data, int offset, bool closed = false)
        {
            Connection = connection;
            Data = data;
            Offset = offset;
            Closed = closed;
        }
    }

    internal enum SendResult
    {
        Sent,
        /// <summary>the connection isn't open: dropped, as UDP would</summary>
        NotOpen,
        /// <summary>the other side doesn't read fast enough: the connection must end</summary>
        BufferFull,
        Failed,
    }

    /// <summary>
    /// One WebSocket carrying one Mirage connection, either side: the framing (<see cref="WebSocketProtocol"/>), send
    /// limits, and what Mirage has done with it so far.
    /// </summary>
    internal sealed class WebSocketConnection
    {
        public readonly IWebSocket Socket;
        public readonly WebSocketEndPoint EndPoint;
        public readonly double CreatedAt = Clock.Now;

        /// <summary>The WebSocket has been open (client: queued sends went out)</summary>
        public bool Opened;
        /// <summary>Server: Mirage accepted it (ConnectionAccepted went out). Client: Mirage got ConnectionAccepted.</summary>
        public bool MirageConnected;
        /// <summary>Mirage ended the connection (a disconnect or reject went through, or the socket told Peer it closed): nothing more goes to Peer for it</summary>
        public bool MirageEnded;
        /// <summary>The close code the WebSocket closed with (-1: none), kept once it closed: the closer frees the WebSocket</summary>
        public int CloseCode = -1;

        private readonly WebSocketLimits _limits;
        private readonly byte[] _sendBuffer;
        private ushort _sendSequence;
        private ushort _receiveSequence;
        private int _sentSinceDrained;

        public WebSocketConnection(IWebSocket socket, WebSocketEndPoint endPoint, WebSocketLimits limits)
        {
            Socket = socket;
            EndPoint = endPoint;
            _limits = limits;
            _sendBuffer = new byte[limits.MaxPacketSize + WebSocketProtocol.HeaderSize];
        }

        public override string ToString() => EndPoint.ToString();

        public SendResult Send(ReadOnlySpan<byte> packet)
        {
            if (Socket.State != WebSocketState.Open)
                return SendResult.NotOpen;

            var size = packet.Length + WebSocketProtocol.HeaderSize;
            // WebSocketPeer prints an engine error when its queue is full, so check its limits first. It doesn't tell how
            // many messages are queued, only bytes: count the sends since the queue was last empty.
            var buffered = Socket.BufferedAmount;
            if (buffered == 0)
                _sentSinceDrained = 0;
            if (buffered + size > _limits.SendBufferSize || _sentSinceDrained + 1 >= _limits.MaxQueuedPackets)
                return SendResult.BufferFull;

            _sendBuffer[0] = (byte)_sendSequence;
            _sendBuffer[1] = (byte)(_sendSequence >> 8);
            packet.CopyTo(_sendBuffer.AsSpan(WebSocketProtocol.HeaderSize));
            if (!Socket.Send(new ReadOnlySpan<byte>(_sendBuffer, 0, size)))
                return SendResult.Failed;

            _sendSequence++;
            _sentSinceDrained++;
            return SendResult.Sent;
        }

        /// <summary>
        /// Moves the messages that arrived into <paramref name="queue"/> (none once Mirage ended the connection; they are
        /// read and dropped).
        /// <para>Not only while open: a browser's WebSocket still has the messages that arrived before its close (Godot's
        /// desktop WebSocketPeer has none once it isn't open).</para>
        /// </summary>
        /// <returns>null, or what was wrong with a message: the connection must end with <paramref name="reason"/></returns>
        public string Read(Queue<ReceivedPacket> queue, out DisconnectReason reason)
        {
            reason = DisconnectReason.None;
            while (Socket.AvailablePackets > 0)
            {
                var data = Socket.ReceivePacket();
                if (data.Length <= WebSocketProtocol.HeaderSize || data.Length > _limits.MaxPacketSize + WebSocketProtocol.HeaderSize)
                {
                    reason = DisconnectReason.InvalidPacket;
                    return $"a {data.Length} byte message (a packet must be 1 to {_limits.MaxPacketSize} bytes, after the {WebSocketProtocol.HeaderSize} byte header)";
                }

                var sequence = (ushort)(data[0] | (data[1] << 8));
                if (sequence != _receiveSequence)
                {
                    reason = DisconnectReason.ConnectionLost;
                    return $"message {sequence} where {_receiveSequence} was next: {(ushort)(sequence - _receiveSequence)} message(s) lost, so the connection can't go on (a browser drops what doesn't fit its inbound buffer)";
                }
                _receiveSequence++;

                if (!MirageEnded)
                    queue.Enqueue(new ReceivedPacket(this, data, WebSocketProtocol.HeaderSize));
            }
            return null;
        }
    }

    /// <summary>
    /// Takes over WebSockets Mirage is done with, and closes them as <see cref="WebSocketProtocol"/> says: waits for the
    /// other side to close (or until it's time to close), closes, waits for the close handshake, then frees them.
    /// <para>Owned and updated (every frame) by the <see cref="WebSocketSocketFactory"/>, so closing goes on after the
    /// socket that made the connection is closed.</para>
    /// </summary>
    internal sealed class WebSocketCloser : IDisposable
    {
        private static readonly ILogger logger = LogFactory.GetLogger("Mirage.WebSockets.WebSocketCloser");

        private sealed class Closing
        {
            public IWebSocket Socket;
            public string Name;
            public int Code;
            public string Reason;
            /// <summary>close once the queue is sent, from this time</summary>
            public double CloseAt;
            /// <summary>close from this time even if messages are still queued</summary>
            public double ForceCloseAt;
            /// <summary>set once closing: drop the connection at this time if the handshake hasn't finished</summary>
            public double DropAt = double.MaxValue;
        }

        private readonly List<Closing> _closing = new List<Closing>();
        private bool _disposed;

        public int Count => _closing.Count;

        /// <summary>
        /// Closes <paramref name="socket"/> with <paramref name="code"/>: after <paramref name="waitForOtherSide"/> seconds
        /// unless the other side closes first, and once what is queued has been sent.
        /// </summary>
        public void Close(IWebSocket socket, string name, int code, string reason, double waitForOtherSide)
        {
            if (_disposed || socket.State == WebSocketState.Connecting)
            {
                // nothing to say to a WebSocket that isn't open yet
                socket.Dispose();
                return;
            }

            var now = Clock.Now;
            var closing = new Closing
            {
                Socket = socket,
                Name = name,
                Code = code,
                Reason = reason,
                CloseAt = now + waitForOtherSide,
                ForceCloseAt = now + waitForOtherSide + WebSocketProtocol.CloseTimeout,
            };
            // closing now is the common case (the other side ended it): don't wait for the next frame
            if (!Update(closing, now))
                _closing.Add(closing);
        }

        public void Update()
        {
            var now = Clock.Now;
            for (var i = _closing.Count - 1; i >= 0; i--)
            {
                var closing = _closing[i];
                closing.Socket.Poll();
                if (Update(closing, now))
                    _closing.RemoveAt(i);
            }
        }

        /// <returns>true once it's freed</returns>
        private bool Update(Closing closing, double now)
        {
            var socket = closing.Socket;
            // read and drop what still arrives, or wslay stops reading once the buffer is full and never sees the close frame
            while (socket.State == WebSocketState.Open && socket.AvailablePackets > 0)
            {
                var data = socket.ReceivePacket();
                // the other side ended it too (both disconnected at once): it won't close first, so don't wait for it
                var packet = data.AsSpan(Math.Min(data.Length, WebSocketProtocol.HeaderSize));
                if (WebSocketProtocol.IsCommand(packet, Commands.Disconnect) || WebSocketProtocol.IsCommand(packet, Commands.ConnectionRejected))
                    closing.CloseAt = Math.Min(closing.CloseAt, now);
            }

            switch (socket.State)
            {
                case WebSocketState.Open:
                    if (now >= closing.CloseAt && (socket.BufferedAmount == 0 || now >= closing.ForceCloseAt))
                    {
                        if (logger.LogEnabled()) logger.Log($"Closing {closing.Name} with {closing.Code}");
                        socket.Close(closing.Code, closing.Reason);
                        closing.DropAt = now + WebSocketProtocol.CloseTimeout;
                    }
                    return false;

                case WebSocketState.Closing:
                    // our close, or the other side's (wslay answers it as it is polled)
                    if (closing.DropAt == double.MaxValue)
                        closing.DropAt = now + WebSocketProtocol.CloseTimeout;
                    if (now < closing.DropAt)
                        return false;
                    if (logger.LogEnabled()) logger.Log($"{closing.Name} didn't finish closing in {WebSocketProtocol.CloseTimeout}s, dropping it");
                    break;
            }

            socket.Dispose();
            return true;
        }

        /// <summary>Drops every connection still closing (the factory is leaving the tree)</summary>
        public void Dispose()
        {
            _disposed = true;
            foreach (var closing in _closing)
                closing.Socket.Dispose();
            _closing.Clear();
        }
    }
}
