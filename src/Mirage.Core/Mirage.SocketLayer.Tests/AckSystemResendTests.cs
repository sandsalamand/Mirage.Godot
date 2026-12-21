using Mirage.SocketLayer;
using Xunit;

namespace Mirage.SocketLayer.Tests
{
    /// <summary>
    /// Time based resends of reliable packets (<see cref="Config.TimeBeforeResend"/>).
    /// <para>Without them a lost reliable packet was only resent once the other side acked a later sequence,
    /// so losing the last packets of a burst left the other side stale until the next reliable message was sent.</para>
    /// <para>Also loss detected resends near <see cref="Config.MaxReliablePacketsInSendBufferPerConnection"/>, which must not throw from inside receive.</para>
    /// </summary>
    public class AckSystemResendTests
    {
        private static byte[] Message(int id, int size = 8)
        {
            var message = new byte[size];
            BitConverter.GetBytes(id).CopyTo(message, 0);
            for (var i = 4; i < size; i++)
                message[i] = (byte)(id * 31 + i);
            return message;
        }

        private static int Id(byte[] message) => BitConverter.ToInt32(message, 0);

        /// <summary>drops the first send of the reliable packets with these orders, and nothing else</summary>
        private static Func<SentPacket, bool> DropFirstSendOf(SimEnd end, params ushort[] orders)
        {
            return p => p.IsReliable && orders.Contains(p.Order) && end.SendCount(p.Order) == 0;
        }

        [Fact]
        public void LastPacketsOfBurstDropped_AreResentAfterTimeout_AndDelivered()
        {
            var sim = new Simulation();
            var server = sim.Server;
            var client = sim.Client;

            server.SendReliable(Message(0));
            sim.RunFor(1);
            Assert.Equal(new[] { 0 }, client.Received.Select(Id));

            // a burst of 2 reliable packets (eg SyncVar update then an RPC), both lost, and nothing sent after them
            server.Drop = DropFirstSendOf(server, 1, 2);
            var burstTime = sim.Now;
            server.SendReliable(Message(1));
            sim.Tick();
            server.SendReliable(Message(2));
            sim.Tick();
            Assert.Equal(1, server.SendCount(1));
            Assert.Equal(1, server.SendCount(2));

            // the client keeps acking packet 0, which tells the server nothing about 1 and 2: no loss detected, no early resend
            sim.RunUntil(burstTime + 0.35f);
            Assert.Equal(new[] { 0 }, client.Received.Select(Id));
            Assert.Equal(1, server.SendCount(1));
            Assert.Equal(1, server.SendCount(2));

            // resent once TimeBeforeResend (0.4) passes, and delivered in order
            sim.RunUntil(burstTime + 0.6f);
            Assert.Equal(new[] { 0, 1, 2 }, client.Received.Select(Id));
            Assert.Equal(2, server.SendCount(1));
            Assert.Equal(2, server.SendCount(2));

            // acked, so never sent again
            sim.RunFor(5);
            Assert.Equal(2, server.SendCount(1));
            Assert.Equal(2, server.SendCount(2));
            Assert.Equal(new[] { 0, 1, 2 }, client.Received.Select(Id));
        }

        [Fact]
        public void ResendDisabled_LastPacketOfBurstIsNotResentUntilAnotherReliableIsSent()
        {
            // the behaviour before TimeBeforeResend, still available by setting it to 0
            var sim = new Simulation(new Config { TimeBeforeResend = 0 });
            var server = sim.Server;
            var client = sim.Client;

            server.SendReliable(Message(0));
            sim.RunFor(1);

            server.Drop = DropFirstSendOf(server, 1);
            server.SendReliable(Message(1));
            sim.RunFor(10);
            Assert.Equal(new[] { 0 }, client.Received.Select(Id));
            Assert.Equal(1, server.SendCount(1));

            // the next reliable packet gets acked with 1 missing from the mask, which resends 1
            server.SendReliable(Message(2));
            sim.RunFor(1);
            Assert.Equal(new[] { 0, 1, 2 }, client.Received.Select(Id));
        }

