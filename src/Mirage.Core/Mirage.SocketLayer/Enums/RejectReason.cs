namespace Mirage.SocketLayer
{
    /// <summary>
    /// Reason for reject sent from server
    /// </summary>
    public enum RejectReason
    {
        /// <summary>
        /// No reason given
        /// </summary>
        None = 0,

        /// <summary>
        /// Server is at max connections and will not accept a new connection until one disconnects
        /// </summary>
        ServerFull = 1,

        /// <summary>
        /// Server did not reply to connection request 
        /// </summary>
        Timeout = 2,

        /// <summary>
        /// Closed called locally before connect
        /// </summary>
        ClosedByPeer = 3,

        /// <summary>
        /// Key given with first message did not match the value on the server
        /// </summary>
        KeyInvalid = 4,

        /// <summary>
        /// The socket could not reach the server: nothing listens at the address, the host was not found, or the TLS or
        /// WebSocket handshake failed.
        /// <para>Only sockets that know their connections report it (the WebSocket socket), as soon as they see it. Over
        /// UDP the same failure ends in <see cref="Timeout"/>.</para>
        /// </summary>
        ConnectFailed = 5,
    }
}
