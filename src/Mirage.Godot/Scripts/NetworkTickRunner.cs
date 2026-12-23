using System;
using System.Diagnostics;
using Godot;
using Mirage.Logging;

namespace Mirage
{
    public enum NetworkUpdateMode
    {
        /// <summary>
        /// One tick per idle frame: receive before every other <c>_Process</c>, send after every other <c>_Process</c>.
        /// <para>The tick rate follows the frame rate, and SyncSettings intervals use the wall clock.</para>
        /// </summary>
        Process = 0,

        /// <summary>
        /// One tick per physics step (<see cref="Engine.PhysicsTicksPerSecond"/>): receive before every other
        /// <c>_PhysicsProcess</c>, send after every other <c>_PhysicsProcess</c>.
        /// <para>Messages are handled, and state is sampled, in the same phase as the physics simulation.</para>
        /// </summary>
        PhysicsProcess = 1,

        /// <summary>
        /// A fixed-step accumulator in <c>_Process</c> at <see cref="NetworkTickRunner.TickRate"/>: receive at the start
        /// of the frame, then run up to <see cref="NetworkTickRunner.MaxTicksPerFrame"/> ticks, send at the end of the
        /// frame.
        /// <para>Independent of physics. Use a tick rate that divides the physics rate, or the two beat against each other.</para>
        /// </summary>
        FixedProcess = 2,
    }

    /// <summary>
    /// Owns the network loop: drives <see cref="NetworkServer"/> and <see cref="NetworkClient"/> (it sets their
    /// <c>ManualUpdate</c>) and gives game code a network tick.
    /// <para>
    /// One tick runs: receive, <see cref="TickStarted"/>, game code (every other node's <c>_PhysicsProcess</c> or
    /// <c>_Process</c>), <see cref="TickEnded"/>, send. Receive and send run on two helper children with process
    /// priorities <see cref="int.MinValue"/> and <see cref="int.MaxValue"/>, so they bracket every other node whatever
    /// the tree order. Without them the order depended on where the network nodes sat in the tree, and changed when a
    /// scene change added the new scene after them.
    /// </para>
    /// <para>
    /// Networking keeps running while the SceneTree is paused (the runner is <see cref="Node.ProcessModeEnum.Always"/>),
    /// so peers don't time out. <see cref="TickStarted"/> and <see cref="TickEnded"/> stop while paused unless
    /// <see cref="TickEventsWhilePaused"/> is set.
    /// </para>
    /// <para>
    /// Each step is isolated: an exception from one peer's receive or send, or from a tick event handler, is logged and
    /// the rest of the tick still runs, so a peer always flushes.
    /// </para>
    /// </summary>
    [GlobalClass]
    public partial class NetworkTickRunner : Node
    {
        private static readonly ILogger logger = LogFactory.GetLogger<NetworkTickRunner>();

        /// <summary>The server to drive. If both this and <see cref="Client"/> are unset, the parent NetworkManager's are used.</summary>
        [Export] public NetworkServer Server;
        /// <summary>The client to drive. If both this and <see cref="Server"/> are unset, the parent NetworkManager's are used.</summary>
        [Export] public NetworkClient Client;

        [Export] public NetworkUpdateMode Mode = NetworkUpdateMode.PhysicsProcess;

        /// <summary>Ticks per second, <see cref="NetworkUpdateMode.FixedProcess"/> only. PhysicsProcess uses <see cref="Engine.PhysicsTicksPerSecond"/>.</summary>
        [Export] public int TickRate = 60;

        /// <summary>Flush outgoing batches every N ticks (1 = every tick). Receiving is not affected.</summary>
        [Export] public int SendInterval = 1;

        /// <summary>
        /// PhysicsProcess and FixedProcess: also receive at the start of every idle frame. Lower latency and a better
        /// RTT, but handlers then also run outside the tick.
        /// </summary>
        [Export] public bool ReceiveEveryFrame = false;

        /// <summary>
        /// FixedProcess only: at most this many ticks per frame. Excess time is dropped, not caught up, so a slow frame
        /// can't start a spiral. PhysicsProcess follows Engine.MaxPhysicsStepsPerFrame.
        /// </summary>
        [Export] public int MaxTicksPerFrame = 5;

        /// <summary>
        /// Measure SyncSettings intervals on tick time (ticks since the session started, times <see cref="FixedDeltaTime"/>)
        /// instead of the wall clock, so an interval is a whole number of ticks. Process mode always uses the wall clock.
        /// </summary>
        [Export] public bool UseTickTimeForSyncSettings = true;