        [Fact]
        public void FragmentedMessage_LastFragmentDropped_IsResentAndDelivered()
        {
            var sim = new Simulation();
            var server = sim.Server;
            var client = sim.Client;

            // 3 fragments, reliable orders 0, 1, 2
            var big = Message(7, server.AckSystem.SizePerFragment * 2 + 100);
            server.Drop = DropFirstSendOf(server, 2);
            server.SendReliable(big);
            sim.Tick();
            Assert.Equal(3, server.Sent.Count(p => p.Type == PacketType.ReliableFragment));

            sim.RunFor(0.3f);
            Assert.Empty(client.Received);
            Assert.Equal(1, server.SendCount(0));
            Assert.Equal(1, server.SendCount(1));

            sim.RunFor(0.3f);
            Assert.Single(client.Received);
            Assert.Equal(big, client.Received[0]);
            // only the lost fragment was resent
            Assert.Equal(1, server.SendCount(0));
            Assert.Equal(1, server.SendCount(1));
            Assert.Equal(2, server.SendCount(2));

            sim.RunFor(5);
            Assert.Equal(2, server.SendCount(2));
            Assert.Single(client.Received);
        }

        [Fact]
        public void NoLoss_PacketsAreNotResent()
        {
            var sim = new Simulation();
            var server = sim.Server;
            var client = sim.Client;
            // 200ms round trip, + up to TimeBeforeEmptyAck before the client acks
            server.Latency = () => 0.1f;
            client.Latency = () => 0.1f;

            for (var i = 0; i < 30; i++)
            {
                server.SendReliable(Message(i));
                // sometimes several messages in one batch, sometimes ticks with nothing sent
                sim.RunFor((i % 3) / 30f);
            }
            sim.RunFor(5);

            Assert.Equal(Enumerable.Range(0, 30), client.Received.Select(Id));
            var reliablePackets = server.Sent.Where(p => p.IsReliable).ToList();
            Assert.NotEmpty(reliablePackets);
            Assert.All(reliablePackets.GroupBy(p => p.Order), g => Assert.Single(g));
        }

        [Fact]
        public void AcksLost_PacketIsResent_DuplicateIgnored_AndStopsOnceAcked()
        {
            var sim = new Simulation();
            var server = sim.Server;
            var client = sim.Client;

            // the client gets the packet, but every ack it sends is lost for a while
            client.Drop = p => sim.Now < 1.0f;
            server.SendReliable(Message(0));
            sim.RunFor(1.0f);
            Assert.Equal(new[] { 0 }, client.Received.Select(Id));
            // first send, then resent after 0.4s and after a further 0.8s (the timeout doubles each time it is resent this way)
            Assert.Equal(2, server.SendCount(0));

            sim.RunFor(1.0f);
            var sendCount = server.SendCount(0);
            sim.RunFor(5);
            Assert.Equal(sendCount, server.SendCount(0));
            // the duplicates were dropped by the client
            Assert.Equal(new[] { 0 }, client.Received.Select(Id));

            // and the connection still works
            server.SendReliable(Message(1));
            sim.RunFor(1);
            Assert.Equal(new[] { 0, 1 }, client.Received.Select(Id));
            Assert.Equal(1, server.SendCount(1));
        }

        [Fact]
        public void PeerNotReplying_ResendTimeoutBacksOff()
        {
            var sim = new Simulation();
            var server = sim.Server;
            server.Drop = p => true;

            server.SendReliable(Message(0));
            sim.RunFor(10);

            // sent at 0, then resent after 0.4, 0.8, 1.6, 3.2, 3.2 (capped at 8x TimeBeforeResend)
            var times = server.SendTimes(0);
            var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
            Assert.Equal(5, gaps.Count);
            var expected = new[] { 0.4f, 0.8f, 1.6f, 3.2f, 3.2f };
            for (var i = 0; i < gaps.Count; i++)
            {
                // resent on the first tick at or after the timeout
                Assert.InRange(gaps[i], expected[i] - 0.001f, expected[i] + 1f / Simulation.TicksPerSecond + 0.001f);
            }
        }

