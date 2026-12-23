using System;
using System.Collections.Generic;
using Godot;
using Mirage.Logging;
using Mirage.SocketLayer;

namespace Mirage.WebSockets
{
    /// <summary>
    /// Mirage server socket over WebSockets: a TCPServer, and a WebSocketPeer for each connection it accepts.
    /// <para>
    /// Everything happens in <see cref="Poll"/> (accepting, handshakes, reading, noticing closed connections) and
    /// <see cref="Send"/>, on the main thread; there are no threads. See <see cref="WebSocketProtocol"/> for the framing
    /// and how closing works.
    /// </para>
    /// </summary>
    internal sealed class WebSocketServerSocket : ISocket
    {
        private static readonly ILogger logger = LogFactory.GetLogger("Mirage.WebSockets.WebSocketServerSocket");

        /// <summary>TCP connections accepted in one poll at most, so a flood of them can't take a whole frame</summary>
        private const int MaxAcceptsPerPoll = 16;

        private readonly WebSocketCloser _closer;
        private readonly WebSocketLimits _limits;
        private readonly WebSocketBuffers _buffers;
        private readonly TlsOptions _tlsOptions;
        private readonly double _handshakeTimeout;
        private readonly int _maxPendingHandshakes;

        private TcpServer _tcpServer;
        private WebSocketBindEndPoint _bindEndPoint;
        private int _nextConnectionId = 1;
        private readonly Dictionary<int, WebSocketConnection> _connections = new Dictionary<int, WebSocketConnection>();
        private readonly List<WebSocketConnection> _pollList = new List<WebSocketConnection>();
        private readonly Queue<ReceivedPacket> _received = new Queue<ReceivedPacket>();
        private double _lastRefusedLog = double.MinValue;
        private int _refusedSinceLog;

        /// <param name="tlsOptions">null for plain ws://, or TLSOptions.Server for wss://</param>
        public WebSocketServerSocket(WebSocketCloser closer, WebSocketLimits limits, WebSocketBuffers buffers, TlsOptions tlsOptions, double handshakeTimeout, int maxPendingHandshakes)
        {
            _closer = closer;
            _limits = limits;
            _buffers = buffers;
            _tlsOptions = tlsOptions;
            _handshakeTimeout = handshakeTimeout;
            _maxPendingHandshakes = maxPendingHandshakes;
        }

        public void Bind(IEndPoint endPoint)
        {
            _bindEndPoint = (WebSocketBindEndPoint)endPoint;
            _tcpServer = new TcpServer();
            var error = _tcpServer.Listen((ushort)_bindEndPoint.Port, _bindEndPoint.BindAddress);
            if (error != Error.Ok)
            {
                _tcpServer.Dispose();
                _tcpServer = null;
                throw new InvalidOperationException($"WebSocket server could not listen on {_bindEndPoint}: {error}{(error == Error.AlreadyInUse ? " (is another server using the port?)" : "")}");
            }
            if (logger.LogEnabled()) logger.Log($"WebSocket server listening on {_bindEndPoint}{(_tlsOptions != null ? " with TLS" : "")}");
        }

        public void Connect(IEndPoint endPoint) => throw new NotSupportedException("A server socket doesn't connect");

        public void Close()
        {
            if (_tcpServer != null)
            {
                _tcpServer.Stop();
                _tcpServer.Dispose();
                _tcpServer = null;
            }

            // Peer has already sent a disconnect to every connection it had (those are closing already); the rest haven't
            // finished connecting
            foreach (var connection in _connections.Values)
                _closer.Close(connection.Socket, connection.ToString(), WebSocketProtocol.CloseGoingAway, "server stopped", 0);
            _connections.Clear();
            _received.Clear();
        }

        public bool Poll()
        {
            if (_received.Count > 0)
                return true;
            if (_tcpServer == null)
                return false;

            Accept();

            _pollList.Clear();
            _pollList.AddRange(_connections.Values);
            var now = Clock.Now;
            foreach (var connection in _pollList)
            {
                connection.Socket.Poll();
                Update(connection, now);
            }
            return _received.Count > 0;
        }