        /// <summary>Raise <see cref="TickStarted"/> and <see cref="TickEnded"/> while the SceneTree is paused. Receive and send always run.</summary>
        [Export] public bool TickEventsWhilePaused = false;

        /// <summary>The network tick. Advances every tick, also while paused, and never resets while this node lives.</summary>
        public uint Tick { get; private set; }

        /// <summary>Seconds per tick. 0 in <see cref="NetworkUpdateMode.Process"/> mode.</summary>
        public double FixedDeltaTime { get; private set; }

        /// <summary><see cref="Tick"/> times <see cref="FixedDeltaTime"/>: monotonic for as long as this node lives.</summary>
        public double TickTime => Tick * FixedDeltaTime;

        /// <summary>True between a tick's receive and its send.</summary>
        public bool InTick { get; private set; }

        /// <summary>Ticks run in the last idle frame (FixedProcess), for diagnostics.</summary>
        public int LastFrameTickCount { get; private set; }

        /// <summary>Ticks dropped because of <see cref="MaxTicksPerFrame"/> (FixedProcess), for diagnostics.</summary>
        public long DroppedTicks { get; private set; }

        /// <summary>Number of sends (flushes), for diagnostics.</summary>
        public long SendCount { get; private set; }

        /// <summary>After this tick's receive, before game code. Argument: the tick.</summary>
        public event Action<uint> TickStarted;

        /// <summary>After this tick's game code, before send. Argument: the tick.</summary>
        public event Action<uint> TickEnded;

        private NetworkTickPhase _early;
        private NetworkTickPhase _late;
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private double _lastFrameTime;
        private double _accumulator;
        private bool _sendDue;

        // tick time restarts with each session (each NetworkWorld), so the float frame time stays small and precise
        private NetworkWorld _serverTimeWorld;
        private NetworkWorld _clientTimeWorld;
        private uint _serverTimeBase;
        private uint _clientTimeBase;

        public override void _EnterTree()
        {
            // networking must keep running while the tree is paused, or peers time out.
            // Only replaces the default (Inherit), so a ProcessMode set explicitly in the scene still wins.
            if (ProcessMode == ProcessModeEnum.Inherit)
                ProcessMode = ProcessModeEnum.Always;
        }

        public override void _Ready()
        {
            if (_early != null)
                return;

            if (SendInterval < 1) SendInterval = 1;
            if (MaxTicksPerFrame < 1) MaxTicksPerFrame = 1;
            if (TickRate < 1) TickRate = 1;

            if (Server == null && Client == null && GetParent() is NetworkManager manager)
            {
                Server = manager.Server;
                Client = manager.Client;
            }
            if (Server == null && Client == null)
                logger.LogWarning($"{nameof(NetworkTickRunner)} '{Name}' has no Server or Client to drive");

            FixedDeltaTime = Mode switch
            {
                NetworkUpdateMode.PhysicsProcess => 1.0 / Engine.PhysicsTicksPerSecond,
                NetworkUpdateMode.FixedProcess => 1.0 / TickRate,
                _ => 0,
            };

            if (Server != null) Server.ManualUpdate = true;
            if (Client != null) Client.ManualUpdate = true;

            _early = new NetworkTickPhase { Name = "Receive", ProcessPriority = int.MinValue, ProcessPhysicsPriority = int.MinValue };
            _late = new NetworkTickPhase { Name = "Send", ProcessPriority = int.MaxValue, ProcessPhysicsPriority = int.MaxValue };
            switch (Mode)
            {
                case NetworkUpdateMode.Process:
                    _early.OnProcess = EarlyFrame_Process;
                    _late.OnProcess = LateFrame_Process;
                    break;
                case NetworkUpdateMode.PhysicsProcess:
                    _early.OnPhysicsProcess = EarlyPhysics;
                    _late.OnPhysicsProcess = LatePhysics;
                    if (ReceiveEveryFrame)
                        _early.OnProcess = Receive;
                    break;
                case NetworkUpdateMode.FixedProcess:
                    _early.OnProcess = EarlyFrame_Fixed;
                    _late.OnProcess = LateFrame_Fixed;
                    break;
            }

            AddChild(_early, false, InternalMode.Front);
            AddChild(_late, false, InternalMode.Back);
            _early.SetProcess(_early.OnProcess != null);
            _early.SetPhysicsProcess(_early.OnPhysicsProcess != null);
            _late.SetProcess(_late.OnProcess != null);
            _late.SetPhysicsProcess(_late.OnPhysicsProcess != null);

            _stopwatch.Start();
            _lastFrameTime = _stopwatch.Elapsed.TotalSeconds;
        }