        [Fact]
        public void PeerNotReplying_ResendsDoNotFillSendBuffer()
        {
            // room for the 10 packets sent below, with some to spare
            var sim = new Simulation(new Config { MaxReliablePacketsInSendBufferPerConnection = 20 });
            var server = sim.Server;
            var client = sim.Client;
            server.Drop = p => true;

            // 8 packets in flight, each resent 5 times: if every send kept its slot that would be 48 slots
            for (var i = 0; i < 8; i++)
            {
                server.SendReliable(Message(i));
                sim.Tick();
            }
            sim.RunFor(10);
            Assert.Equal(8 * 6, server.Sent.Count(p => p.IsReliable));

            // so the application can still send (SendReliablePacket throws if the buffer is full)
            server.SendReliable(Message(8));
            sim.Tick();
            server.SendReliable(Message(9));
            sim.Tick();

            // once the link works, everything is delivered
            server.Drop = null;
            sim.RunFor(5);
            Assert.Equal(Enumerable.Range(0, 10), client.Received.Select(Id));

            // and acked: nothing is sent again
            var sentCount = server.Sent.Count(p => p.IsReliable);
            sim.RunFor(10);
            Assert.Equal(sentCount, server.Sent.Count(p => p.IsReliable));
        }

        public static IEnumerable<object[]> Seeds()
        {
            foreach (var loss in new[] { 0.2, 0.4 })
                for (var seed = 1; seed <= 20; seed++)
                    yield return new object[] { seed, loss };
        }

        [Theory]
        [MemberData(nameof(Seeds))]
        public void RandomLossAndReordering_EverythingIsDeliveredInOrder_AfterSendingStops(int seed, double loss)
        {
            var random = new Random(seed);
            var sim = new Simulation();
            var server = sim.Server;
            var client = sim.Client;
            // loss both ways, 30-90ms latency so packets also arrive out of order
            server.Drop = p => random.NextDouble() < loss;
            client.Drop = p => random.NextDouble() < loss;
            server.Latency = () => 0.03f + (float)random.NextDouble() * 0.06f;
            client.Latency = () => 0.03f + (float)random.NextDouble() * 0.06f;

            var serverSent = new List<byte[]>();
            var clientSent = new List<byte[]>();
            var maxSize = server.AckSystem.SizePerFragment * 3;
            for (var tick = 0; tick < Simulation.TicksPerSecond * 5; tick++)
            {
                if (random.NextDouble() < 0.3)
                {
                    var message = Message(serverSent.Count, random.NextDouble() < 0.1 ? random.Next(Simulation.MaxPacketSize, maxSize) : random.Next(4, 100));
                    serverSent.Add(message);
                    server.SendReliable(message);
                }
                if (random.NextDouble() < 0.1)
                {
                    var message = Message(clientSent.Count, random.Next(4, 100));
                    clientSent.Add(message);
                    client.SendReliable(message);
                }
                sim.Tick();
            }

            // nothing else is sent: the last messages only arrive if lost packets are resent by timeout
            sim.RunFor(15);

            Assert.Equal(serverSent, client.Received);
            Assert.Equal(clientSent, server.Received);

            // everything was acked, so nothing is resent any more
            server.Drop = null;
            client.Drop = null;
            sim.RunFor(5);
            var serverSends = server.Sent.Count(p => p.IsReliable);
            var clientSends = client.Sent.Count(p => p.IsReliable);
            sim.RunFor(10);
            Assert.Equal(serverSends, server.Sent.Count(p => p.IsReliable));
            Assert.Equal(clientSends, client.Sent.Count(p => p.IsReliable));
        }

        [Fact]
        public void RoundTripLongerThanTimeout_SpuriousResendsAreDroppedAndPacketsGetAcked()
        {
            var sim = new Simulation();
            var server = sim.Server;
            var client = sim.Client;
            // 600ms round trip: every packet is resent once before its ack can arrive,
            // and that resend removes the entry the first ack would have matched, so the packet is acked by the resend's ack
            server.Latency = () => 0.3f;
            client.Latency = () => 0.3f;

            for (var i = 0; i < 30; i++)
            {
                server.SendReliable(Message(i));
                sim.RunFor((i % 3) / 30f);
            }
            sim.RunFor(5);
            Assert.Equal(Enumerable.Range(0, 30), client.Received.Select(Id));

            var sentCount = server.Sent.Count(p => p.IsReliable);
            sim.RunFor(10);
            Assert.Equal(sentCount, server.Sent.Count(p => p.IsReliable));
            // first send, then resent at 0.4, and its ack arrives at ~1.0, before the next timeout (0.4 + 0.8)
            Assert.All(server.Sent.Where(p => p.IsReliable).GroupBy(p => p.Order), g => Assert.Equal(2, g.Count()));
        }

        /// <summary>big enough that each message is sent in a packet of its own, small enough not to be fragmented</summary>
        private const int OnePacketMessageSize = 1000;

        private static ushort[] Orders(int start, int count) => Enumerable.Range(start, count).Select(i => (ushort)i).ToArray();