        private void Accept()
        {
            for (var i = 0; i < MaxAcceptsPerPoll && _tcpServer.IsConnectionAvailable(); i++)
            {
                var tcp = _tcpServer.TakeConnection();
                if (tcp == null)
                    break;

                if (PendingHandshakes() >= _maxPendingHandshakes)
                {
                    tcp.DisconnectFromHost();
                    tcp.Dispose();
                    LogRefused();
                    continue;
                }

                var address = tcp.GetConnectedHost();
                var port = tcp.GetConnectedPort();
                var endPoint = new WebSocketEndPoint(_nextConnectionId++, address, port);

                StreamPeer stream = tcp;
                if (_tlsOptions != null)
                {
                    var tls = new StreamPeerTls();
                    var tlsError = tls.AcceptStream(tcp, _tlsOptions);
                    if (tlsError != Error.Ok)
                    {
                        if (logger.WarnEnabled()) logger.LogWarning($"WebSocket server: TLS failed to start for {endPoint}: {tlsError}");
                        tls.Dispose();
                        tcp.DisconnectFromHost();
                        tcp.Dispose();
                        continue;
                    }
                    stream = tls;
                }

                var socket = GodotWebSocket.Accept(stream, _buffers, out var error);
                // the WebSocketPeer holds the stream now
                if (stream != tcp)
                    stream.Dispose();
                tcp.Dispose();
                if (socket == null)
                {
                    if (logger.WarnEnabled()) logger.LogWarning($"WebSocket server: could not accept {endPoint}: {error}");
                    continue;
                }

                if (logger.LogEnabled()) logger.Log($"WebSocket server: accepted TCP connection {endPoint}");
                _connections.Add(endPoint.ConnectionId, new WebSocketConnection(socket, endPoint, _limits));
            }
        }

        private int PendingHandshakes()
        {
            var pending = 0;
            foreach (var connection in _connections.Values)
            {
                if (!connection.Opened)
                    pending++;
            }
            return pending;
        }

        private void LogRefused()
        {
            _refusedSinceLog++;
            var now = Clock.Now;
            if (now - _lastRefusedLog < 5)
                return;
            if (logger.WarnEnabled()) logger.LogWarning($"WebSocket server: refused {_refusedSinceLog} TCP connection(s): {_maxPendingHandshakes} handshakes are already pending (MaxPendingHandshakes)");
            _lastRefusedLog = now;
            _refusedSinceLog = 0;
        }

        private void Update(WebSocketConnection connection, double now)
        {
            switch (connection.Socket.State)
            {
                case WebSocketState.Connecting:
                    if (now - connection.CreatedAt > _handshakeTimeout)
                    {
                        if (logger.LogEnabled()) logger.Log($"WebSocket server: {connection} didn't finish the WebSocket handshake in {_handshakeTimeout}s, dropping it");
                        Remove(connection);
                        connection.Socket.Dispose();
                    }
                    break;

                case WebSocketState.Open:
                    connection.Opened = true;
                    var problem = connection.Read(_received, out var reason);
                    if (problem != null)
                    {
                        if (logger.WarnEnabled()) logger.LogWarning($"WebSocket server: {connection} sent {problem}. Disconnecting it.");
                        End(connection, reason, $"{reason}");
                    }
                    else if (!connection.MirageConnected && !connection.MirageEnded && now - connection.CreatedAt > _handshakeTimeout)
                    {
                        if (logger.LogEnabled()) logger.Log($"WebSocket server: {connection} didn't connect to Mirage in {_handshakeTimeout}s, closing it");
                        Remove(connection);
                        _closer.Close(connection.Socket, connection.ToString(), WebSocketProtocol.ClosePolicyViolation, "connect timeout", 0);
                    }
                    break;

                default:
                    // closed by the client, or failed
                    if (logger.LogEnabled()) logger.Log($"WebSocket server: {connection} {WebSocketProtocol.DescribeClose(connection.Socket)}");
                    Remove(connection);
                    connection.CloseCode = connection.Socket.CloseCode;
                    if (connection.MirageConnected && !connection.MirageEnded)
                    {
                        connection.MirageEnded = true;
                        _received.Enqueue(new ReceivedPacket(connection, null, 0, closed: true));
                    }
                    _closer.Close(connection.Socket, connection.ToString(), WebSocketProtocol.CloseNormal, "", 0);
                    break;
            }
        }

