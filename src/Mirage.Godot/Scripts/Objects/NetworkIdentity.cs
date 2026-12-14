using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Mirage.Events;
using Mirage.Logging;
using Mirage.Messages;
using Mirage.RemoteCalls;
using Mirage.Serialization;

namespace Mirage
{
    /// <summary>
    /// The NetworkIdentity identifies objects across the network, between server and clients.
    /// Its primary data is a NetworkInstanceId which is allocated by the server and then set on clients.
    /// This is used in network communications to be able to lookup game objects on different machines.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     The NetworkIdentity is used to synchronize information in the object with the network.
    ///     Only the server should create instances of objects which have NetworkIdentity as otherwise
    ///     they will not be properly connected to the system.
    /// </para>
    /// <para>
    ///     For complex objects with a hierarchy of subcomponents, the NetworkIdentity must be on the root of the hierarchy.
    ///     It is not supported to have multiple NetworkIdentity components on subcomponents of a hierarchy.
    /// </para>
    /// <para>
    ///     NetworkBehaviour scripts require a NetworkIdentity on the game object to be able to function.
    /// </para>
    /// <para>
    ///     The NetworkIdentity manages the dirty state of the NetworkBehaviours of the object.
    ///     When it discovers that NetworkBehaviours are dirty, it causes an update packet to be created and sent to clients.
    /// </para>
    ///
    /// <list type="bullet">
    ///     <listheader><description>
    ///         The flow for serialization updates managed by the NetworkIdentity is:
    ///     </description></listheader>
    ///
    ///     <item><description>
    ///         Each NetworkBehaviour has a dirty mask. This mask is available inside OnSerialize as syncVarDirtyBits
    ///     </description></item>
    ///     <item><description>
    ///         Each SyncVar in a NetworkBehaviour script is assigned a bit in the dirty mask.
    ///     </description></item>
    ///     <item><description>
    ///         Changing the value of SyncVars causes the bit for that SyncVar to be set in the dirty mask
    ///     </description></item>
    ///     <item><description>
    ///         Alternatively, calling SetDirtyBit() writes directly to the dirty mask
    ///     </description></item>
    ///     <item><description>
    ///         NetworkIdentity objects are checked on the server as part of it&apos;s update loop
    ///     </description></item>
    ///     <item><description>
    ///         If any NetworkBehaviours on a NetworkIdentity are dirty, then an UpdateVars packet is created for that object
    ///     </description></item>
    ///     <item><description>
    ///         The UpdateVars packet is populated by calling OnSerialize on each NetworkBehaviour on the object
    ///     </description></item>
    ///     <item><description>
    ///         NetworkBehaviours that are NOT dirty write a zero to the packet for their dirty bits
    ///     </description></item>
    ///     <item><description>
    ///         NetworkBehaviours that are dirty write their dirty mask, then the values for the SyncVars that have changed
    ///     </description></item>
    ///     <item><description>
    ///         If OnSerialize returns true for a NetworkBehaviour, the dirty mask is reset for that NetworkBehaviour,
    ///         so it will not send again until its value changes.
    ///     </description></item>
    ///     <item><description>
    ///         The UpdateVars packet is sent to ready clients that are observing the object
    ///     </description></item>
    /// </list>
    ///
    /// <list type="bullet">
    ///     <listheader><description>
    ///         On the client:
    ///     </description></listheader>
    ///
    ///     <item><description>
    ///         an UpdateVars packet is received for an object
    ///     </description></item>
    ///     <item><description>
    ///         The OnDeserialize function is called for each NetworkBehaviour script on the object
    ///     </description></item>
    ///     <item><description>
    ///         Each NetworkBehaviour script on the object reads a dirty mask.
    ///     </description></item>
    ///     <item><description>
    ///         If the dirty mask for a NetworkBehaviour is zero, the OnDeserialize functions returns without reading any more
    ///     </description></item>
    ///     <item><description>
    ///         If the dirty mask is non-zero value, then the OnDeserialize function reads the values for the SyncVars that correspond to the dirty bits that are set
    ///     </description></item>
    ///     <item><description>
    ///         If there are SyncVar hook functions, those are invoked with the value read from the stream.
    ///     </description></item>
    /// </list>
    /// </remarks>
    [GlobalClass, Tool]
    public sealed partial class NetworkIdentity : Node
    {
        private static readonly ILogger logger = LogFactory.GetLogger<NetworkIdentity>();

        // Root, its registration and the node/identity lookups are in NetworkIdentity.Resolution.cs

        public override void _Ready()
        {
            AddToGroup(nameof(NetworkIdentity));
        }


        public NetworkSpawnSettings SpawnSettings = NetworkSpawnSettings.Default;

        /// <summary>
        /// Explicit network parent for spawning. <see cref="SpawnParentingMode.Manual"/> uses only this, and
        /// <see cref="SpawnParentingMode.Auto"/> prefers it over the tree. See <see cref="FindNetworkParent"/>.
        /// </summary>
        [Export] public NetworkIdentity NetworkParent;

        /// <summary>The ProcessMode Root had right before Mirage set it to Disabled, or null if Mirage hasn't disabled it.</summary>
        private ProcessModeEnum? _processModeBeforeDisable;

        /// <summary>
        /// Root's own ProcessMode and visibility from before Mirage first changed either (see <see cref="SetNetworkActiveState"/>),
        /// for <see cref="RestoreActiveState"/>. Null while Mirage hasn't changed them.
        /// </summary>
        private (ProcessModeEnum Mode, bool Visible)? _ownActiveState;

        /// <summary>True while a remote client's ClientObjectManager has Root's active state changed (scene objects).</summary>
        internal bool ActiveStateChangedByClient { get; set; }

        /// <summary>True while Mirage has Root Disabled (<see cref="SetNetworkActive"/>(false), or a spawn message that said it doesn't process).</summary>
        public bool DeactivatedByMirage => _processModeBeforeDisable.HasValue;

        /// <summary>True while Mirage has changed Root's ProcessMode or visibility and not put them back (<see cref="RestoreActiveState"/>).</summary>
        public bool HasNetworkActiveState => _ownActiveState.HasValue;

        /// <summary>
        /// Godot's version of Unity's SetActive, for <see cref="Root"/>. Inactive means hidden (CanvasItem and Node3D roots)
        /// and <see cref="ProcessModeEnum.Disabled"/>: hiding alone keeps a node processing, simulating physics and
        /// reporting Area overlaps, while Disabled freezes it and takes its CollisionObjects out of physics (their
        /// DisableMode defaults to Remove). The same as <see cref="SetNetworkActiveState"/>(active, active).
        /// </summary>
        public void SetNetworkActive(bool active) => SetNetworkActiveState(active, active);

        /// <summary>
        /// Sets Root's visibility (CanvasItem and Node3D roots) and whether it processes, separately: a hidden root can still
        /// process (a dead player waiting to respawn), and a visible one can be frozen. Null leaves that part as it is.
        /// <list type="bullet">
        /// <item>Not processing: Root becomes <see cref="ProcessModeEnum.Disabled"/>, and the ProcessMode it had is remembered.</item>
        /// <item>Processing: a ProcessMode Mirage disabled is restored (Inherit if it was Disabled itself); a root Mirage
        /// didn't disable only has Disabled turned into Inherit.</item>
        /// </list>
        /// The first change also remembers Root's own ProcessMode and visibility, which <see cref="RestoreActiveState"/> puts
        /// back.
        /// </summary>
        public void SetNetworkActiveState(bool? visible, bool? processing)
        {
            if (!visible.HasValue && !processing.HasValue)
                return;

            var root = Root;
            _ownActiveState ??= (root.ProcessMode, SpawnTransform.IsVisible(root));

            if (processing == true)
            {
                if (_processModeBeforeDisable.HasValue)
                {
                    var before = _processModeBeforeDisable.Value;
                    _processModeBeforeDisable = null;
                    root.ProcessMode = before != ProcessModeEnum.Disabled ? before : ProcessModeEnum.Inherit;
                }
                else if (root.ProcessMode == ProcessModeEnum.Disabled)
                {
                    root.ProcessMode = ProcessModeEnum.Inherit;
                }
            }
            else if (processing == false)
            {
                _processModeBeforeDisable ??= root.ProcessMode;
                root.ProcessMode = ProcessModeEnum.Disabled;
            }

            if (visible.HasValue)
                SpawnTransform.SetVisible(root, visible.Value);
        }