        [Fact]
        public void ManyPacketsLost_NearSendBufferLimit_LossDetectedResendsDoNotThrow_AndEverythingIsDeliveredOnceInOrder()
        {
            // a loss detected resend used to add a sequence entry and keep the packet's old ones, so resending 40 lost packets
            // with 69 entries in the send buffer needed 109 slots, and SendReliablePacket threw from inside ReceiveAck
            const int limit = 100;
            var sim = new Simulation(new Config { MaxReliablePacketsInSendBufferPerConnection = limit });
            var server = sim.Server;
            var client = sim.Client;

            // 90 packets sent at once (90 of the 100 slots), the 40 in the middle lost
            const int count = 90;
            var lost = Orders(20, 40);
            server.Drop = DropFirstSendOf(server, lost);
            for (var i = 0; i < count; i++)
                server.SendReliable(Message(i, OnePacketMessageSize));
            // flushes the last batch
            sim.Tick();
            Assert.Equal(count, server.Sent.Count(p => p.IsReliable));

            // the client acks the packets after the gap within a round trip, so the server finds the 40 lost and resends them all in one go
            sim.RunFor(5);
            Assert.Equal(Enumerable.Range(0, count), client.Received.Select(Id));

            foreach (var order in Orders(0, count))
            {
                var times = server.SendTimes(order);
                if (lost.Contains(order))
                {
                    Assert.Equal(2, times.Count);
                    // resent because the loss was detected, before the resend timeout (0.4) could resend it
                    Assert.True(times[1] < 0.3f, $"order {order} resent at {times[1]}");
                }
                else
                {
                    Assert.Single(times);
                }
            }

            // everything was acked: nothing is sent again
            var sentCount = server.Sent.Count(p => p.IsReliable);
            sim.RunFor(10);
            Assert.Equal(sentCount, server.Sent.Count(p => p.IsReliable));
        }

        [Theory]
        [InlineData(0.4f)]
        [InlineData(0f)]
        public void PacketsLost_WhileNotifyPacketsOverfillSendBuffer_ResendWaitsForRoom_ThenEverythingIsDeliveredOnceInOrder(float timeBeforeResend)
        {
            // SendNotify does not check MaxReliablePacketsInSendBufferPerConnection, so notify packets can leave no room to resend a lost reliable packet.
            // It must then wait, not throw from inside ReceiveAck, and be resent once acks free some room
            const int limit = 40;
            var sim = new Simulation(new Config { MaxReliablePacketsInSendBufferPerConnection = limit, TimeBeforeResend = timeBeforeResend });
            var server = sim.Server;
            var client = sim.Client;

            // 30 reliable packets, the first 15 lost, then 15 notify packets: 45 entries in a send buffer of 40.
            // (fewer than the 64 sequences an ack covers, so the client's later acks can ack every packet it got)
            const int count = 30;
            var lost = Orders(0, 15);
            server.Drop = DropFirstSendOf(server, lost);
            for (var i = 0; i < count; i++)
                server.SendReliable(Message(i, OnePacketMessageSize));
            sim.Tick();
            for (var i = 0; i < 15; i++)
                server.AckSystem.SendNotify(new byte[10], 0, 10);

            // only the client's first packet arrives for a while: an ack that shows the 15 lost and acks 1 packet, leaving 44 entries
            const float acksReturnAt = 0.3f;
            var clientSends = 0;
            client.Drop = p => sim.Now < acksReturnAt && clientSends++ > 0;

            sim.RunUntil(acksReturnAt);
            Assert.Equal(1, client.Sent.Count(p => !p.Dropped && p.Time < acksReturnAt));
            // no room to resend them yet
            Assert.All(lost, order => Assert.Equal(1, server.SendCount(order)));
            Assert.Empty(client.Received);

            // the client's empty acks get through again: they free room, and the lost packets are resent and delivered
            sim.RunFor(5);
            Assert.Equal(Enumerable.Range(0, count), client.Received.Select(Id));
            Assert.All(lost, order => Assert.Equal(2, server.SendCount(order)));
            Assert.All(Orders(15, count - 15), order => Assert.Equal(1, server.SendCount(order)));

            var sentCount = server.Sent.Count(p => p.IsReliable);
            sim.RunFor(10);
            Assert.Equal(sentCount, server.Sent.Count(p => p.IsReliable));
        }
    }
}
