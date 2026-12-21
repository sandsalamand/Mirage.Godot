using Mirage.SocketLayer;
using Xunit;

namespace Mirage.SocketLayer.Tests
{
    /// <summary>
    /// <see cref="Config.DisableReliableLayer"/>: <see cref="NoReliableConnection"/> over a socket that is reliable and
    /// ordered itself (a WebSocket), through two real <see cref="Peer"/>s.
    /// <para>
    /// No acks, resends or fragments: each tick's messages go out in batches of whole messages (a 2 byte length before
    /// each), unreliable and notify sends become reliable, and a message must fit one packet with its 3 byte header.
    /// </para>
    /// </summary>
    public class NoReliableConnectionTests
    {
        private const int PacketSize = 16384;
        private const int MaxMessage = PacketSize - 3;

        private static byte[] Message(int id, int size = 8)
        {
            var message = new byte[size];
            BitConverter.GetBytes(id).CopyTo(message, 0);
            for (var i = 4; i < size; i++)
                message[i] = (byte)(id * 31 + i);
            return message;
        }

        private static int Id(byte[] message) => BitConverter.ToInt32(message, 0);

        private static List<byte[]> SentAfter(PipeSocket socket, int start) => socket.Sent.Skip(start).ToList();

        [Fact]
        public void Connects_AndEveryChannel_ArrivesInOrder_InOneReliableBatchPerTick()
        {
            var pair = PeerPair.NoReliable().Connect();
            var sentBefore = pair.ServerSocket.Sent.Count;
            var server = pair.ServerConnection;

            var delivered = 0;
            server.SendReliable(Message(0));
            server.SendUnreliable(Message(1));
            server.SendNotify(Message(2)).Delivered += () => delivered++;
            var callbacks = new NotifyCallbacks();
            server.SendNotify(Message(3, 100), callbacks);
            server.SendReliable(Message(4, 1000));
            pair.TickAndDeliver();

            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, pair.ClientHandler.Received.Select(Id));
            Assert.Equal(Message(3, 100), pair.ClientHandler.Received[3]);
            Assert.Equal(Message(4, 1000), pair.ClientHandler.Received[4]);
            Assert.Equal(1, delivered);
            Assert.Equal(1, callbacks.Delivered);
            Assert.Equal(0, callbacks.Lost);

            var sent = SentAfter(pair.ServerSocket, sentBefore);
            var packet = Assert.Single(sent);
            Assert.Equal(PacketType.Reliable, (PacketType)packet[0]);
            Assert.Equal(1 + 5 * 2 + 8 + 8 + 8 + 100 + 1000, packet.Length);

            // nothing of the reliable layer is ever sent, either way
            var all = pair.ServerSocket.Sent.Concat(pair.ClientSocket.Sent).Select(p => (PacketType)p[0]).ToList();
            Assert.DoesNotContain(PacketType.Ack, all);
            Assert.DoesNotContain(PacketType.Unreliable, all);
            Assert.DoesNotContain(PacketType.Notify, all);
            Assert.DoesNotContain(PacketType.ReliableFragment, all);
            Assert.Empty(pair.ServerLogger.ErrorsAndWarnings);
            Assert.Empty(pair.ClientLogger.ErrorsAndWarnings);
        }

        [Fact]
        public void MessageThatFillsAPacket_IsSentAlone_AndOneByteMoreThrows()
        {
            var pair = PeerPair.NoReliable().Connect();
            var sentBefore = pair.ServerSocket.Sent.Count;
            var server = pair.ServerConnection;

            server.SendReliable(Message(1, 10));
            server.SendReliable(Message(2, MaxMessage));
            server.SendUnreliable(Message(3, MaxMessage));
            Assert.Throws<ArgumentException>(() => server.SendReliable(Message(4, MaxMessage + 1)));
            Assert.Throws<ArgumentException>(() => server.SendUnreliable(Message(5, MaxMessage + 1)));
            Assert.Throws<ArgumentException>(() => server.SendNotify(Message(6, MaxMessage + 1)));
            pair.TickAndDeliver();

            Assert.Equal(new[] { 1, 2, 3 }, pair.ClientHandler.Received.Select(Id));
            Assert.Equal(Message(2, MaxMessage), pair.ClientHandler.Received[1]);
            Assert.Equal(Message(3, MaxMessage), pair.ClientHandler.Received[2]);
            Assert.Equal(new[] { 1 + 2 + 10, PacketSize, PacketSize }, SentAfter(pair.ServerSocket, sentBefore).Select(p => p.Length));
            // a message that was too big doesn't break the connection
            Assert.Empty(pair.ClientDisconnects);
            server.SendReliable(Message(7));
            pair.TickAndDeliver();
            Assert.Equal(7, Id(pair.ClientHandler.Received.Last()));
        }