        /// <summary>
        /// Puts Root's ProcessMode and visibility back to what they were before Mirage first changed them, and forgets what
        /// Mirage remembered. Does nothing if Mirage hasn't changed them. A remote client does this for every scene object
        /// when its session ends, and before it applies a scene object's spawn values (so it starts from the scene's own).
        /// </summary>
        public void RestoreActiveState()
        {
            ActiveStateChangedByClient = false;
            _processModeBeforeDisable = null;
            if (!_ownActiveState.HasValue)
                return;

            var (mode, visible) = _ownActiveState.Value;
            _ownActiveState = null;
            var root = Root;
            root.ProcessMode = mode;
            SpawnTransform.SetVisible(root, visible);
        }

        /// <summary>
        /// Server side: the network parent this object is spawned under, following <see cref="SpawnSettings"/>.
        /// <list type="bullet">
        /// <item><see cref="SpawnParentingMode.None"/>, or a scene object: none.</item>
        /// <item><see cref="SpawnParentingMode.Manual"/>: <see cref="NetworkParent"/>.</item>
        /// <item><see cref="SpawnParentingMode.Auto"/>: <see cref="NetworkParent"/> if set, otherwise the nearest ancestor of
        /// <see cref="Root"/> that is the Root of an object spawned in the same world.</item>
        /// </list>
        /// Null if there is none, or it isn't spawned.
        /// </summary>
        internal NetworkIdentity FindNetworkParent()
        {
            var mode = SpawnSettings.SendParent;
            if (mode == SpawnParentingMode.None || IsSceneObject)
                return null;

            var parent = NetworkParent;
            if (parent != null && !IsInstanceValid(parent))
                parent = null;

            if (parent == null && mode == SpawnParentingMode.Auto && World != null)
            {
                for (var node = Root.GetParent(); node != null; node = node.GetParent())
                {
                    var found = FindOnRoot(node);
                    if (found != null && found != this && found.IsSpawned && found.World == World)
                    {
                        parent = found;
                        break;
                    }
                }
            }

            if (parent == null || parent == this || !parent.IsSpawned || parent.World != World)
                return null;
            return parent;
        }

        /// <summary>
        /// Returns true if running as a client and this object was spawned by a server.
        /// </summary>
        public bool IsClient => IsSpawned && Client != null && Client.Active;

        /// <summary>
        /// Returns true if NetworkServer.active and server is not stopped.
        /// </summary>
        public bool IsServer => IsSpawned && Server != null && Server.Active;

        /// <summary>
        /// Returns true if we're on host mode.
        /// </summary>
        [System.Obsolete("use IsHost instead")]
        public bool IsLocalClient => IsHost;
        /// <summary>
        /// Returns true if we're on host mode.
        /// </summary>
        public bool IsHost => IsSpawned && Server != null && Server.IsHost;

        /// <summary>
        /// This returns true if this object is the one that represents the player on the local machine.
        /// <para>This is set when the server has spawned an object for this particular client.</para>
        /// </summary>
        public bool IsMainCharacter => IsSpawned && Client != null && Client.Player?.Identity == this;

        /// <summary>
        /// This returns true if this object is the authoritative player object on the client.
        /// <para>This value is determined at runtime. For most objects, authority is held by the server.</para>
        /// <para>For objects that had their authority set by AssignClientAuthority on the server, this will be true on the client that owns the object. NOT on other clients.</para>
        /// </summary>
        public bool HasAuthority { get; internal set; }

        /// <summary>
        /// The set of network connections (players) that can see this object.
        /// </summary>
        public readonly HashSet<NetworkPlayer> observers = new HashSet<NetworkPlayer>();

        /// <summary>
        /// Unique identifier for this particular object instance, used for tracking objects between networked clients and the server.
        /// <para>This is a unique identifier for this particular GameObject instance. Use it to track GameObjects between networked clients and the server.</para>
        /// </summary>
        public uint NetId { get; internal set; }

        /// <summary>
        /// The scene object id: the level's hash in the upper 32 bits, the hash of the identity's path in the level in the
        /// lower 32 bits. Set by the level's <see cref="NetworkScene"/> when it enters the tree; null for every other identity.
        /// <para>Separate from <see cref="PrefabHash"/>, so a scene object can never be mistaken for a prefab.</para>
        /// </summary>
        internal ulong? SceneId { get; set; }

        /// <summary>The level part of <see cref="SceneId"/> (what the spawn message carries as SceneHash).</summary>
        internal int? SceneHash => SceneId.HasValue ? (int)(SceneId.Value >> 32) : null;

        /// <summary>
        /// Is this object part of a scene and have a Scene Id?
        /// </summary>
        /// <returns></returns>
        public bool IsSceneObject => SceneId.HasValue;

        /// <summary>
        /// Is this object a prefab and have a <see cref="PrefabHash"/> so that it can be spawned over the network
        /// </summary>
        /// <returns></returns>
        public bool IsPrefab => !IsSceneObject && PrefabHash != 0;

        /// <summary>
        /// Has this object been spawned and have a <see cref="NetId"/>
        /// </summary>
        /// <returns></returns>
        public bool IsSpawned => NetId != 0;

        /// <summary>
        /// The NetworkServer associated with this NetworkIdentity.
        /// </summary>
        public NetworkServer Server { get; internal set; }

        /// <summary>
        /// The world this object exists in
        /// </summary>
        public NetworkWorld World { get; internal set; }

        public SyncVarSender SyncVarSender { get; internal set; }

        /// <summary>
        /// True while applying spawn payload within OnDeserializeAll
        /// <para>Can be used inside syncvar hooks to tell if object has just spawned</para>
        /// </summary>
        public bool InitialState { get; private set; }

        public ServerObjectManager ServerObjectManager { get; private set; }

        /// <summary>
        /// The NetworkClient associated with this NetworkIdentity.
        /// </summary>
        public NetworkClient Client { get; internal set; }

        /// <summary>
        /// The ClientObjectManager is present only for client instances.
        /// </summary>
        public ClientObjectManager ClientObjectManager { get; private set; }
        private NetworkPlayer _owner;

        /// <summary>
        /// The NetworkPlayer that owns this object. This property is only valid on server
        /// <para>Use it to return details such as the connection&apos;s identity, IP address and ready status.</para>
        /// </summary>
        public NetworkPlayer OwnerPlayer => _owner;

        /// <summary>
        /// Old name of <see cref="OwnerPlayer"/>. It hides <see cref="Node.Owner"/>, Godot's scene-ownership pointer that
        /// packing and saving use, so <c>identity.Owner</c> and <c>((Node)identity).Owner</c> returned different things.
        /// </summary>
        [Obsolete("Use OwnerPlayer. NetworkIdentity.Owner hides Node.Owner, Godot's scene ownership.")]
        public new NetworkPlayer Owner => _owner;

        internal void SetOwner(NetworkPlayer player)
        {
            // do nothing if value is the same
            if (_owner == player)
                return;

            // if owner is already set, then we can only set it to null
            if (_owner != null && player != null)
                throw new InvalidOperationException($"Object '{this}' (NetID {NetId}) already has an owner. Please call RemoveClientAuthority() first.");

            if (_owner != null)
            {
                // invoke OnAuthority for remove owner and then again if there is new owner
                // world can be null if owner is set before object is spawned
                World?.InvokeOnAuthorityChanged(this, false, _owner);
                _owner.RemoveOwnedObject(this);
            }

            _owner = player;
            _owner?.AddOwnedObject(this);

            // if authority changes, we need to check if we are still allowed to sync to/from this instance
            foreach (var comp in NetworkNodeSyncVars)
                comp.UpdateSyncObjectShouldSync();

            _onOwnerChanged.Invoke(_owner);

            // only invoke again if new owner is not null
            if (_owner != null)
                World?.InvokeOnAuthorityChanged(this, true, _owner);
        }