        public override void _Notification(int what)
        {
            // when the runner is freed, let the server and client update themselves again.
            // Not _ExitTree: Godot also calls that on Reparent and RemoveChild.
            if (what != NotificationPredelete)
                return;
            if (Server != null && IsInstanceValid(Server)) Server.ManualUpdate = false;
            if (Client != null && IsInstanceValid(Client)) Client.ManualUpdate = false;
        }

        private bool RaiseEvents => TickEventsWhilePaused || !GetTree().Paused;

        #region Process mode
        private void EarlyFrame_Process()
        {
            Tick++;
            UpdateTime(useTickTime: false);
            Receive();
            InTick = true;
            if (RaiseEvents) RaiseTickStarted();
        }

        private void LateFrame_Process()
        {
            if (RaiseEvents) RaiseTickEnded();
            InTick = false;
            if (Tick % (uint)SendInterval == 0)
                Send();
        }
        #endregion

        #region PhysicsProcess mode
        private void EarlyPhysics()
        {
            Tick++;
            UpdateTime(UseTickTimeForSyncSettings);
            Receive();
            InTick = true;
            if (RaiseEvents) RaiseTickStarted();
        }

        private void LatePhysics()
        {
            if (RaiseEvents) RaiseTickEnded();
            InTick = false;
            if (Tick % (uint)SendInterval == 0)
                Send();
        }
        #endregion

        #region FixedProcess mode
        private void EarlyFrame_Fixed()
        {
            var now = _stopwatch.Elapsed.TotalSeconds;
            _accumulator += now - _lastFrameTime;
            _lastFrameTime = now;

            Receive();

            var count = 0;
            var raiseEvents = RaiseEvents;
            while (_accumulator >= FixedDeltaTime)
            {
                if (count >= MaxTicksPerFrame)
                {
                    var dropped = (long)(_accumulator / FixedDeltaTime);
                    DroppedTicks += dropped;
                    if (logger.WarnEnabled()) logger.LogWarning($"{nameof(NetworkTickRunner)}: dropping {dropped} ticks, the frame took too long");
                    _accumulator = 0;
                    break;
                }

                _accumulator -= FixedDeltaTime;
                count++;
                Tick++;
                UpdateTime(UseTickTimeForSyncSettings);
                InTick = true;
                if (raiseEvents)
                {
                    RaiseTickStarted();
                    RaiseTickEnded();
                }
                InTick = false;
                if (Tick % (uint)SendInterval == 0)
                    _sendDue = true;
            }
            LastFrameTickCount = count;
        }

        private void LateFrame_Fixed()
        {
            if (!_sendDue)
                return;
            _sendDue = false;
            Send();
        }
        #endregion

        private void UpdateTime(bool useTickTime)
        {
            if (Server != null && Server.Active)
            {
                try
                {
                    Server.UpdateTime(useTickTime ? SessionTickTime(Server.World, ref _serverTimeWorld, ref _serverTimeBase) : null);
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
            if (Client != null && Client.Active)
            {
                try
                {
                    Client.UpdateTime(useTickTime ? SessionTickTime(Client.World, ref _clientTimeWorld, ref _clientTimeBase) : null);
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
        }

        /// <summary>Tick time since <paramref name="world"/>'s first tick: one tick on its first tick, like a fresh wall clock.</summary>
        private double? SessionTickTime(NetworkWorld world, ref NetworkWorld seenWorld, ref uint baseTick)
        {
            if (FixedDeltaTime <= 0)
                return null;
            if (!ReferenceEquals(world, seenWorld))
            {
                seenWorld = world;
                baseTick = Tick - 1;
            }
            return (Tick - baseTick) * FixedDeltaTime;
        }

        private void Receive()
        {
            if (Server != null && Server.Active)
            {
                try
                {
                    Server.UpdateReceive();
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
            if (Client != null && Client.Active)
            {
                try
                {
                    Client.UpdateReceive();
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
        }

        private void Send()
        {
            SendCount++;
            // UpdateSent flushes the peer even if syncing throws; this keeps one peer's exception from skipping the other
            if (Server != null && Server.Active)
            {
                try
                {
                    Server.UpdateSent();
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
            if (Client != null && Client.Active)
            {
                try
                {
                    Client.UpdateSent();
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
        }

        private void RaiseTickStarted()
        {
            try
            {
                TickStarted?.Invoke(Tick);
            }
            catch (Exception e)
            {
                logger.LogException(e);
            }
        }

        private void RaiseTickEnded()
        {
            try
            {
                TickEnded?.Invoke(Tick);
            }
            catch (Exception e)
            {
                logger.LogException(e);
            }
        }
    }
}
