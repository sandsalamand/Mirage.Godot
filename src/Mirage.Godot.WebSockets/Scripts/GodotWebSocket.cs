using System;
using Godot;

namespace Mirage.WebSockets
{
    internal enum WebSocketState
    {
        Connecting,
        Open,
        Closing,
        Closed,
    }

    /// <summary>
    /// One WebSocket, either side: what the Mirage sockets need from it. <see cref="GodotWebSocket"/> is Godot's
    /// WebSocketPeer; this is the seam for another implementation (eg System.Net.WebSockets in a browser build where
    /// WebSocketPeer isn't available).
    /// <para>Polled: nothing happens between calls to <see cref="Poll"/>, except that <see cref="Send"/> may write.</para>
    /// </summary>
    internal interface IWebSocket : IDisposable
    {
        WebSocketState State { get; }

        /// <summary>Does the handshake, reads what arrived and writes what is queued</summary>
        void Poll();

        /// <summary>Whole messages ready to read: 0 when there are none, or none can be read any more</summary>
        int AvailablePackets { get; }

        /// <summary>The next whole binary message. Only call while <see cref="AvailablePackets"/> &gt; 0.</summary>
        byte[] ReceivePacket();

        /// <summary>Queues one binary message, and writes as much as the connection takes. Only while open.</summary>
        /// <returns>false if the WebSocket refused it (its buffers are full, or it failed)</returns>
        bool Send(ReadOnlySpan<byte> message);

        /// <summary>Bytes queued that the connection hasn't taken yet</summary>
        int BufferedAmount { get; }

        /// <summary>Starts the close handshake with <paramref name="code"/>, or with -1 drops the connection now</summary>
        void Close(int code, string reason);

        /// <summary>The close code the other side sent, or -1 if the connection ended without one</summary>
        int CloseCode { get; }
        string CloseReason { get; }
    }

    /// <summary>Buffer sizes for a <see cref="GodotWebSocket"/></summary>
    internal readonly struct WebSocketBuffers
    {
        /// <summary>Largest message, and room for unread messages (WebSocketPeer.InboundBufferSize)</summary>
        public readonly int Inbound;
        /// <summary>Most bytes queued to send (WebSocketPeer.OutboundBufferSize)</summary>
        public readonly int Outbound;
        /// <summary>Most messages queued each way (WebSocketPeer.MaxQueuedPackets)</summary>
        public readonly int MaxQueuedPackets;

        public WebSocketBuffers(int inbound, int outbound, int maxQueuedPackets)
        {
            Inbound = inbound;
            Outbound = outbound;
            MaxQueuedPackets = maxQueuedPackets;
        }
    }

    /// <summary>
    /// Godot's WebSocketPeer: wslay over StreamPeerTCP (and StreamPeerTLS) on desktop and servers, the browser's WebSocket
    /// in a web export.
    /// <para>
    /// Things about it the sockets rely on or work around (Godot 4.5, modules/websocket/wsl_peer.cpp, emws_peer.cpp):
    /// put_packet queues the message and writes it to the TCP socket at once, as far as the OS takes it (what doesn't fit
    /// waits for the next poll), so a message sent in a tick leaves in that tick. Inbound, wslay stops reading from the
    /// socket while the inbound buffer is full, so nothing is lost on desktop. Messages that arrive in the same poll as the
    /// other side's close frame, or before an error, can't be read: get_available_packet_count is 0 once the state isn't
    /// OPEN, and an error close clears them. The browser's WebSocket drops a message that doesn't fit the inbound buffer.
    /// Sending while the queue is full prints an engine error, so callers check <see cref="BufferedAmount"/> first.
    /// </para>
    /// </summary>
    internal sealed class GodotWebSocket : IWebSocket
    {
        private readonly WebSocketPeer _peer;

        private GodotWebSocket(WebSocketPeer peer, WebSocketBuffers buffers)
        {
            _peer = peer;
            // a ring buffer of the next power of 2 above InboundBufferSize holds the unread messages; one below a power of 2
            // keeps it at that power instead of doubling
            _peer.InboundBufferSize = buffers.Inbound;
            _peer.OutboundBufferSize = buffers.Outbound;
            _peer.MaxQueuedPackets = buffers.MaxQueuedPackets;
        }

        /// <summary>Starts connecting to <paramref name="url"/></summary>
        /// <param name="error">why it couldn't start (then it returns null)</param>
        public static GodotWebSocket Connect(string url, TlsOptions tlsOptions, WebSocketBuffers buffers, out string error)
        {
            var socket = new GodotWebSocket(new WebSocketPeer(), buffers);
            var result = socket._peer.ConnectToUrl(url, tlsOptions);
            if (result != Error.Ok)
            {
                error = result.ToString();
                socket.Dispose();
                return null;
            }
            error = null;
            return socket;
        }

        /// <summary>The server side of a TCP (or TLS) connection a TCPServer accepted; does the handshake as it is polled</summary>
        public static GodotWebSocket Accept(StreamPeer stream, WebSocketBuffers buffers, out string error)
        {
            var socket = new GodotWebSocket(new WebSocketPeer(), buffers);
            var result = socket._peer.AcceptStream(stream);
            if (result != Error.Ok)
            {
                error = result.ToString();
                socket.Dispose();
                return null;
            }
            error = null;
            return socket;
        }

        public WebSocketState State => _peer.GetReadyState() switch
        {
            WebSocketPeer.State.Connecting => WebSocketState.Connecting,
            WebSocketPeer.State.Open => WebSocketState.Open,
            WebSocketPeer.State.Closing => WebSocketState.Closing,
            _ => WebSocketState.Closed,
        };

        public void Poll() => _peer.Poll();

        public int AvailablePackets => _peer.GetAvailablePacketCount();

        public byte[] ReceivePacket() => _peer.GetPacket();

        public bool Send(ReadOnlySpan<byte> message) => _peer.PutPacket(message) == Error.Ok;

        public int BufferedAmount => _peer.GetCurrentOutboundBufferedAmount();

        public void Close(int code, string reason) => _peer.Close(code, reason ?? "");

        public int CloseCode => _peer.GetCloseCode();

        public string CloseReason => _peer.GetCloseReason();

        public void Dispose()
        {
            if (_peer.GetReadyState() != WebSocketPeer.State.Closed)
                _peer.Close(-1, "");
            // free the native peer now: a wrapper left to the finalizer can be finalized while the engine shuts down
            _peer.Dispose();
        }
    }
}