        private INetworkNode[] _networkBehavioursCache;
        private NetworkNodeSyncVars[] _networkBehavioursWithSyncVarCache;

        /// <summary>
        /// True from the moment the object starts spawning until <see cref="NetworkReset"/>.
        /// While frozen, the network node list (and so every ComponentIndex) does not change: it is part of the wire format.
        /// </summary>
        private bool _behavioursFrozen;

        /// <summary>
        /// The network nodes of this object, in ComponentIndex order. See <see cref="CollectNetworkNodes"/> for the rule.
        /// <para>
        /// Cache policy: the list is collected again when the object starts spawning, kept unchanged while it is spawned,
        /// and dropped by <see cref="NetworkReset"/> (unspawn, pooling). Reading it before spawn gives the current tree
        /// but does not freeze it.
        /// </para>
        /// </summary>
        public INetworkNode[] NetworkBehaviours
        {
            get
            {
                if (_networkBehavioursCache == null)
                {
                    if (logger.LogEnabled()) logger.Log($"Finding NetworkBehaviours for {Name}");
                    _networkBehavioursCache = BuildBehaviourArray();
                }
                return _networkBehavioursCache;
            }
        }

        private INetworkNode[] BuildBehaviourArray() => ToBehaviourArray(CollectNetworkNodes());

        private INetworkNode[] ToBehaviourArray(List<Node> nodes)
        {
            // the component index is written as a byte
            if (nodes.Count > byte.MaxValue)
                throw new InvalidOperationException($"{this} has {nodes.Count} network nodes. Only {byte.MaxValue} are allowed per NetworkIdentity.");

            var array = new INetworkNode[nodes.Count];
            for (var i = 0; i < nodes.Count; i++)
                array[i] = (INetworkNode)nodes[i];
            return array;
        }

        /// <summary>
        /// The first network node of type <typeparamref name="T"/> on this object (ComponentIndex order), or null.
        /// <para>
        /// Use it instead of searching the tree from the identity or from Root: in the leaf layout the identity has no
        /// children, and a search from Root can return a node of a nested object (an item the player is carrying).
        /// </para>
        /// </summary>
        public T GetNetworkNode<T>() where T : class
        {
            foreach (var node in NetworkBehaviours)
            {
                if (node is T t)
                    return t;
            }
            return null;
        }

