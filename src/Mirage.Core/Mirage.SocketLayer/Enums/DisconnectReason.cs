namespace Mirage.SocketLayer
{
    /// <summary>
    /// Reason why a connection was disconnected
    /// </summary>
    public enum DisconnectReason
    {
        /// <summary>
        /// No reason given
        /// </summary>
        None = 0,

        /// <summary>
        /// No message Received in timeout window
        /// </summary>
        Timeout = 1,

        /// <summary>
        /// Disconnect called by higher level
        /// </summary>
        RequestedByRemotePeer = 2,

        /// <summary>
        /// Disconnect called by higher level
        /// </summary>
        RequestedByLocalPeer = 3,

        /// <summary>
        /// Received packet was not allowed by config
        /// </summary>
        InvalidPacket = 4,

        /// <summary>
        /// The socket lost the connection without a disconnect from the other peer: the other side went away (its process
        /// ended, its browser tab closed) or the network dropped the connection.
        /// <para>Only sockets that know their connections report it (the WebSocket socket), as soon as they see it. Over
        /// UDP the same loss ends in <see cref="Timeout"/>.</para>
        /// </summary>
        ConnectionLost = 5,
    }
}