        private void Remove(WebSocketConnection connection) => _connections.Remove(connection.EndPoint.ConnectionId);

        /// <summary>
        /// Ends a connection the socket can't keep (a bad message, a client that doesn't read): tells Peer, if it knows the
        /// connection, and closes it with the reason's code so the client gets it too.
        /// </summary>
        private void End(WebSocketConnection connection, DisconnectReason reason, string text)
        {
            Remove(connection);
            if (connection.MirageConnected && !connection.MirageEnded)
                _received.Enqueue(new ReceivedPacket(connection, WebSocketProtocol.Command(Commands.Disconnect, (byte)reason), 0));
            connection.MirageEnded = true;
            _closer.Close(connection.Socket, connection.ToString(), WebSocketProtocol.CloseDisconnectBase + (int)reason, text, 0);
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

            if (!packet.Closed && WebSocketProtocol.IsCommand(span, Commands.Disconnect))
            {
                // the client disconnected: Peer handles the packet, and the WebSocket closes now (the client waits for that)
                connection.MirageEnded = true;
                if (_connections.Remove(connection.EndPoint.ConnectionId))
                    _closer.Close(connection.Socket, connection.ToString(), WebSocketProtocol.CloseNormal, "", 0);
            }

            span.CopyTo(buffer);
            return span.Length;
        }

        public void Send(IEndPoint endPoint, byte[] packet, int length)
        {
            var id = ((WebSocketEndPoint)endPoint).ConnectionId;
            if (!_connections.TryGetValue(id, out var connection))
                return; // closed or closing: dropped, as UDP would

            var span = new ReadOnlySpan<byte>(packet, 0, length);
            var result = connection.Send(span);
            if (result == SendResult.BufferFull || result == SendResult.Failed)
            {
                if (logger.WarnEnabled())
                {
                    logger.LogWarning(result == SendResult.BufferFull
                        ? $"WebSocket server: {connection} isn't reading: {connection.Socket.BufferedAmount} bytes are queued for it (SendBufferSize {_limits.SendBufferSize}). Disconnecting it."
                        : $"WebSocket server: sending to {connection} failed ({WebSocketProtocol.DescribeClose(connection.Socket)}). Disconnecting it.");
                }
                // the close frame can't get past a full queue
                End(connection, DisconnectReason.ConnectionLost, "send buffer full");
                return;
            }
            if (result != SendResult.Sent)
                return;

            if (WebSocketProtocol.IsCommand(span, Commands.ConnectionAccepted))
            {
                connection.MirageConnected = true;
            }
            else if (WebSocketProtocol.IsCommand(span, Commands.Disconnect) || WebSocketProtocol.IsCommand(span, Commands.ConnectionRejected))
            {
                // Mirage ended it: wait for the client to close (it does when it gets the packet), then close with the reason
                var code = (WebSocketProtocol.IsCommand(span, Commands.Disconnect) ? WebSocketProtocol.CloseDisconnectBase : WebSocketProtocol.CloseRejectBase)
                           + WebSocketProtocol.ReasonOf(span);
                connection.MirageEnded = true;
                Remove(connection);
                _closer.Close(connection.Socket, connection.ToString(), code, "", WebSocketProtocol.CloseWait);
            }
        }
    }
}