        [Fact]
        public void ManyMessagesInOneTick_FillSeveralPackets_AndArriveIntactInOrder()
        {
            var pair = PeerPair.NoReliable().Connect();
            var sentBefore = pair.ServerSocket.Sent.Count;
            var random = new Random(5);
            var messages = Enumerable.Range(0, 300).Select(i => Message(i, random.Next(4, 3000))).ToList();
            foreach (var message in messages)
                pair.ServerConnection.SendReliable(message);
            pair.TickAndDeliver();

            Assert.Equal(messages, pair.ClientHandler.Received);
            var packets = SentAfter(pair.ServerSocket, sentBefore);
            Assert.True(packets.Count > 20, $"{packets.Count} packets");
            Assert.All(packets, p => Assert.True(p.Length <= PacketSize));
            // each packet is full: the next message didn't fit in what was left
            Assert.Equal(messages.Sum(m => m.Length + 2) + packets.Count, packets.Sum(p => p.Length));
        }

        [Fact]
        public void MessagesSentBeforeDisconnect_ArriveBeforeTheDisconnect()
        {
            var pair = PeerPair.NoReliable().Connect();
            var order = new List<string>();
            pair.ClientHandler.OnMessage = (_, m) => order.Add($"message {Id(m)}");
            pair.Client.OnDisconnected += (_, reason) => order.Add($"disconnected {reason}");

            // eg a "you were kicked because..." message, then the kick, in the same tick
            pair.ServerConnection.SendReliable(Message(1));
            pair.ServerConnection.SendReliable(Message(2));
            pair.ServerConnection.Disconnect();
            pair.TickAndDeliver();

            Assert.Equal(new[] { "message 1", "message 2", $"disconnected {DisconnectReason.RequestedByRemotePeer}" }, order);
            Assert.Equal(DisconnectReason.RequestedByLocalPeer, Assert.Single(pair.ServerDisconnects).Reason);
        }

        [Fact]
        public void MessagesSentBeforePeerClose_ArriveBeforeTheDisconnect()
        {
            var pair = PeerPair.NoReliable().Connect();
            var order = new List<string>();
            pair.ServerHandler.OnMessage = (_, m) => order.Add($"message {Id(m)}");
            pair.Server.OnDisconnected += (_, reason) => order.Add($"disconnected {reason}");

            // the client quits (NetworkClient.Disconnect closes its Peer) right after sending
            pair.ClientConnection.SendReliable(Message(1));
            pair.Client.Close();
            Assert.True(pair.ClientSocket.Closed);
            pair.Tick();

            Assert.Equal(new[] { "message 1", $"disconnected {DisconnectReason.RequestedByRemotePeer}" }, order);
        }

        [Fact]
        public void MessageSentWhileConnecting_ArrivesOnceConnected()
        {
            var pair = PeerPair.NoReliable();
            pair.StartConnect();
            pair.ClientConnection.SendReliable(Message(1));
            for (var i = 0; i < 5; i++)
                pair.Tick();

            Assert.True(pair.ClientConnected);
            Assert.Equal(new[] { 1 }, pair.ServerHandler.Received.Select(Id));
        }

