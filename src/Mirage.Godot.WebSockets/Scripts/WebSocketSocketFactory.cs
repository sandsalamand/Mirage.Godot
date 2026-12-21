using System;
using Godot;
using Mirage.SocketLayer;

namespace Mirage.WebSockets
{
    /// <summary>
    /// Mirage over WebSockets, with Godot's WebSocketPeer: browsers (web exports) can be clients; desktop builds and
    /// headless servers can be servers and clients. Polled on the main thread, no threads.
    /// <para>
    /// WebSocket is reliable and ordered, so this socket is a <see cref="SocketFactory.ReliableTransport"/>: NetworkServer
    /// and NetworkClient run Peer with <see cref="Config.DisableReliableLayer"/>. Messages go in batches of up to
    /// <see cref="MaxPacketSize"/> (one WebSocket message each), unreliable messages are sent reliably, and every message
    /// must fit one packet: <see cref="MaxPacketSize"/> - 3 bytes.
    /// </para>
    /// <para>
    /// Connections that close are noticed at once: a client that closes its page, or a server that stops, is disconnected
    /// on the other side within a tick (<see cref="DisconnectReason.RequestedByRemotePeer"/> when it said so,
    /// <see cref="DisconnectReason.ConnectionLost"/> when it just went away), and connecting to an address where nothing
    /// listens fails with <see cref="RejectReason.ConnectFailed"/> (ClientStoppedReason.ConnectingFailed) instead of after
    /// Mirage's connect attempts run out. A network that silently drops everything is still only noticed by Mirage's
    /// timeout (Config.TimeoutDuration).
    /// </para>
    /// <para>
    /// Addresses: <c>NetworkClient.Connect(address)</c> takes a full URL (<c>ws://host:port/path</c> or <c>wss://...</c>,
    /// used as it is) or a host name or IP address (then <see cref="UseTls"/> picks ws:// or wss://, and the port and
    /// <see cref="Path"/> are added). A server listens on <see cref="BindAddress"/>:<see cref="Port"/>. Plain ws:// is the
    /// usual setup behind a reverse proxy that terminates TLS (a page served over https can only open wss://); for wss://
    /// on the server itself set <see cref="TlsCertificatePath"/> and <see cref="TlsKeyPath"/>.
    /// </para>
    /// <para>On the server, <see cref="NetworkPlayer.Address"/> is a <see cref="WebSocketEndPoint"/> with the client's
    /// address and port.</para>
    /// </summary>
    [GlobalClass]
    public partial class WebSocketSocketFactory : SocketFactory
    {
        /// <summary>Port the server listens on, and the port a client uses with a bare host name</summary>
        [Export] public int Port = 7778;

        /// <summary>Address the server listens on: "*" for every address (IPv6 and IPv4 where the OS has IPv6, IPv4 otherwise), or one IP</summary>
        [Export] public string BindAddress = "*";

        /// <summary>Host (or full URL) a client connects to when NetworkClient.Connect gets no address</summary>
        [Export] public string Address = "127.0.0.1";

        /// <summary>Path of the URL a client makes from a bare host name, eg "/game" behind a reverse proxy</summary>
        [Export] public string Path = "/";

        /// <summary>A client given a bare host name connects with wss:// instead of ws://</summary>
        [Export] public bool UseTls = false;

        /// <summary>Client: accept any server certificate for wss:// (self-signed ones, for testing). Never in a release.</summary>
        [Export] public bool AllowUnsafeTls = false;

        /// <summary>Server: X509 certificate (PEM, res:// user:// or an absolute path) for wss://. Empty for plain ws://.</summary>
        [Export(PropertyHint.File, "*.crt,*.pem")] public string TlsCertificatePath = "";

        /// <summary>Server: the certificate's private key (PEM). Empty for plain ws://.</summary>
        [Export(PropertyHint.File, "*.key,*.pem")] public string TlsKeyPath = "";

        /// <summary>
        /// Largest Mirage packet, sent as one WebSocket message: a batch of messages, so also the largest message (minus 3
        /// bytes). 1200 to 65535; every peer must use the same value. Peer and NetworkWriterPool keep buffers of this size.
        /// </summary>
        [Export] public int PacketSize = 16384;

        /// <summary>Server: seconds from accepting a TCP connection until Mirage must have accepted it (WebSocket handshake and Mirage's connect); slower ones are closed</summary>
        [Export] public float HandshakeTimeout = 5;

        /// <summary>Server: TCP connections that haven't finished the WebSocket handshake, at most; more are refused</summary>
        [Export] public int MaxPendingHandshakes = 32;

        /// <summary>
        /// Client: seconds the WebSocket may take to open. Mirage's own connect attempts
        /// (Config.MaxConnectAttempts x Config.ConnectAttemptInterval, 2.5s by default) end connecting first unless they're longer.
        /// </summary>
        [Export] public float ConnectTimeout = 10;

        /// <summary>
        /// Bytes that may wait to be sent on one connection, beyond what the OS takes. A peer that doesn't read (a stalled
        /// browser tab) is disconnected (<see cref="DisconnectReason.ConnectionLost"/>, logged) instead of the sender
        /// queueing without limit. At least <see cref="MaxPacketSize"/>.
        /// </summary>
        [Export] public int SendBufferSize = 1 << 20;

        /// <summary>Server: bytes of received messages one connection can hold between polls. Desktop WebSockets stop reading when it's full, so nothing is lost.</summary>
        [Export] public int ReceiveBufferSize = 1 << 16;