        /// <summary>
        /// Index of <paramref name="node"/> in <see cref="NetworkBehaviours"/>, or -1.
        /// </summary>
        public int IndexOf(INetworkNode node)
        {
            var behaviours = NetworkBehaviours;
            for (var i = 0; i < behaviours.Length; i++)
            {
                if (ReferenceEquals(behaviours[i], node))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Called when the object starts spawning (server or client). Collects the network nodes from the current tree,
        /// pushes this identity and each node's index into the node's <see cref="NetworkNodeState"/>, and freezes the
        /// list until <see cref="NetworkReset"/>.
        /// </summary>
        private void PrepareBehavioursForSpawn()
        {
            if (_behavioursFrozen)
                return;

            // anything collected before spawn (SetOwner, user code) may be stale: drop it and collect again
            ReleaseBehaviourCaches();
            var sharingRoot = new List<NetworkIdentity>();
            var nodes = CollectNetworkNodes(null, sharingRoot);
            ThrowIfRootShared(sharingRoot);
            var behaviours = _networkBehavioursCache = ToBehaviourArray(nodes);
            for (var i = 0; i < behaviours.Length; i++)
            {
                // a node without state (unwoven) finds its identity and index from the tree
                behaviours[i].NetworkState?.Assign(this, i);
                if (behaviours[i] is NetworkBehaviour nb)
                    nb.OnSpawnStateAssigned();
            }
            _behavioursFrozen = true;
        }

        /// <summary>
        /// Another identity uses this identity's Root (typically sibling identities in the old container layout, not
        /// migrated to <c>_root = "."</c>). Each would collect the other's nodes, and the last one to spawn would win the
        /// shared nodes' state, so refuse to spawn either.
        /// </summary>
        private void ThrowIfRootShared(List<NetworkIdentity> sharingRoot)
        {
            var root = Root;
            // also one outside Root's subtree that registered the same Root (a custom Root path)
            var registered = GetRegistered(root);
            if (registered != null && registered != this && !sharingRoot.Contains(registered))
                sharingRoot.Add(registered);
            if (sharingRoot.Count == 0)
                return;

            var others = string.Join(", ", sharingRoot.Select(x => $"'{DescribeNode(x)}'"));
            throw new InvalidOperationException(
                $"Can't spawn '{DescribeNode(this)}': {others} also {(sharingRoot.Count == 1 ? "uses" : "use")} '{DescribeNode(root)}' as Root, " +
                "so they would network each other's nodes. Set _root to \".\" on a container identity (its network nodes are " +
                "its children), or move one of them under its own root node.");
        }

        /// <summary>
        /// Drops the network node list and everything derived from it: the SyncVar wrappers (unsubscribing them from their
        /// SyncObjects), the RPC collection, the visibility lookup, and the identity and index pushed into each node.
        /// </summary>
        private void ReleaseBehaviourCaches()
        {
            var syncVarsCache = _networkBehavioursWithSyncVarCache;
            var nodes = _networkBehavioursCache;

            // drop the lists first: a node that fails below must not leave a frozen list behind
            _networkBehavioursCache = null;
            _networkBehavioursWithSyncVarCache = null;
            _remoteCallCollection = null;
            _visibility = null;
            _behavioursFrozen = false;

            // each node on its own: one that fails doesn't stop the others' cleanup
            if (syncVarsCache != null)
            {
                foreach (var syncVars in syncVarsCache)
                {
                    try
                    {
                        syncVars.Detach();
                    }
                    catch (Exception e)
                    {
                        logger.LogException(e);
                    }
                }
            }

            if (nodes != null)
            {
                foreach (var node in nodes)
                {
                    if (node is GodotObject obj && !IsInstanceValid(obj))
                        continue;
                    try
                    {
                        // no state: an unwoven node, nothing was pushed into it
                        node.NetworkState?.Clear(this);
                    }
                    catch (Exception e)
                    {
                        logger.LogException(e);
                    }
                }
            }
        }

        private NetworkNodeSyncVars[] NetworkNodeSyncVars
        {
            get
            {
                if (_networkBehavioursWithSyncVarCache is null)
                {
                    // a node without state (unwoven) has no sync state. Both peers skip it, so the wire indexes match.
                    _networkBehavioursWithSyncVarCache = NetworkBehaviours
                        .OfType<INetworkNodeWithSyncVar>()
                        .Where(x => x.NetworkState != null)
                        .Select(x => new NetworkNodeSyncVars(x, this))
                        .ToArray();
                }

                return _networkBehavioursWithSyncVarCache;
            }
        }

        /// <summary>
        /// True if <paramref name="comp"/>'s node was freed while the object is spawned. That is a mistake (the node list is
        /// fixed while spawned, so the node keeps its index on both peers), but it must cost only that node: the caller
        /// skips it. Throwing here threw every frame from the send loop, or failed the message (and disconnected the
        /// sender) on the receiving side. Reported once per node, without touching the freed node's native side.
        /// </summary>
        private bool IsBehaviourFreed(NetworkNodeSyncVars comp)
        {
            if (comp.Node is not GodotObject obj || IsInstanceValid(obj))
                return false;

            if (!comp._freedReported)
            {
                comp._freedReported = true;
                logger.LogError(FreedNodeMessage(comp.Node, "its SyncVars and SyncObjects are no longer sent or received"));
            }
            return true;
        }

        /// <summary>The error for a network node freed while its object is spawned. Reads only managed state.</summary>
        internal string FreedNodeMessage(INetworkNode node, string consequence)
        {
            return $"A network node of {this} ({node.GetType().Name}, ComponentIndex {node.NetworkState?.ComponentIndex ?? IndexOf(node)}) " +
                $"was freed while the object is spawned; {consequence}. The network node list is fixed while spawned: remove " +
                "network nodes only after unspawning, or give the removable part its own NetworkIdentity.";
        }

        private INetworkVisibility _visibility;
        /// <summary>
        /// Returns the NetworkVisibility behaviour on this gameObject, or a default visibility where all objects are visible.
        /// <para>Note: NetworkVisibility must be on same gameObject has NetworkIdentity, not on a child object</para>
        /// </summary>
        public INetworkVisibility Visibility
        {
            get
            {
                if (_visibility is null)
                {
                    // try get behaviour, otherwise just set default class
                    var visibilityBehaviour = NetworkBehaviours.OfType<NetworkVisibility>().FirstOrDefault();
                    if (visibilityBehaviour != null)
                        _visibility = visibilityBehaviour;
                    else
                    {
                        if (ServerObjectManager == null)
                            throw new InvalidOperationException("Can't get default Visibility before object is spawned");

                        var defaultVisibility = ServerObjectManager.DefaultVisibility;
                        if (defaultVisibility is null)
                            throw new InvalidOperationException("DefaultVisibility was null on ObjectManager, make sure ServerObjectManager has referecne to server, and server has started");

                        _visibility = defaultVisibility;
                    }
                }

                return _visibility;
            }
        }

        [Export]
        public int PrefabHash;

        private AddLateEvent _onStartServer = new AddLateEvent();
        private AddLateEvent _onStartClient = new AddLateEvent();
        private AddLateEvent _onStartLocalPlayer = new AddLateEvent();
        private AddLateEvent<bool> _onAuthorityChanged = new AddLateEvent<bool>();
        private AddLateEvent<NetworkPlayer> _onOwnerChanged = new AddLateEvent<NetworkPlayer>();
        private AddLateEvent _onStopClient = new AddLateEvent();
        private AddLateEvent _onStopServer = new AddLateEvent();
        private bool _clientStarted;
        private bool _localPlayerStarted;
        private bool _hadAuthority;

        /// <summary>
        /// This is invoked for NetworkBehaviour objects when they become active on the server.
        /// <para>This could be triggered by NetworkServer.Start() for objects in the scene, or by ServerObjectManager.Spawn() for objects you spawn at runtime.</para>
        /// <para>This will be called for objects on a "host" as well as for object on a dedicated server.</para>
        /// <para>OnStartServer is invoked before this object is added to collection of spawned objects</para>
        /// </summary>
        public IAddLateEvent OnStartServer => _onStartServer;

        /// <summary>
        /// Called on every NetworkBehaviour when it is activated on a client.
        /// <para>Objects on the host have this function called, as there is a local client on the host. The values of SyncVars on object are guaranteed to be initialized
        /// correctly with the latest state from the server when this function is called on the client.</para>
        /// </summary>
        public IAddLateEvent OnStartClient => _onStartClient;

        /// <summary>
        /// Called when the local player object has been set up.
        /// <para>This happens after OnStartClient(), as it is triggered by an ownership message from the server. This is an appropriate place to activate components or
        /// functionality that should only be active for the local player, such as cameras and input.</para>
        /// </summary>
        public IAddLateEvent OnStartLocalPlayer => _onStartLocalPlayer;

        /// <summary>
        /// This is invoked on behaviours that have authority given or removed, see <see cref="HasAuthority">NetworkIdentity.hasAuthority</see>
        /// <para>This is called after <see cref="OnStartServer">OnStartServer</see> and before <see cref="OnStartClient">OnStartClient.</see></para>
        /// <para>
        /// When <see cref="AssignClientAuthority"/> or <see cref="RemoveClientAuthority"/> is called on the server, this will be called on the client that owns the object.
        /// </para>
        /// <para>
        /// When an object is spawned with <see cref="ServerObjectManager.Spawn">ServerObjectManager.Spawn</see> with a NetworkConnection parameter included,
        /// this will be called on the client that owns the object.
        /// </para>
        /// <para>NOTE: this even is only called for client and host</para>
        /// </summary>
        public IAddLateEvent<bool> OnAuthorityChanged => _onAuthorityChanged;

        /// <summary>
        /// This is invoked on behaviours that have an owner assigned.
        /// <para>This even is only called on server</para>
        /// <para>See <see cref="OnAuthorityChanged"/> for more comments on owner and authority</para>
        /// </summary>
        public IAddLateEvent<NetworkPlayer> OnOwnerChanged => _onOwnerChanged;

        /// <summary>
        /// This is invoked on clients when the server has caused this object to be destroyed.
        /// <para>This can be used as a hook to invoke effects or do client specific cleanup.</para>
        /// </summary>
        ///<summary>Called on clients when the server destroys the GameObject.</summary>
        public IAddLateEvent OnStopClient => _onStopClient;

        /// <summary>
        /// This is called on the server when the object is unspawned
        /// </summary>
        /// <remarks>Can be used as hook to save player information</remarks>
        public IAddLateEvent OnStopServer => _onStopServer;

        /// <summary>
        /// this is used when a connection is destroyed, since the "observers" property is read-only
        /// </summary>
        /// <param name="player"></param>
        internal void RemoveObserverInternal(NetworkPlayer player)
        {
            observers.Remove(player);
        }

        /// <summary>
        /// Registers <see cref="Root"/> when this node gets a parent, and unspawns the object when this node is freed
        /// before Root's <see cref="NetworkRootWatcher"/> unspawned it: on the server it is destroyed for every client, on a
        /// remote client it is stopped and forgotten (see <see cref="ClientObjectManager.OnIdentityFreedLocally"/>).
        /// </summary>
        /// <remarks>
        /// Unspawning must not use _ExitTree: Godot also calls that on Reparent and RemoveChild, which would
        /// unspawn the object for every client. Removing a spawned object from the tree without freeing it
        /// (for example to pool it) leaves it spawned; call ServerObjectManager.Destroy to unspawn it.
        /// <para>
        /// When Root is freed (QueueFree, Free, a freed ancestor, a scene change) the watcher unspawns the object first,
        /// while every node is alive. This PREDELETE covers the identity node freed on its own (Root stays), an identity
        /// that is its own Root (its PREDELETE runs before its children are freed), and Root freed before its watcher was
        /// added (the watcher is added at spawn, or later in the frame if Root was busy with its children then).
        /// </para>
        /// <para>
        /// Registration uses NOTIFICATION_PARENTED, which Godot also sends during PackedScene.Instantiate, so a prefab
        /// instance resolves before it is added to the tree. This class is sealed; C# _Notification overrides don't call
        /// the base class automatically, so a subclass would have to call base._Notification.
        /// </para>
        /// </remarks>
        public override void _Notification(int what)
        {
            switch ((long)what)
            {
                case NotificationParented:
                    RegisterRoot();
                    break;
                case NotificationUnparented:
                    UnregisterRoot();
                    break;
                case NotificationPredelete:
                    UnregisterRoot();
                    // If false the object has already been unspawned
                    // if it is still true, then we need to unspawn it.
                    UnspawnFreedObject();
                    break;
            }
        }

        /// <summary>
        /// This object is being freed while it is spawned. On the server (host included) it is destroyed for every client;
        /// destroyServerObject is false because the node is already being freed. On a remote client it was freed here
        /// before the server destroyed it (its scene was unloaded, or its network parent was freed): it is stopped and
        /// forgotten.
        /// </summary>
        private void UnspawnFreedObject()
        {
            if (IsServer)
                ServerObjectManager.Destroy(this, destroyServerObject: false);
            else if (IsClient)
                ClientObjectManager?.OnIdentityFreedLocally(this);
        }

        private NetworkRootWatcher _rootWatcher;
        private bool _rootWatcherPending;

        /// <summary>Root, while this identity listens to its ChildOrderChanged (see <see cref="OnRootChildOrderChanged"/>).</summary>
        private Node _watchedRoot;
        /// <summary>Root's child count, internal children included, when it last changed: tells an addition from a removal.</summary>
        private int _watchedRootChildCount;
        /// <summary>True while this identity adds or moves the watcher itself.</summary>
        private bool _movingRootWatcher;

        /// <summary>At spawn, on the server and on a remote client: make sure Root has a <see cref="NetworkRootWatcher"/>.</summary>
        private void WatchRoot()
        {
            if (_rootWatcher != null || _rootWatcherPending)
                return;

            // At once when Root can take a child now, so a Root freed with Free() in the frame it spawned is covered too.
            // This runs in the middle of the spawn (on the server before NetId is set, so IsServer is still false).
            if (CanChangeChildrenNow(Root))
            {
                AttachRootWatcher();
                return;
            }

            // Deferred: Root is busy adding its children (a spawn from a child's _EnterTree or _Ready while Root enters
            // the tree), and add_child fails then. Deferred calls run before the frame's queued frees, so a QueueFree in
            // the same frame is still covered. Until then this identity's own PREDELETE unspawns the object.
            _rootWatcherPending = true;
            Callable.From(AttachRootWatcherDeferred).CallDeferred();
        }

        /// <summary>
        /// False while <paramref name="node"/> may be busy with its children: it is inside the tree but not ready yet, so it
        /// is entering the tree and its children's _EnterTree and _Ready are running. Godot refuses add_child and
        /// remove_child on a busy node. Not caught: a node that re-enters the tree is ready already.
        /// </summary>
        private static bool CanChangeChildrenNow(Node node)
            => node == null || !IsInstanceValid(node) || !node.IsInsideTree() || node.IsNodeReady();

        private void AttachRootWatcherDeferred()
        {
            _rootWatcherPending = false;
            // unspawned (or freed) before the deferred call ran
            if (!IsInstanceValid(this) || !(IsServer || IsClient))
                return;
            AttachRootWatcher();
        }

        /// <param name="unconfirmed">See <see cref="NetworkRootWatcher.Unconfirmed"/>.</param>
        private void AttachRootWatcher(bool unconfirmed = false)
        {
            if (_rootWatcher != null)
                return;

            var root = Root;
            // an identity that is its own Root needs none: its PREDELETE runs before its children are freed
            if (root == this || !IsInstanceValid(root))
                return;

            var watcher = new NetworkRootWatcher { Name = nameof(NetworkRootWatcher) };
            watcher.Watch(this);
            if (unconfirmed)
                watcher.MarkUnconfirmed();
            _rootWatcher = watcher;
            _movingRootWatcher = true;
            try
            {
                root.AddChild(watcher, false, InternalMode.Back);
            }
            finally
            {
                _movingRootWatcher = false;
            }
            ListenToRoot(root);
        }

        /// <summary>
        /// Godot frees a node's children the most recently added first, whatever their order in the tree (MoveChild and
        /// InternalMode don't change it). A node added to Root after the watcher, such as a network node reparented directly
        /// under Root after the spawn, would be freed before the watcher unspawns the object. So the identity listens to
        /// Root's ChildOrderChanged, and adds the watcher again after every addition.
        /// </summary>
        private void ListenToRoot(Node root)
        {
            if (_watchedRoot != root)
            {
                StopListeningToRoot();
                _watchedRoot = root;
                root.ChildOrderChanged += OnRootChildOrderChanged;
            }
            _watchedRootChildCount = root.GetChildCount(true);
        }

        private void StopListeningToRoot()
        {
            var root = _watchedRoot;
            _watchedRoot = null;
            if (root != null && IsInstanceValid(root))
                root.ChildOrderChanged -= OnRootChildOrderChanged;
        }

        /// <summary>
        /// Root's children changed (Godot emits this inside and outside the tree). After an addition the watcher is removed
        /// and added again, so it is the last child added. Godot refuses add_child on a node that is busy with its children,
        /// so an addition that went through means Root isn't busy now, and the watcher can be moved at once.
        /// </summary>
        private void OnRootChildOrderChanged()
        {
            var root = _watchedRoot;
            if (_movingRootWatcher || root == null || !IsInstanceValid(root))
                return;

            var count = root.GetChildCount(true);
            var added = count > _watchedRootChildCount;
            _watchedRootChildCount = count;

            var watcher = _rootWatcher;
            if (!added || watcher == null || !IsInstanceValid(watcher) || watcher.GetParent() != root)
                return;

            _movingRootWatcher = true;
            try
            {
                root.RemoveChild(watcher);
                root.AddChild(watcher, false, InternalMode.Back);
            }
            finally
            {
                _movingRootWatcher = false;
            }
            _watchedRootChildCount = root.GetChildCount(true);
        }

        /// <summary>
        /// A remote client unspawned a prefab instance and is freeing its Root: the watcher dies with Root and must not
        /// report it.
        /// </summary>
        internal void DisarmRootWatcher()
        {
            _rootWatcher?.Disarm();
            _rootWatcher = null;
            StopListeningToRoot();
        }

        /// <summary>NetworkReset: the object no longer needs unspawning when Root is freed.</summary>
        private void ReleaseRootWatcher()
        {
            var watcher = _rootWatcher;
            _rootWatcher = null;
            StopListeningToRoot();
            if (watcher == null || !IsInstanceValid(watcher))
                return;

            watcher.Disarm();
            // QueueFree, not RemoveChild: NetworkReset can run inside a tree notification, while Root is busy
            watcher.QueueFree();
        }

        /// <summary>
        /// Root's watcher is being freed. If Root is being freed, every node of the object is still alive: unspawn it now.
        /// If only the watcher is (game code freed it, or every child of Root), the object stays spawned and a new watcher
        /// takes its place.
        /// </summary>
        internal void OnRootWatcherFreed(NetworkRootWatcher watcher)
        {
            if (_rootWatcher != watcher)
                return;
            // it is being freed: NetworkReset must leave it alone
            _rootWatcher = null;
            StopListeningToRoot();

            var root = Root;
            // Godot takes a freed node out of its parent, and so out of the tree, before it frees the node's children.
            // Root still in the tree, or with a parent: only the watcher is being freed. (A watcher moved away from Root
            // says nothing about Root either.)
            if (root == null || !IsInstanceValid(root) || watcher.GetParent() != root || root.IsInsideTree() || root.GetParent() != null)
            {
                WatchRoot();
                return;
            }

            // Root is out of the tree with no parent: either it is being freed, or only the watcher is (Root was taken out of
            // the tree and kept). A new watcher added now tells them apart: it is Root's last child, so if Root is being
            // freed Godot frees it next, before Root's other children, while it is still unconfirmed.
            if (watcher.Unconfirmed)
                UnspawnFreedObject();
            else
                AttachRootWatcher(unconfirmed: true);
        }

        internal void StartServer()
        {
            if (logger.LogEnabled()) logger.Log($"OnStartServer invoked on '{this}' (NetId: {NetId})");

            // update sync direction before invoking start callback
            // need to do this because IsServer might now be set when it previosuly wasn't
            foreach (var comp in NetworkNodeSyncVars)
                comp.UpdateSyncObjectShouldSync();

            _onStartServer.Invoke();
        }

        internal void StopServer()
        {
            _onStopServer.Invoke();
        }

        internal void StartClient()
        {
            if (_clientStarted)
                return;

            // update sync direction before invoking start callback
            // need to do this because IsClient/Owner might now be set when it previosuly wasn't
            foreach (var comp in NetworkNodeSyncVars)
                comp.UpdateSyncObjectShouldSync();

            _clientStarted = true;
            _onStartClient.Invoke();
        }

        internal void StartLocalPlayer()
        {
            if (_localPlayerStarted)
                return;
            _localPlayerStarted = true;

            _onStartLocalPlayer.Invoke();
        }

        internal void NotifyAuthority()
        {
            // if authority changes, we need to check if we are still allowed to sync to/from this instance
            foreach (var comp in NetworkNodeSyncVars)
                comp.UpdateSyncObjectShouldSync();

            if (!_hadAuthority && HasAuthority)
                CallStartAuthority();
            if (_hadAuthority && !HasAuthority)
                CallStopAuthority();
            _hadAuthority = HasAuthority;
        }

        internal void CallStartAuthority()
        {
            _onAuthorityChanged.Invoke(true);

            // dont invoke in host mode, server will invoke it when owner is changed
            if (!IsServer)
                World.InvokeOnAuthorityChanged(this, true, null);
        }

        internal void CallStopAuthority()
        {
            _onAuthorityChanged.Invoke(false);

            // dont invoke in host mode, server will invoke it when owner is changed
            if (!IsServer)
                World.InvokeOnAuthorityChanged(this, false, null);
        }

        /// <summary>
        /// Check if observer can be seen by player.
        /// <returns></returns>
        internal bool OnCheckObserver(NetworkPlayer player)
        {
            return Visibility.OnCheckObserver(player);
        }

        internal void StopClient()
        {
            _onStopClient.Invoke();
        }

        // random number that is unlikely to appear in a regular data stream
        private const byte BARRIER = 171;

        // paul: readstring bug prevention: https://issuetracker.unity3d.com/issues/unet-networkwriter-dot-write-causing-readstring-slash-readbytes-out-of-range-errors-in-clients
        // -> OnSerialize writes componentData, barrier, componentData, barrier,componentData,...
        // -> OnDeserialize carefully extracts each data, then deserializes the barrier and check it
        //    -> If we read too many or too few bytes,  the barrier is very unlikely to match
        //    -> we can properly track down errors
        /// <summary>
        /// Serializes component and its lengths
        /// </summary>
        /// <param name="comp"></param>
        /// <param name="writer"></param>
        /// <param name="initialState"></param>
        /// <returns></returns>
        /// <remarks>
        /// paul: readstring bug prevention
        /// <see cref="https://issuetracker.unity3d.com/issues/unet-networkwriter-dot-write-causing-readstring-slash-readbytes-out-of-range-errors-in-clients"/>
        /// <list type="bullet">
        ///     <item><description>
        ///         OnSerialize writes componentData, barrier, componentData, barrier,componentData,...
        ///     </description></item>
        ///     <item><description>
        ///         OnDeserialize carefully extracts each data, then deserializes the barrier and check it
        ///     </description></item>
        ///     <item><description>
        ///         If we read too many or too few bytes,  the barrier is very unlikely to match
        ///     </description></item>
        ///     <item><description>
        ///         We can properly track down errors
        ///     </description></item>
        /// </list>
        /// </remarks>
        private void OnSerialize(int i, NetworkNodeSyncVars comp, NetworkWriter writer, bool initialState)
        {
            // write index as byte [0..255]
            writer.WriteByte((byte)i);

            comp.OnSerialize(writer, initialState);
            if (logger.LogEnabled()) logger.Log($"OnSerializeSafely written for '{comp.Node.Name}', Component '{comp.GetType()}'");

            // serialize a barrier to be checked by the deserializer
            writer.WriteByte(BARRIER);
        }

        /// <summary>
        /// serialize all components using dirtyComponentsMask
        /// <para>check ownerWritten/observersWritten to know if anything was written</para>
        /// <para>We pass dirtyComponentsMask into this function so that we can check if any Components are dirty before creating writers</para>
        /// </summary>
        /// <param name="initialState"></param>
        /// <param name="ownerWriter"></param>
        /// <param name="observersWriter"></param>
        internal (bool ownerWritten, bool observersWritten) OnSerializeAll(bool initialState, NetworkWriter ownerWriter, NetworkWriter observersWriter)
        {
            // how many times it written to (NOT BYTES)
            var ownerWritten = 0;
            var observersWritten = 0;


            var components = NetworkNodeSyncVars;
            // store time as variable so we dont have to call property for each component
            var now = (float)World.Time.LocalFrameTime;

            // serialize all components
            for (var i = 0; i < components.Length; ++i)
            {
                var comp = components[i];
                if (IsBehaviourFreed(comp))
                {
                    // its changes can't be sent any more; drop them, or the object would stay dirty for good
                    comp.ClearDirtyBits();
                    continue;
                }

                // always sync for initial
                // so check ShouldSync if initial is false
                if (!initialState && !comp.ShouldSync(now))
                    continue;

                // check if we should be writing this components
                if (!comp.SyncSettings.ShouldSyncFrom(this, false))
                {
                    // A new observer needs the whole state, also of what the owner syncs: the server has the last values
                    // the owner sent, and relays only changes made after the observer was added. Observers only: the
                    // owner is the authority, and a spawn message sent to it again (AssignClientAuthority, a respawn) must
                    // not overwrite values it has set and not yet sent.
                    if (initialState && IsServer && IsOwnerStateForObservers(comp.SyncSettings))
                    {
                        OnSerialize(i, comp, observersWriter, initialState);
                        observersWritten++;
                    }
                    continue;
                }

                if (logger.LogEnabled()) logger.Log($"OnSerializeAllSafely: '{Name}', component '{comp.GetType()}', initial state: '{initialState}'");


                // if only observers, then just write directly to observersWriter
                if (comp.SyncSettings.ToObserverWriterOnly(this))
                {
                    OnSerialize(i, comp, observersWriter, initialState);
                    observersWritten++;
                }
                // else write to ownerWriter (for owner or server) then coy into observer writer 
                else
                {
                    // remember start position in case we need to copy it into
                    // observers writer too
                    var startBitPosition = ownerWriter.BitPosition;

                    OnSerialize(i, comp, ownerWriter, initialState);
                    ownerWritten++;

                    // should copy to observer writer
                    if (comp.SyncSettings.CopyToObservers(this))
                    {
                        // copy into observersWriter too if SyncMode.Observers
                        // -> faster than doing full serialize again
                        // -> we copy instead of calling OnSerialize again because
                        //    we don't know what magic the user does in OnSerialize.
                        // -> it's not guaranteed that calling it twice gets the
                        //    same result
                        // -> it's not guaranteed that calling it twice doesn't mess
                        //    with the user's OnSerialize timing code etc.
                        // => so we just copy the result without touching
                        //    OnSerialize again
                        var bitLength = ownerWriter.BitPosition - startBitPosition;
                        observersWriter.CopyFromWriter(ownerWriter, startBitPosition, bitLength);
                        observersWritten++;
                    }
                }
            }

            return (ownerWritten > 0, observersWritten > 0);
        }

        /// <summary>
        /// State the owner syncs to the server and the observers (From Owner, To Observers). The server can't sync it from
        /// its own copy, which it has no authority over, but that copy holds the last values the owner sent.
        /// </summary>
        private static bool IsOwnerStateForObservers(SyncSettings settings)
        {
            return (settings.From & SyncFrom.Owner) != 0 && (settings.To & SyncTo.ObserversOnly) != 0;
        }

        // Determines if there are changes in any component that have not
        // been synchronized yet. Probably due to not meeting the syncInterval
        internal bool StillDirty()
        {
            foreach (var behaviour in NetworkNodeSyncVars)
            {
                if (behaviour.AnyDirtyBits())
                    return true;
            }
            return false;
        }

        internal void OnDeserializeAll(NetworkReader reader, bool initialState)
        {
            // set InitialState before deserializing so that syncvar hooks and other methods can check it
            InitialState = initialState;

            PooledNetworkWriter observerWriter = null;
            try
            {
                // deserialize all components that were received
                var components = NetworkNodeSyncVars;
                // check if we can read at least 1 byte
                while (reader.CanReadBytes(1))
                {
                    var startPosition = reader.BitPosition;

                    // read & check index [0..255]
                    var index = reader.ReadByte();
                    ThrowIfIndexOutOfRange(components, index);

                    // deserialize this component
                    var comp = components[index];
                    // a freed node can't read its data, and without it the rest of the message can't be found (there is
                    // no length prefix): apply what came before it and drop the rest
                    if (IsBehaviourFreed(comp))
                        break;
                    OnDeserialize(comp, reader, initialState);

                    // check if owner values should be forwarded to observer
                    CheckForwardToObservers(comp, reader, startPosition, ref observerWriter);
                }

                if (observerWriter != null)
                    ForwardToObservers(observerWriter);
            }
            finally
            {
                // make sure writer is released even if there is Exception
                // note: we dont send message here, we send inside try.
                //       we dont want to send a message if an exception was thrown while deserializing
                observerWriter?.Release();

                // reset flag at end,
                // just incase people are checking initial at wrong time, in that case we want it to be false
                InitialState = false;
            }
        }

        private void OnDeserialize(NetworkNodeSyncVars comp, NetworkReader reader, bool initialState)
        {
            // check we are allow to read for this comp
            ThrowIfInvalidSendToServer(comp);

            comp.OnDeserialize(reader, initialState);

            // check if Barrier is at end of Deserialize, if it is then the Deserialize was likely a success
            var barrierData = reader.ReadByte();
            ThrowIfBarrierByteIncorrect(comp, barrierData);

            // clear bits, local values would have been overwritten if previously changed
            // do this after Deserialize is successful, we dont want too clear bits if there was an exception
            comp.ClearDirtyBit(comp._deserializeMask);
        }

        private void ThrowIfIndexOutOfRange(NetworkNodeSyncVars[] components, byte index)
        {
            if (index >= components.Length)
            {
                throw new DeserializeFailedException($"Deserialization failure component index out of range on networked object '{Name}' (NetId {NetId})." +
                    $" Possible Reasons:\n" +
                    $"  * Component added at runtime causing behaviour array to be mismatched\n" +
                    $"  * out dated version of prefab on either server or client, Try rebuilding both.\n\n");
            }
        }
        private void ThrowIfInvalidSendToServer(NetworkNodeSyncVars comp)
        {
            // if we are server, but SyncSettings is not To.Server, then we should not be reading or appling any values
            // this is a problem we can't resolve (because we dont known length
            // so we have to throw
            var notToServer = (comp.SyncSettings.To & SyncTo.Server) == 0;
            if (notToServer && IsServer)
            {
                throw new DeserializeFailedException($"Invalid sync settings on '{comp.GetType()}' on networked object '{Name}' (NetId {NetId})." +
                   $" Possible Reason: SyncSettings was changed to SyncTo.Server at runtime, but not udpated on server.\n" +
                   $"Ensure SyncSettings is same on both Server and Client, this may rebuilding both.");
            }
        }
        private void ThrowIfBarrierByteIncorrect(NetworkNodeSyncVars comp, byte barrierData)
        {
            if (barrierData != BARRIER)
            {
                throw new DeserializeFailedException($"Deserialization failure for component '{comp.GetType()}' on networked object '{Name}' (NetId {NetId})." +
                    $" Possible Reasons:\n" +
                    $"  * Do {comp.GetType()}'s OnSerialize and OnDeserialize calls write the same amount of data?\n" +
                    $"  * Did something fail in {comp.GetType()}'s OnSerialize/OnDeserialize code?\n" +
                    $"  * Are the server and client instances built from the exact same project?\n" +
                    $"  * Maybe this OnDeserialize call was meant for another GameObject? The sceneIds can easily get out of sync if the Hierarchy was modified only on the client " +
                    $"OR the server. Try rebuilding both.\n\n");
            }
        }

        private unsafe void CheckForwardToObservers(NetworkNodeSyncVars comp, NetworkReader reader, int startPosition, ref PooledNetworkWriter writer)
        {
            // if we are not server, we can't forward to anywhere
            if (!IsServer)
                return;

            var toObserver = (comp.SyncSettings.To & SyncTo.ObserversOnly) != 0;
            if (!toObserver)
                return;

            // then copy reader data into writer that will be send at end of OnDeserializeAll
            // we need to copy into writer instead of all using ther whole segment because only some component might have To.Observer

            // if we dont have writer yet, get now
            if (writer == null)
                writer = NetworkWriterPool.GetWriter();

            // copy the data we just read for this component into writer
            var endPosition = reader.BitPosition;
            var length = endPosition - startPosition;
            writer.CopyFromPointer(reader.BufferPointer, startPosition, length);
        }

        private void ForwardToObservers(NetworkWriter writer)
        {
            var varsMessage = new UpdateVarsMessage
            {
                NetId = NetId,
                Payload = writer.ToArraySegment(),
            };

            this.SendToRemoteObservers(varsMessage, includeOwner: false);
        }

        internal void SetServerValues(NetworkServer networkServer, ServerObjectManager serverObjectManager)
        {
            PrepareBehavioursForSpawn();

            Server = networkServer;
            ServerObjectManager = serverObjectManager;
            World = networkServer.World;
            SyncVarSender = networkServer.SyncVarSender;
            Client = networkServer.LocalClient;

            foreach (var behaviour in NetworkNodeSyncVars)
                behaviour.InitializeSyncObjects();

            WatchRoot();
        }

        /// <summary>
        /// Sets the network state from a spawn message.
        /// <para>
        /// Name, transform, parent and active state are not applied here: ClientObjectManager applies them to a prefab
        /// instance before it enters the tree, and to a scene object when it is found. In host mode this runs on the
        /// server's own object, which must not be moved or renamed.
        /// </para>
        /// </summary>
        internal void SetClientValues(ClientObjectManager clientObjectManager, SpawnMessage msg)
        {
            // host: already prepared (and frozen) by SetServerValues
            PrepareBehavioursForSpawn();

            NetId = msg.NetId;
            HasAuthority = msg.IsOwner;
            ClientObjectManager = clientObjectManager;
            Client = ClientObjectManager.Client;

            if (!IsServer)
            {
                World = Client.World;
                SyncVarSender = Client.SyncVarSender;
            }

            foreach (var behaviour in NetworkNodeSyncVars)
                behaviour.InitializeSyncObjects();

            // the host's copy is the server's, which already watches Root
            if (!IsServer)
                WatchRoot();
        }

        /// <summary>
        /// Called when NetworkIdentity is destroyed
        /// </summary>
        internal void ClearObservers()
        {
            foreach (var player in observers)
            {
                player.RemoveFromVisList(this);
            }
            observers.Clear();
        }

        internal void AddObserver(NetworkPlayer player)
        {
            if (observers.Contains(player))
            {
                // if we try to add a connectionId that was already added, then
                // we may have generated one that was already in use.
                return;
            }

            if (logger.LogEnabled()) logger.Log($"Adding '{player.Connection.EndPoint}' as an observer for {Name}");
            observers.Add(player);
            player.AddToVisList(this);

            // spawn identity for this conn
            ServerObjectManager.ShowToPlayer(this, player);
        }

        /// <summary>
        /// Helper function to call OnRebuildObservers on <see cref="Visibility"/> using <see cref="NetworkServer.Players"/> 
        /// </summary>
        /// <param name="observersSet">set to clear and fill with new observers</param>
        /// <param name="initialize">If Object is being first spawned or refreshed later on</param>
        internal void GetNewObservers(HashSet<NetworkPlayer> observersSet, bool initialize)
        {
            observersSet.Clear();

            Visibility.OnRebuildObservers(observersSet, initialize);
        }

        private static readonly HashSet<NetworkPlayer> newObservers = new HashSet<NetworkPlayer>();

        /// <summary>
        /// This causes the set of players that can see this object to be rebuild.
        /// The OnRebuildObservers callback function will be invoked on each NetworkBehaviour.
        /// </summary>
        /// <param name="initialize">True if this is the first time.</param>
        public void RebuildObservers(bool initialize)
        {
            // call OnRebuildObservers function
            GetNewObservers(newObservers, initialize);

            // ensure player always sees objects they own
            if (OwnerPlayer != null && OwnerPlayer.SceneIsReady)
            {
                newObservers.Add(OwnerPlayer);
            }

            var added = AddNewObservers(initialize);
            var removed = RemoveOldObservers();
            var changed = added || removed;

            if (changed)
            {
                observers.Clear();
                foreach (var player in newObservers)
                {
                    if (player != null && player.SceneIsReady)
                        observers.Add(player);
                }
            }
        }

        // remove all old .observers that aren't in newObservers anymore
        private bool RemoveOldObservers()
        {
            var changed = false;
            foreach (var player in observers)
            {
                if (!newObservers.Contains(player))
                {
                    // removed observer
                    player.RemoveFromVisList(this);
                    ServerObjectManager.HideToPlayer(this, player);

                    if (logger.LogEnabled()) logger.Log($"Removed observer '{player}' for {Name}");
                    changed = true;
                }
            }

            return changed;
        }

        // add all newObservers that aren't in .observers yet
        private bool AddNewObservers(bool initialize)
        {
            var changed = false;
            foreach (var player in newObservers)
            {
                // only add ready connections.
                // otherwise the player might not be in the world yet or anymore
                if (player != null && player.SceneIsReady && (initialize || !observers.Contains(player)))
                {
                    // new observer
                    player.AddToVisList(this);
                    // spawn identity for this conn
                    ServerObjectManager.ShowToPlayer(this, player);
                    if (logger.LogEnabled()) logger.Log($"Added new observer '{player}' for {Name}");
                    changed = true;
                }
            }

            return changed;
        }

        /// <summary>
        /// Assign control of an object to a client via the client's <see cref="NetworkPlayer">NetworkConnection.</see>
        /// <para>This causes hasAuthority to be set on the client that owns the object, and NetworkBehaviour.OnStartAuthority will be called on that client. This object then will be
        /// in the NetworkConnection.clientOwnedObjects list for the connection.</para>
        /// <para>Authority can be removed with RemoveClientAuthority. Only one client can own an object at any time. This does not need to be called for player objects, as their
        /// authority is setup automatically.</para>
        /// </summary>
        /// <param name="player">	The connection of the client to assign authority to.</param>
        public void AssignClientAuthority(NetworkPlayer player)
        {
            if (!IsServer)
            {
                // You can't do that, you're not a server.
                throw new InvalidOperationException("Only the server can call AssignClientAuthority on spawned objects.");
            }

            if (player == null)
            {
                // The player is null. How'd that happen? Are we trying to deassign the owner? (If so, tell them to use RemoveClientAuthority instead).
                throw new ArgumentNullException($"Cannot assign a null owner to '{Name}'. Please use RemoveClientAuthority() instead.");
            }

            if (OwnerPlayer != null && player != OwnerPlayer)
            {
                // Trying to assign another owner to an already owned object.
                throw new InvalidOperationException($"Cannot assign a new owner to '{Name}' as it already has an owner. Please call RemoveClientAuthority() first.");
            }

            SetOwner(player);

            // The client will match to the existing object
            // update all variables and assign authority
            ServerObjectManager.SendSpawnMessage(this, player);
        }

        /// <summary>
        /// Removes ownership for an object.
        /// <para>This applies to objects that had authority set by AssignClientAuthority, or <see cref="ServerObjectManager.Spawn">ServerObjectManager.Spawn</see> with a NetworkConnection
        /// parameter included.</para>
        /// <para>Authority cannot be removed for player objects.</para>
        /// </summary>
        public void RemoveClientAuthority()
        {
            if (!IsServer)
            {
                // You can't do that, you're not a server.
                throw new InvalidOperationException("Only the server can call RemoveClientAuthority on spawned objects.");
            }

            if (OwnerPlayer?.Identity == this)
            {
                // You can't remove your own authority.
                throw new InvalidOperationException($"RemoveClientAuthority cannot remove authority from the player's character '{Name}'.");
            }

            if (OwnerPlayer != null)
            {
                var previousOwner = OwnerPlayer;

                SetOwner(null);

                // we DONT need to resynchronize the entire object
                // so only send a message telling client that it no longer has authority
                ServerObjectManager.SendRemoveAuthorityMessage(this, previousOwner);
            }
        }


        /// <summary>
        /// Returns the identity to its unspawned state, so the same node can be spawned again (pooling, scene objects).
        /// <para>
        /// Keeps what describes the object rather than one spawn of it: <see cref="PrefabHash"/>, <see cref="SceneId"/>
        /// (scene objects are found again by it on the next spawn), <see cref="SpawnSettings"/>, the Root override and
        /// event listeners. Everything else is cleared, including every cache derived from the network node list.
        /// </para>
        /// </summary>
        internal void NetworkReset()
        {
            // Node-level cleanup first, each step on its own: these touch every network node and run user code
            // (SyncObject.Reset), and one that fails must not leave the identity half reset. The identity's own spawn
            // state is cleared last, whatever happened here.
            ResetSyncObjects();
            // the network node list, the SyncVar wrappers (and their SyncObject subscriptions), the RPC collection,
            // the visibility lookup, and the identity and index pushed into each node
            RunResetStep(ReleaseBehaviourCaches);
            RunResetStep(ClearObservers);
            RunResetStep(ResetEvents);
            RunResetStep(ReleaseRootWatcher);

            // an unspawned object has nothing to send (a SyncVar change in the same frame as the unspawn left it in the
            // dirty set, with World cleared below)
            SyncVarSender?.RemoveDirtyObject(this);

            _clientStarted = false;
            _localPlayerStarted = false;
            _hadAuthority = false;
            HasAuthority = false;
            InitialState = false;
            NetId = 0;
            Server = null;
            Client = null;
            ServerObjectManager = null;
            ClientObjectManager = null;
            World = null;
            SyncVarSender = null;
            _owner = null;
        }

        private static void RunResetStep(Action step)
        {
            try
            {
                step();
            }
            catch (Exception e)
            {
                logger.LogException(e);
            }
        }

        private void ResetEvents()
        {
            // resets stored args and invoked flag
            _onStartServer.Reset();
            _onStartClient.Reset();
            _onStartLocalPlayer.Reset();
            _onAuthorityChanged.Reset();
            _onOwnerChanged.Reset();
            _onStopClient.Reset();
            _onStopServer.Reset();
        }

        /// <summary>
        /// Clears dirty bits and sets the next sync time on each Component 
        /// </summary>
        internal void ClearShouldSync()
        {
            // store time as variable so we dont have to call property for each component
            var now = World.Time.LocalFrameTime;

            foreach (var comp in NetworkNodeSyncVars)
            {
                comp.ClearShouldSync(now);
            }
        }

        /// <summary>
        /// Clear dirty bits of Component only if it is after syncInterval
        /// <para>
        /// Note: generally this is called after syncing to clear dirty bits of components we just synced
        /// </para>
        /// </summary>
        internal void ClearShouldSyncDirtyOnly()
        {
            // store time as variable so we dont have to call property for each component
            var now = World.Time.LocalFrameTime;

            foreach (var comp in NetworkNodeSyncVars)
            {
                // todo this seems weird, should we be clearing this somewhere else?
                if (comp.TimeToSync(now))
                {
                    comp.ClearShouldSync(now);
                }
            }
        }

        private void ResetSyncObjects()
        {
            // the wrappers that exist (every spawned object has them): building them here would walk a tree that may be
            // partly freed already
            if (_networkBehavioursWithSyncVarCache == null)
                return;

            foreach (var comp in _networkBehavioursWithSyncVarCache)
            {
                try
                {
                    comp.ResetSyncObjects();
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
        }

        public override string ToString()
        {
            // used in log messages about freed objects too: Name is a native call, which throws once the node is freed
            return $"Identity[{NetId}, {(IsInstanceValid(this) ? Name : "<freed>")}]";
        }


        // todo update comment
        /// <summary>
        /// Collection that holds information about all RPC in this networkbehaviour (including derived classes)
        /// <para>Can be used to get RPC name from its index</para>
        /// <para>NOTE: Weaver uses this collection to add rpcs, If adding your own rpc do at your own risk</para>
        /// </summary>
        [NonSerialized]
        private RemoteCallCollection _remoteCallCollection;
        internal RemoteCallCollection RemoteCallCollection
        {
            get
            {
                if (_remoteCallCollection == null)
                {
                    // we should be save to lazy init
                    // we only need to register RPCs when we receive them
                    // when sending the index is baked in by weaver
                    _remoteCallCollection = new RemoteCallCollection();
                    _remoteCallCollection.RegisterAll(NetworkBehaviours);
                }
                return _remoteCallCollection;
            }
        }
    }
}
