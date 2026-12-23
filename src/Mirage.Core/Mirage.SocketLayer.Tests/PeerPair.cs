using Mirage.Logging;
using Mirage.SocketLayer;
using Xunit;

namespace Mirage.SocketLayer.Tests
{
    /// <summary>An end point that is just a name, equal by name</summary>
    internal sealed class NamedEndPoint : IEndPoint
    {
        public readonly string Name;

        public NamedEndPoint(string name) => Name = name;

        IEndPoint IEndPoint.CreateCopy() => new NamedEndPoint(Name);

        public override bool Equals(object obj) => obj is NamedEndPoint other && other.Name == Name;
        public override int GetHashCode() => Name.GetHashCode();
        public override string ToString() => Name;
    }

    /// <summary>
    /// One end of an in-memory, reliable and ordered wire (like a WebSocket): every packet sent arrives once, in order, at
    /// the other end's next receive. Records what it sent, and lets a test put any packet in front of its peer.
    /// </summary>
    internal sealed class PipeSocket : ISocket
    {
        public readonly NamedEndPoint Address;
        public PipeSocket Other;
        public readonly Queue<(byte[] Data, IEndPoint From)> Inbox = new Queue<(byte[], IEndPoint)>();
        public readonly List<byte[]> Sent = new List<byte[]>();
        public bool Closed;

        public PipeSocket(string name) => Address = new NamedEndPoint(name);

        public void Bind(IEndPoint endPoint) { }
        public void Connect(IEndPoint endPoint) { }
        public void Close() => Closed = true;

        public bool Poll() => Inbox.Count > 0;

        public int Receive(byte[] buffer, out IEndPoint endPoint)
        {
            var (data, from) = Inbox.Dequeue();
            Buffer.BlockCopy(data, 0, buffer, 0, data.Length);
            endPoint = from;
            return data.Length;
        }

        public void Send(IEndPoint endPoint, byte[] packet, int length)
        {
            var copy = packet.AsSpan(0, length).ToArray();
            Sent.Add(copy);
            if (!Other.Closed)
                Other.Inbox.Enqueue((copy, Address));
        }

        /// <summary>Delivers <paramref name="packet"/> to this socket's peer at its next receive, as if this end sent it</summary>
        public void Inject(byte[] packet) => Other.Inbox.Enqueue((packet, Address));
    }

    /// <summary>Records the messages and events one Peer hands to the high level</summary>
    internal sealed class RecordingHandler : IDataHandler
    {
        public readonly List<byte[]> Received = new List<byte[]>();
        public Action<IConnection, byte[]> OnMessage;

        public void ReceiveMessage(IConnection connection, ArraySegment<byte> message)
        {
            var copy = message.ToArray();
            Received.Add(copy);
            OnMessage?.Invoke(connection, copy);
        }
    }

    /// <summary>Counts what a Peer logged, so a test can check that something stayed quiet</summary>
    internal sealed class CountingLogger : ILogger
    {
        public readonly List<(LogType Type, string Message)> Logs = new List<(LogType, string)>();
        public LogType filterLogType { get; set; } = LogType.Warning;
        public bool logEnabled { get; set; } = true;
        public ILogHandler logHandler { get; set; }

        public bool IsLogTypeAllowed(LogType logType) => logEnabled && (logType <= filterLogType || logType == LogType.Exception);
        public void Log(LogType logType, object message) => Logs.Add((logType, message?.ToString()));
        public void Log(object message) => Log(LogType.Log, message);
        public void LogWarning(object message) => Log(LogType.Warning, message);
        public void LogError(object message) => Log(LogType.Error, message);
        public void LogFormat(LogType logType, string format, params object[] args) => Log(logType, string.Format(format, args));
        public void LogException(Exception exception) => Log(LogType.Exception, exception);

        public IEnumerable<string> ErrorsAndWarnings => Logs.Where(l => l.Type != LogType.Log).Select(l => $"{l.Type}: {l.Message}");
    }