        /// <summary>
        /// Client: bytes of received messages it can hold between polls. A browser drops messages that don't fit, which ends
        /// the connection, so this covers frames where the page stalls (loading, a hidden tab).
        /// </summary>
        [Export] public int ClientReceiveBufferSize = 1 << 22;

        private const int MinPacketSize = 1200;
        private const int ServerMaxQueuedPackets = 4096;
        private const int ClientMaxQueuedPackets = 16384;

        private readonly WebSocketCloser _closer = new WebSocketCloser();

        public override int MaxPacketSize => Math.Clamp(PacketSize, MinPacketSize, ushort.MaxValue);

        public override bool ReliableTransport => true;

        public override void _Ready()
        {
            // keep closing connections while the tree is paused, like NetworkTickRunner keeps networking
            ProcessMode = ProcessModeEnum.Always;
        }

        public override void _Process(double delta) => _closer.Update();

        public override void _Notification(int what)
        {
            if (what == NotificationPredelete)
                _closer.Dispose();
        }

        public override ISocket CreateServerSocket()
        {
            if (OS.HasFeature("web"))
                throw new NotSupportedException("A browser can't be a WebSocket server: host from a desktop build or a dedicated server");

            var buffers = new WebSocketBuffers(InboundSize(ReceiveBufferSize), OutboundSize(), ServerMaxQueuedPackets);
            return new WebSocketServerSocket(_closer, Limits(ServerMaxQueuedPackets), buffers, LoadServerTls(), HandshakeTimeout, MaxPendingHandshakes);
        }

        public override ISocket CreateClientSocket()
        {
            var buffers = new WebSocketBuffers(InboundSize(ClientReceiveBufferSize), OutboundSize(), ClientMaxQueuedPackets);
            var tls = AllowUnsafeTls ? TlsOptions.ClientUnsafe() : null;
            return new WebSocketClientSocket((string url, out string error) => GodotWebSocket.Connect(url, tls, buffers, out error), _closer, Limits(ClientMaxQueuedPackets), ConnectTimeout);
        }

        public override IEndPoint GetBindEndPoint() => new WebSocketBindEndPoint(BindAddress, Port);

        /// <summary>
        /// <paramref name="address"/> (or <see cref="Address"/>): a ws:// or wss:// URL, used as it is (<paramref name="port"/>
        /// is ignored), or a host name or IP address, made into a URL with <see cref="UseTls"/>, the port
        /// (<paramref name="port"/> or <see cref="Port"/>) and <see cref="Path"/>.
        /// </summary>
        public override IEndPoint GetConnectEndPoint(string address = null, ushort? port = null)
        {
            var target = string.IsNullOrWhiteSpace(address) ? Address : address.Trim();
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("No address to connect to: give NetworkClient.Connect one, or set WebSocketSocketFactory.Address");

            if (target.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss") || string.IsNullOrEmpty(uri.Host))
                    throw new ArgumentException($"'{target}' is not a WebSocket URL: use ws://host:port/path or wss://host:port/path, or a bare host name", nameof(address));
                return new WebSocketEndPoint(target);
            }

            // IPv6 literals need brackets in a URL; UriBuilder adds them
            var path = string.IsNullOrEmpty(Path) ? "/" : Path.StartsWith("/", StringComparison.Ordinal) ? Path : "/" + Path;
            var builder = new UriBuilder(UseTls ? "wss" : "ws", target.Trim('[', ']'), port ?? Port, path);
            return new WebSocketEndPoint(builder.Uri.AbsoluteUri);
        }

        private WebSocketLimits Limits(int maxQueuedPackets) => new WebSocketLimits(MaxPacketSize, SendLimit(), maxQueuedPackets);

        private int SendLimit() => Math.Max(SendBufferSize, MaxPacketSize + WebSocketProtocol.HeaderSize);

        // one above the socket's own limit, so the socket's check always comes first: WebSocketPeer prints an error when
        // its queue is full (and a browser's check is >=, wslay's is >)
        private int OutboundSize() => SendLimit() + 1;

        /// <summary>
        /// WebSocketPeer.InboundBufferSize for <paramref name="size"/>: at least one packet and its header. WebSocketPeer
        /// holds unread messages in a ring buffer of the next power of 2 above InboundBufferSize, so one less than a power of 2.
        /// </summary>
        private int InboundSize(int size)
        {
            var needed = Math.Max(size, MaxPacketSize + WebSocketProtocol.HeaderSize + 1);
            var power = 1;
            while (power < needed)
                power <<= 1;
            return power - 1;
        }

        private TlsOptions LoadServerTls()
        {
            var hasCertificate = !string.IsNullOrEmpty(TlsCertificatePath);
            var hasKey = !string.IsNullOrEmpty(TlsKeyPath);
            if (!hasCertificate && !hasKey)
                return null;
            if (hasCertificate != hasKey)
                throw new InvalidOperationException("WebSocket server TLS needs both TlsCertificatePath and TlsKeyPath (or neither, for plain ws://)");

            var certificate = new X509Certificate();
            var certificateError = certificate.Load(TlsCertificatePath);
            if (certificateError != Error.Ok)
                throw new InvalidOperationException($"WebSocket server: could not load the TLS certificate {TlsCertificatePath}: {certificateError}");
            var key = new CryptoKey();
            var keyError = key.Load(TlsKeyPath);
            if (keyError != Error.Ok)
                throw new InvalidOperationException($"WebSocket server: could not load the TLS key {TlsKeyPath}: {keyError}");
            return TlsOptions.Server(key, certificate);
        }
    }
}
