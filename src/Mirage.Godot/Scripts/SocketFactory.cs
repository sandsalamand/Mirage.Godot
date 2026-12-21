using Godot;
using Mirage.SocketLayer;

namespace Mirage
{
    public abstract partial class SocketFactory : Node, ISocketFactory
    {
        public abstract int MaxPacketSize { get; }

        /// <summary>
        /// True if the socket itself delivers every packet once and in order (a WebSocket, which is TCP). NetworkServer and
        /// NetworkClient then run their Peer with <see cref="Config.DisableReliableLayer"/> (they set it on their
        /// PeerConfig): Mirage's acks, resends and fragments would only repeat what the socket does, so messages go in
        /// plain batches, unreliable and notify messages are sent reliably, and every message must fit one packet
        /// (<see cref="MaxPacketSize"/> - 3 bytes).
        /// <para>Both ends of a connection must agree, which they do when both use the same socket.</para>
        /// </summary>
        public virtual bool ReliableTransport => false;

        public abstract ISocket CreateClientSocket();
        public abstract ISocket CreateServerSocket();
        public abstract IEndPoint GetBindEndPoint();
        public abstract IEndPoint GetConnectEndPoint(string address = null, ushort? port = null);
    }
}
