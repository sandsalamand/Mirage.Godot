using System;
using System.Collections.Generic;
using Mirage.Logging;
using Mirage.SocketLayer;

namespace Mirage.WebSockets
{
    /// <summary>
    /// Mirage client socket over one WebSocket. Works the same in a browser (Godot's WebSocketPeer is the browser's
    /// WebSocket there) as on desktop.
    /// <para>
    /// Packets Peer sends before the WebSocket is open (its connect requests) wait and go out once it opens. If the
    /// WebSocket can't connect, Peer gets a ConnectionRejected with <see cref="RejectReason.ConnectFailed"/> at once
    /// (or after <c>connectTimeout</c>); if it closes later, a disconnect (see <see cref="WebSocketProtocol"/>).
    /// </para>
    /// </summary>
    internal sealed class WebSocketClientSocket : ISocket
    {
        private static readonly ILogger logger = LogFactory.GetLogger("Mirage.WebSockets.WebSocketClientSocket");

        /// <summary>Packets kept while connecting: Peer resends its connect request until it's answered, one is enough</summary>
        private const int MaxPendingSends = 8;

        /// <summary>Opens a WebSocket to a URL, or returns null and why not</summary>
        public delegate IWebSocket ConnectFunc(string url, out string error);

        private readonly ConnectFunc _connect;
        private readonly WebSocketCloser _closer;
        private readonly WebSocketLimits _limits;
        private readonly double _connectTimeout;

        private WebSocketConnection _connection;
        /// <summary>the WebSocket went to the closer: the socket is done with it</summary>
        private bool _handedOver;
        private readonly List<byte[]> _pending = new List<byte[]>();
        private readonly Queue<ReceivedPacket> _received = new Queue<ReceivedPacket>();

        public WebSocketClientSocket(ConnectFunc connect, WebSocketCloser closer, WebSocketLimits limits, double connectTimeout)
        {
            _connect = connect;
            _closer = closer;
            _limits = limits;
            _connectTimeout = connectTimeout;
        }

        public void Bind(IEndPoint endPoint) => throw new NotSupportedException("A client socket doesn't listen");

        public void Connect(IEndPoint endPoint)
        {
            var webSocketEndPoint = (WebSocketEndPoint)endPoint;
            if (logger.LogEnabled()) logger.Log($"WebSocket client: connecting to {webSocketEndPoint.Url}");
            var socket = _connect(webSocketEndPoint.Url, out var error);
            if (socket == null)
            {
                if (logger.WarnEnabled()) logger.LogWarning($"WebSocket client: can't connect to {webSocketEndPoint.Url}: {error}");
                // Poll tells Peer, as for any connection that never opens
                socket = new FailedWebSocket();
            }
            _connection = new WebSocketConnection(socket, webSocketEndPoint, _limits);
        }

        public void Close()
        {
            if (_connection != null && !_handedOver)
                HandOver(WebSocketProtocol.CloseNormal, "", 0);
            _pending.Clear();
            _received.Clear();
        }

        private void HandOver(int code, string reason, double waitForServer)
        {
            _handedOver = true;
            _closer.Close(_connection.Socket, _connection.ToString(), code, reason, waitForServer);
        }

        public bool Poll()
        {
            if (_received.Count > 0)
                return true;
            if (_connection == null || _handedOver)
                return false;

            var connection = _connection;
            connection.Socket.Poll();
            var state = connection.Socket.State;

            if (state == WebSocketState.Open && !connection.Opened)
            {
                connection.Opened = true;
                if (logger.LogEnabled()) logger.Log($"WebSocket client: connected to {connection}");
                foreach (var packet in _pending)
                {
                    if (!SendNow(packet))
                        break;
                }
                _pending.Clear();
                if (_handedOver)
                    return _received.Count > 0;
            }

            if (connection.Opened)
            {
                // also after the WebSocket closed: a browser keeps what arrived before the close
                var problem = connection.Read(_received, out var reason);
                if (problem != null)
                {
                    if (logger.WarnEnabled()) logger.LogWarning($"WebSocket client: the server sent {problem}. Disconnecting.");
                    End(reason, $"{reason}");
                    return _received.Count > 0;
                }
            }

            switch (state)
            {
                case WebSocketState.Connecting:
                    if (Clock.Now - connection.CreatedAt > _connectTimeout)
                    {
                        if (logger.WarnEnabled()) logger.LogWarning($"WebSocket client: {connection} didn't open in {_connectTimeout}s");
                        Closed(-1);
                    }
                    break;

                case WebSocketState.Open:
                    break;

                default:
                    if (!connection.Opened)
                    {
                        if (logger.WarnEnabled()) logger.LogWarning($"WebSocket client: could not connect to {connection}: {WebSocketProtocol.DescribeClose(connection.Socket)}");
                    }
                    else if (logger.LogEnabled())
                    {
                        logger.Log($"WebSocket client: {connection} {WebSocketProtocol.DescribeClose(connection.Socket)}");
                    }
                    Closed(connection.Socket.CloseCode);
                    break;
            }
            return _received.Count > 0;
        }