        [Fact]
        public void IdleConnection_IsKeptAliveByKeepAlives()
        {
            var pair = PeerPair.NoReliable(configure: c => c.TimeoutDuration = 5).Connect();
            pair.RunFor(20);

            Assert.Empty(pair.ServerDisconnects);
            Assert.Empty(pair.ClientDisconnects);
            Assert.True(PeerPair.OfType(pair.ServerSocket.Sent, PacketType.KeepAlive).Count() >= 8);
            Assert.True(PeerPair.OfType(pair.ClientSocket.Sent, PacketType.KeepAlive).Count() >= 8);
        }

        [Fact]
        public void PeerThatStopsSending_TimesOut()
        {
            var pair = PeerPair.NoReliable(configure: c => c.TimeoutDuration = 5).Connect();
            var start = pair.Time.Now;
            // the client's process freezes: only the server runs
            while (pair.ServerDisconnects.Count == 0 && pair.Time.Now < start + 10)
            {
                pair.Time.Now += 1 / 60f;
                pair.Server.UpdateReceive();
                pair.Server.UpdateSent();
            }

            Assert.Equal(DisconnectReason.Timeout, Assert.Single(pair.ServerDisconnects).Reason);
            Assert.InRange(pair.Time.Now - start, 5, 5.2f);
        }

        [Fact]
        public void DisconnectCommandFromTheSocket_DisconnectsWithItsReason_WithoutReplying()
        {
            // what a socket that knows its connections (WebSocket) delivers when the connection closes under it
            var pair = PeerPair.NoReliable().Connect();
            var sentBefore = pair.ServerSocket.Sent.Count;
            pair.ClientSocket.Inject(new byte[] { (byte)PacketType.Command, (byte)Commands.Disconnect, (byte)DisconnectReason.ConnectionLost });
            pair.Tick();

            Assert.Equal(DisconnectReason.ConnectionLost, Assert.Single(pair.ServerDisconnects).Reason);
            Assert.Empty(SentAfter(pair.ServerSocket, sentBefore));
        }

        [Fact]
        public void ConnectionRejectedFromTheSocketWhileConnecting_FailsWithItsReason()
        {
            // what the WebSocket socket delivers when it can't reach the server
            var pair = PeerPair.NoReliable();
            pair.ClientConnection = pair.Client.Connect(pair.ServerSocket.Address);
            pair.ServerSocket.Inject(new byte[] { (byte)PacketType.Command, (byte)Commands.ConnectionRejected, (byte)RejectReason.ConnectFailed });
            pair.Client.UpdateReceive();

            Assert.Equal(new[] { RejectReason.ConnectFailed }, pair.ClientConnectFailures);
            Assert.False(pair.ClientConnected);
        }

        [Fact]
        public void PacketsOfTheReliableLayer_AreIgnored_AndTheConnectionKeepsWorking()
        {
            var pair = PeerPair.NoReliable().Connect();
            foreach (var type in new[] { PacketType.Unreliable, PacketType.Notify, PacketType.Ack, PacketType.ReliableFragment })
            {
                var packet = new byte[40];
                packet[0] = (byte)type;
                pair.ClientSocket.Inject(packet);
            }
            var exception = Record.Exception(() => pair.Tick());

            Assert.Null(exception);
            Assert.Empty(pair.ServerHandler.Received);
            Assert.Empty(pair.ServerDisconnects);
            pair.ClientConnection.SendReliable(Message(1));
            pair.TickAndDeliver();
            Assert.Equal(new[] { 1 }, pair.ServerHandler.Received.Select(Id));
        }

        /// <summary>sends <paramref name="messages"/> from the client as one batch, and changes the packet on its way to the server</summary>
        private static void SendBatchAndChange(PeerPair pair, byte[][] messages, Func<byte[], byte[]> change)
        {
            foreach (var message in messages)
                pair.ClientConnection.SendReliable(message);
            pair.Client.UpdateSent();
            var inbox = pair.ServerSocket.Inbox.ToList();
            pair.ServerSocket.Inbox.Clear();
            for (var i = 0; i < inbox.Count; i++)
                pair.ServerSocket.Inbox.Enqueue(i == inbox.Count - 1 ? (change(inbox[i].Data), inbox[i].From) : inbox[i]);
        }

