using Mirage.SocketLayer;

namespace Mirage.SocketLayer.Tests
{
    internal sealed class FakeTime : ITime
    {
        public float Now { get; set; }
    }

    /// <summary>A packet one end sent, with the time it was sent and whether it was dropped</summary>
    internal sealed class SentPacket
    {
        public float Time;
        public byte[] Data;
        public bool Dropped;

        public PacketType Type => (PacketType)Data[0];
        public bool IsReliable => Type == PacketType.Reliable || Type == PacketType.ReliableFragment;

        /// <summary>reliable order of the packet, only valid if <see cref="IsReliable"/></summary>
        public ushort Order
        {
            get
            {
                var offset = AckSystem.SEQUENCE_HEADER;
                return ByteUtils.ReadUShort(Data, ref offset);
            }
        }
    }

    /// <summary>
    /// One end of a simulated connection: an <see cref="AckSystem"/>, and the messages it received in order.
    /// Receives the same way ReliableConnection does.
    /// </summary>
    internal sealed class SimEnd : IRawConnection
    {
        public readonly string Name;
        public readonly AckSystem AckSystem;
        public readonly List<SentPacket> Sent = new List<SentPacket>();
        public readonly List<byte[]> Received = new List<byte[]>();

        /// <summary>return true to drop a packet this end sends</summary>
        public Func<SentPacket, bool> Drop;
        /// <summary>one way latency of packets this end sends</summary>
        public Func<float> Latency = () => 0.05f;

        private readonly Simulation _sim;

        public SimEnd(string name, Simulation sim, Config config, int maxPacketSize)
        {
            Name = name;
            _sim = sim;
            var bufferPool = new Pool<ByteBuffer>(ByteBuffer.CreateNew, maxPacketSize, 0, 1000);
            AckSystem = new AckSystem(this, config, maxPacketSize, sim.Time, bufferPool);
        }

        public SimEnd Other => _sim.Server == this ? _sim.Client : _sim.Server;

        void IRawConnection.SendRaw(byte[] packet, int length)
        {
            var sent = new SentPacket { Time = _sim.Time.Now, Data = packet.AsSpan(0, length).ToArray() };
            sent.Dropped = Drop != null && Drop(sent);
            Sent.Add(sent);
            if (!sent.Dropped)
                _sim.InFlight.Add((_sim.Time.Now + Latency(), Other, sent.Data));
        }

        public void SendReliable(byte[] message)
        {
            AckSystem.SendReliable(message, 0, message.Length);
        }

        public void Receive(byte[] packet)
        {
            switch ((PacketType)packet[0])
            {
                case PacketType.Reliable:
                    AckSystem.ReceiveReliable(packet, packet.Length, false);
                    HandleQueuedMessages();
                    break;
                case PacketType.ReliableFragment:
                    if (AckSystem.InvalidFragment(packet))
                        throw new InvalidOperationException("invalid fragment");
                    AckSystem.ReceiveReliable(packet, packet.Length, true);
                    HandleQueuedMessages();
                    break;
                case PacketType.Notify:
                    AckSystem.ReceiveNotify(packet, packet.Length);
                    break;
                case PacketType.Ack:
                    AckSystem.ReceiveAck(packet);
                    break;
                default:
                    throw new InvalidOperationException($"unexpected packet {(PacketType)packet[0]}");
            }
        }

        private void HandleQueuedMessages()
        {
            while (AckSystem.NextReliablePacket(out var received))
            {
                if (received.IsFragment)
                {
                    var fragmentCount = received.Buffer.array[0] + 1;
                    var message = new List<byte>();
                    message.AddRange(received.Buffer.array.AsSpan(1, received.Length - 1).ToArray());
                    received.Buffer.Release();
                    for (var i = 1; i < fragmentCount; i++)
                    {
                        var next = AckSystem.GetNextFragment();
                        if (next.Buffer.array[0] != fragmentCount - 1 - i)
                            throw new InvalidOperationException("fragment index should decrement each time");
                        message.AddRange(next.Buffer.array.AsSpan(1, next.Length - 1).ToArray());
                        next.Buffer.Release();
                    }
                    Received.Add(message.ToArray());
                }
                else
                {
                    var array = received.Buffer.array;
                    var offset = 0;
                    while (offset < received.Length)
                    {
                        var length = ByteUtils.ReadUShort(array, ref offset);
                        Received.Add(array.AsSpan(offset, length).ToArray());
                        offset += length;
                    }
                    received.Buffer.Release();
                }
            }
        }

        /// <summary>how many times the reliable packet with this order was sent (dropped or not)</summary>
        public int SendCount(ushort order) => Sent.Count(p => p.IsReliable && p.Order == order);

        public List<float> SendTimes(ushort order) => Sent.Where(p => p.IsReliable && p.Order == order).Select(p => p.Time).ToList();
    }

    /// <summary>
    /// Server and client <see cref="AckSystem"/>s connected by a lossy, delayed wire, updated in fixed ticks the way Peer updates them:
    /// receive at the start of a tick, Update (flush and resend) at the end.
    /// </summary>
    internal sealed class Simulation
    {
        public const int TicksPerSecond = 60;
        public const int MaxPacketSize = 1200;

        public readonly FakeTime Time = new FakeTime();
        public readonly SimEnd Server;
        public readonly SimEnd Client;
        public readonly List<(float time, SimEnd to, byte[] data)> InFlight = new List<(float, SimEnd, byte[])>();

        private int _tick;

        public Simulation(Config config = null)
        {
            config ??= new Config();
            Server = new SimEnd("server", this, config, MaxPacketSize);
            Client = new SimEnd("client", this, config, MaxPacketSize);
        }

        public float Now => Time.Now;

        public void Tick()
        {
            _tick++;
            // from tick count, so that time does not drift from adding floats
            Time.Now = _tick / (float)TicksPerSecond;

            // receive everything that has arrived, in arrival order
            var arrived = InFlight.Where(p => p.time <= Time.Now).OrderBy(p => p.time).ToList();
            InFlight.RemoveAll(p => p.time <= Time.Now);
            foreach (var (_, to, data) in arrived)
                to.Receive(data);

            Server.AckSystem.Update();
            Client.AckSystem.Update();
        }

        public void RunFor(float seconds)
        {
            var end = Time.Now + seconds;
            while (Time.Now < end - 0.0001f)
                Tick();
        }

        public void RunUntil(float time)
        {
            while (Time.Now < time - 0.0001f)
                Tick();
        }
    }
}
