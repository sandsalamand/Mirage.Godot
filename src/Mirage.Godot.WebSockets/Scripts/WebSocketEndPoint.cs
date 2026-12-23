using System;
using Mirage.SocketLayer;

namespace Mirage.WebSockets
{
    /// <summary>
    /// One end of a WebSocket connection, as Mirage sees it (<see cref="NetworkPlayer.Address"/> on the server).
    /// <list type="bullet">
    /// <item>On a client: the URL it connects to (<see cref="Url"/>). <see cref="Address"/> and <see cref="Port"/> are
    /// the host and port from it.</item>
    /// <item>On a server: one accepted connection, equal to another end point by <see cref="ConnectionId"/>, which is unique
    /// for the life of the server socket. <see cref="Address"/> and <see cref="Port"/> are the client's, as the server's
    /// TCP connection sees them: behind a reverse proxy that is the proxy.</item>
    /// </list>
    /// Immutable.
    /// </summary>
    public sealed class WebSocketEndPoint : IEndPoint
    {
        /// <summary>Server: the accepted connection's id, from 1. Client: 0.</summary>
        public int ConnectionId { get; }

        /// <summary>Client: the ws:// or wss:// URL. Server: null.</summary>
        public string Url { get; }

        /// <summary>The other side's host or IP address (server: the client's IP).</summary>
        public string Address { get; }

        /// <summary>The other side's port.</summary>
        public int Port { get; }

        /// <summary>An end point a client connects to</summary>
        public WebSocketEndPoint(string url)
        {
            Url = url ?? throw new ArgumentNullException(nameof(url));
            var uri = new Uri(url);
            Address = uri.Host;
            Port = uri.Port;
        }

        /// <summary>An accepted connection on a server</summary>
        public WebSocketEndPoint(int connectionId, string address, int port)
        {
            ConnectionId = connectionId;
            Address = address;
            Port = port;
        }

        private WebSocketEndPoint(WebSocketEndPoint other)
        {
            ConnectionId = other.ConnectionId;
            Url = other.Url;
            Address = other.Address;
            Port = other.Port;
        }

        IEndPoint IEndPoint.CreateCopy() => new WebSocketEndPoint(this);

        public override bool Equals(object obj)
            => obj is WebSocketEndPoint other && other.ConnectionId == ConnectionId && other.Url == Url;

        public override int GetHashCode() => HashCode.Combine(ConnectionId, Url);

        public override string ToString() => Url ?? $"{FormatHost(Address)}:{Port} (#{ConnectionId})";

        internal static string FormatHost(string address)
            => address != null && address.Contains(':') ? $"[{address}]" : address;
    }

    /// <summary>Where a server listens: <see cref="WebSocketSocketFactory.BindAddress"/> and <see cref="WebSocketSocketFactory.Port"/></summary>
    public sealed class WebSocketBindEndPoint : IEndPoint
    {
        /// <summary>"*" for every address (IPv6 and IPv4 where the OS has IPv6, IPv4 otherwise), or one IP address</summary>
        public string BindAddress { get; }
        public int Port { get; }

        public WebSocketBindEndPoint(string bindAddress, int port)
        {
            BindAddress = string.IsNullOrEmpty(bindAddress) ? "*" : bindAddress;
            Port = port;
        }

        IEndPoint IEndPoint.CreateCopy() => new WebSocketBindEndPoint(BindAddress, Port);

        public override bool Equals(object obj) => obj is WebSocketBindEndPoint other && other.BindAddress == BindAddress && other.Port == Port;
        public override int GetHashCode() => HashCode.Combine(BindAddress, Port);
        public override string ToString() => $"{WebSocketEndPoint.FormatHost(BindAddress)}:{Port}";
    }
}