        private static Func<byte[], byte[]> SetUShort(int offset, ushort value) => p => { p[offset] = (byte)value; p[offset + 1] = (byte)(value >> 8); return p; };

        public static IEnumerable<object[]> MalformedBatches()
        {
            // the first message's length runs past the end of the packet, but not past the receive buffer
            yield return new object[] { "length past the packet", 200 };
            // past the end of the receive buffer too
            yield return new object[] { "length past the buffer", 0xFFFF };
        }

        [Theory]
        [MemberData(nameof(MalformedBatches))]
        public void MalformedBatch_DisconnectsTheSender_WithInvalidPacket_WithoutThrowingOrDeliveringGarbage(string what, int length)
        {
            var pair = PeerPair.NoReliable().Connect();
            SendBatchAndChange(pair, new[] { Message(1, 8) }, SetUShort(1, (ushort)length));
            var exception = Record.Exception(() => pair.Tick());

            Assert.True(exception == null, $"{what}: {exception}");
            Assert.Empty(pair.ServerHandler.Received);
            Assert.Equal(DisconnectReason.InvalidPacket, Assert.Single(pair.ServerDisconnects).Reason);
            pair.TickAndDeliver();
            Assert.Equal(DisconnectReason.InvalidPacket, Assert.Single(pair.ClientDisconnects).Reason);
        }

        [Theory]
        [MemberData(nameof(MalformedBatches))]
        public void MalformedBatch_OverTheReliableLayer_DisconnectsTheSender_WithoutThrowingOrDeliveringGarbage(string what, int length)
        {
            // the same batch format, after the reliable header
            var pair = new PeerPair().Connect();
            SendBatchAndChange(pair, new[] { Message(1, 8) }, SetUShort(AckSystem.RELIABLE_HEADER_SIZE, (ushort)length));
            var exception = Record.Exception(() => pair.Tick());

            Assert.True(exception == null, $"{what}: {exception}");
            Assert.Empty(pair.ServerHandler.Received);
            Assert.Equal(DisconnectReason.InvalidPacket, Assert.Single(pair.ServerDisconnects).Reason);
        }

        [Fact]
        public void MalformedSecondMessage_DeliversTheFirst_ThenDisconnects()
        {
            var pair = PeerPair.NoReliable().Connect();
            // message 1 (8 bytes) is fine; message 2's length says 9 bytes but only 8 follow
            SendBatchAndChange(pair, new[] { Message(1, 8), Message(2, 8) }, SetUShort(1 + 2 + 8, 9));
            pair.Tick();

            Assert.Equal(new[] { 1 }, pair.ServerHandler.Received.Select(Id));
            Assert.Equal(DisconnectReason.InvalidPacket, Assert.Single(pair.ServerDisconnects).Reason);
        }

        [Fact]
        public void ByteLeftAfterTheLastMessage_DeliversTheMessage_ThenDisconnects()
        {
            // one byte can't hold a length: it used to be read with the byte after the packet
            var pair = PeerPair.NoReliable().Connect();
            SendBatchAndChange(pair, new[] { Message(1, 8) }, p => p.Append((byte)1).ToArray());
            pair.Tick();

            Assert.Equal(new[] { 1 }, pair.ServerHandler.Received.Select(Id));
            Assert.Equal(DisconnectReason.InvalidPacket, Assert.Single(pair.ServerDisconnects).Reason);
        }

        [Fact]
        public void PacketSizeOver65535_IsRejectedWhenThePeerIsCreated()
        {
            var socket = new PipeSocket("a");
            var exception = Assert.Throws<ArgumentException>(() => new Peer(socket, 70000, new RecordingHandler(), new Config { DisableReliableLayer = true }));
            Assert.Contains("65535", exception.Message);
            // the reliable layer has no such limit
            _ = new Peer(socket, 70000, new RecordingHandler(), new Config());
        }

        private sealed class NotifyCallbacks : INotifyCallBack
        {
            public int Delivered, Lost;
            public void OnDelivered() => Delivered++;
            public void OnLost() => Lost++;
        }
    }
}