        /// <summary>The WebSocket closed or never opened: tell Peer (a reject or a disconnect, decided when Peer takes it)</summary>
        private void Closed(int closeCode)
        {
            _connection.CloseCode = closeCode;
            if (!_connection.MirageEnded)
            {
                _connection.MirageEnded = true;
                _received.Enqueue(new ReceivedPacket(_connection, null, 0, closed: true));
            }
            HandOver(WebSocketProtocol.CloseNormal, "", 0);
        }

        /// <summary>Ends a connection the socket can't keep: tells Peer, and closes with the reason's code so the server gets it too</summary>
        private void End(DisconnectReason reason, string text)
        {
            if (!_connection.MirageEnded)
            {
                var command = _connection.MirageConnected
                    ? WebSocketProtocol.Command(Commands.Disconnect, (byte)reason)
                    : WebSocketProtocol.Command(Commands.ConnectionRejected, (byte)RejectReason.ConnectFailed);
                _received.Enqueue(new ReceivedPacket(_connection, command, 0));
            }
            _connection.MirageEnded = true;
            HandOver(WebSocketProtocol.CloseDisconnectBase + (int)reason, text, 0);
        }

        public int Receive(byte[] buffer, out IEndPoint endPoint)
        {
            var packet = _received.Dequeue();
            var connection = packet.Connection;
            endPoint = connection.EndPoint;

            var data = packet.Closed
                ? WebSocketProtocol.ClosedCommand(connection.MirageConnected, connection.CloseCode)
                : packet.Data;
            var span = new ReadOnlySpan<byte>(data, packet.Offset, data.Length - packet.Offset);

            if (!packet.Closed)
            {
                if (WebSocketProtocol.IsCommand(span, Commands.ConnectionAccepted))
                {
                    connection.MirageConnected = true;
                }
                else if (WebSocketProtocol.IsCommand(span, Commands.Disconnect) || WebSocketProtocol.IsCommand(span, Commands.ConnectionRejected))
                {
                    // the server ended it: Peer handles the packet, and the WebSocket closes now (the server waits for that)
                    connection.MirageEnded = true;
                    if (!_handedOver)
                        HandOver(WebSocketProtocol.CloseNormal, "", 0);
                }
            }

            span.CopyTo(buffer);
            return span.Length;
        }

        public void Send(IEndPoint endPoint, byte[] packet, int length)
        {
            if (_connection == null || _handedOver)
                return;

            if (!_connection.Opened)
            {
                if (_connection.Socket.State == WebSocketState.Connecting && _pending.Count < MaxPendingSends)
                {
                    var copy = new ReadOnlySpan<byte>(packet, 0, length).ToArray();
                    if (!_pending.Exists(p => p.AsSpan().SequenceEqual(copy)))
                        _pending.Add(copy);
                }
                return;
            }

            SendNow(new ReadOnlySpan<byte>(packet, 0, length));
        }

        /// <returns>false if the connection ended</returns>
        private bool SendNow(ReadOnlySpan<byte> packet)
        {
            var result = _connection.Send(packet);
            if (result == SendResult.BufferFull || result == SendResult.Failed)
            {
                if (logger.WarnEnabled())
                {
                    logger.LogWarning(result == SendResult.BufferFull
                        ? $"WebSocket client: the server isn't reading: {_connection.Socket.BufferedAmount} bytes are queued (SendBufferSize {_limits.SendBufferSize}). Disconnecting."
                        : $"WebSocket client: sending failed ({WebSocketProtocol.DescribeClose(_connection.Socket)}). Disconnecting.");
                }
                End(DisconnectReason.ConnectionLost, "send buffer full");
                return false;
            }
            if (result != SendResult.Sent)
                return true;

            if (WebSocketProtocol.IsCommand(packet, Commands.Disconnect))
            {
                // Mirage disconnected: wait for the server to close (it does when it gets the packet), then close with the reason
                _connection.MirageEnded = true;
                HandOver(WebSocketProtocol.CloseDisconnectBase + WebSocketProtocol.ReasonOf(packet), "", WebSocketProtocol.CloseWait);
                return false;
            }
            return true;
        }

        /// <summary>Stands in for a WebSocket that couldn't even start connecting (eg an invalid URL)</summary>
        private sealed class FailedWebSocket : IWebSocket
        {
            public WebSocketState State => WebSocketState.Closed;
            public void Poll() { }
            public int AvailablePackets => 0;
            public byte[] ReceivePacket() => throw new InvalidOperationException();
            public bool Send(ReadOnlySpan<byte> message) => false;
            public int BufferedAmount => 0;
            public void Close(int code, string reason) { }
            public int CloseCode => -1;
            public string CloseReason => "";
            public void Dispose() { }
        }
    }
}