    /// <summary>
    /// A server Peer and a client Peer over a <see cref="PipeSocket"/> pair, with a fake clock. Nothing runs on its own:
    /// <see cref="Tick"/> runs one network tick on both (receive, then send), as NetworkTickRunner does.
    /// </summary>
    internal sealed class PeerPair
    {
        public readonly FakeTime Time = new FakeTime();
        public readonly PipeSocket ServerSocket = new PipeSocket("server");
        public readonly PipeSocket ClientSocket = new PipeSocket("client");
        public readonly RecordingHandler ServerHandler = new RecordingHandler();
        public readonly RecordingHandler ClientHandler = new RecordingHandler();
        public readonly CountingLogger ServerLogger = new CountingLogger();
        public readonly CountingLogger ClientLogger = new CountingLogger();
        public readonly Peer Server;
        public readonly Peer Client;
        public readonly int MaxPacketSize;

        public readonly List<(IConnection Connection, DisconnectReason Reason)> ServerDisconnects = new List<(IConnection, DisconnectReason)>();
        public readonly List<(IConnection Connection, DisconnectReason Reason)> ClientDisconnects = new List<(IConnection, DisconnectReason)>();
        public readonly List<RejectReason> ClientConnectFailures = new List<RejectReason>();
        public IConnection ServerConnection;
        public IConnection ClientConnection;
        public bool ClientConnected;

        public PeerPair(Config serverConfig = null, Config clientConfig = null, int maxPacketSize = 1200)
        {
            MaxPacketSize = maxPacketSize;
            ServerSocket.Other = ClientSocket;
            ClientSocket.Other = ServerSocket;
            Server = new Peer(ServerSocket, maxPacketSize, ServerHandler, serverConfig ?? new Config(), ServerLogger, null, Time);
            Client = new Peer(ClientSocket, maxPacketSize, ClientHandler, clientConfig ?? new Config(), ClientLogger, null, Time);

            Server.OnConnected += c => ServerConnection = c;
            Server.OnDisconnected += (c, r) => ServerDisconnects.Add((c, r));
            Client.OnConnected += c => ClientConnected = true;
            Client.OnDisconnected += (c, r) => ClientDisconnects.Add((c, r));
            Client.OnConnectionFailed += (c, r) => ClientConnectFailures.Add(r);
        }

        public static PeerPair NoReliable(int maxPacketSize = 16384, Action<Config> configure = null)
        {
            Config Make()
            {
                var config = new Config { DisableReliableLayer = true };
                configure?.Invoke(config);
                return config;
            }
            return new PeerPair(Make(), Make(), maxPacketSize);
        }

        /// <summary>binds the server and starts the client connecting, without ticking</summary>
        public void StartConnect()
        {
            Server.Bind(ServerSocket.Address);
            ClientConnection = Client.Connect(ServerSocket.Address);
        }

        /// <summary>binds, connects and ticks until both sides are connected</summary>
        public PeerPair Connect()
        {
            StartConnect();
            for (var i = 0; i < 5 && !(ClientConnected && ServerConnection != null); i++)
                Tick();
            Assert.True(ClientConnected, "client connected");
            Assert.NotNull(ServerConnection);
            return this;
        }

        /// <summary>one network tick on both peers, 1/60 s apart</summary>
        public void Tick(float seconds = 1 / 60f)
        {
            Time.Now += seconds;
            Server.UpdateReceive();
            Client.UpdateReceive();
            Server.UpdateSent();
            Client.UpdateSent();
        }

        /// <summary>
        /// <see cref="Tick"/> twice: what one side sends at the end of a tick, the other receives at the start of its next
        /// </summary>
        public void TickAndDeliver()
        {
            Tick();
            Tick();
        }

        public void RunFor(float seconds)
        {
            var end = Time.Now + seconds;
            while (Time.Now < end)
                Tick();
        }

        /// <summary>packets the server sent after the connect handshake, of a type</summary>
        public static IEnumerable<byte[]> OfType(IEnumerable<byte[]> packets, PacketType type) => packets.Where(p => (PacketType)p[0] == type);
    }
}
