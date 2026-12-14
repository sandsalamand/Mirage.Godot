using System;
using System.Collections.Generic;
using Godot;
using Mirage.Collections;
using Mirage.Logging;
using Mirage.RemoteCalls;
using Mirage.Serialization;

namespace Mirage
{
    /// <summary>
    /// Default NetworkBehaviour that can be used to quickly add RPC and Sync var to nodes
    /// <para>
    /// If you dont need RPC or SyncVar use <see cref="INetworkNode"/> instead
    /// </para>
    /// </summary>
    public abstract partial class NetworkBehaviour : Node, INetworkNode, INetworkNodeWithRpc, INetworkNodeWithSettings, INetworkNodeWithSyncVar
    {
        private static readonly ILogger logger = LogFactory.GetLogger(typeof(NetworkBehaviour));

        public const int COMPONENT_INDEX_NOT_FOUND = -1;

        [ExportGroup("Sync Settings")]
        [Export(PropertyHint.Flags)] public SyncFrom From = SyncSettings.Default.From;
        [Export(PropertyHint.Flags)] public SyncTo To = SyncSettings.Default.To;
        [Export(PropertyHint.Flags)] public SyncTiming Timing = SyncSettings.Default.Timing;
        [Export] public float Interval = SyncSettings.Default.Interval;

        private NetworkNodeState _networkState;
        private bool _watchingTree;

        /// <summary>
        /// Per-node state: the identity and index pushed by the identity at spawn, the sync state and the SyncObjects.
        /// <para>Created on first use, so it also works from field initializers and in objects made without a constructor.</para>
        /// </summary>
        public NetworkNodeState NetworkState => _networkState ??= new NetworkNodeState();

        public NetworkNodeSyncVars NetworkNodeSyncVars => NetworkState.SyncVars;

        List<ISyncObject> INetworkNodeWithSyncVar.SyncObjects => NetworkState.SyncObjects;

        /// <summary>
        /// The network object this behaviour is part of: the nearest identity whose Root is this node or one of its ancestors.
        /// The behaviour can sit anywhere under Root, at any depth.
        /// <para>
        /// While the object is spawned this is the identity that spawned it (pushed at spawn). Before spawn it is looked
        /// up from the tree each time.
        /// </para>
        /// </summary>
        /// <exception cref="InvalidOperationException">No NetworkIdentity owns this node.</exception>
        public NetworkIdentity Identity
        {
            get
            {
                if (TryGetIdentity(out var identity))
                    return identity;

                throw new InvalidOperationException($"NetworkBehaviour '{NetworkIdentity.DescribeNode(this)}' is not part of a network object: " +
                    "neither it nor any of its ancestors is the Root of a NetworkIdentity. " +
                    "Add a NetworkIdentity as a direct child of the object's top node (Root unset), or set the identity's Root.");
            }
        }

        /// <summary>Like <see cref="Identity"/>, but returns false instead of throwing.</summary>
        public bool TryGetIdentity(out NetworkIdentity identity)
        {
            // push: assigned by the identity while spawned
            identity = NetworkState.Identity;
            if (identity != null)
                return true;

            // pull: before spawn, look it up from the tree
            if (logger.LogEnabled()) logger.Log($"Finding NetworkIdentity for {Name}");
            return NetworkIdentity.TryFindFor(this, out identity);
        }

        /// <summary>
        /// Returns the index of the component on this object
        /// </summary>
        public int ComponentIndex
        {
            get
            {
                var pushed = NetworkState.ComponentIndex;
                if (pushed != COMPONENT_INDEX_NOT_FOUND)
                    return pushed;

                var identity = Identity;
                var index = identity.IndexOf(this);
                if (index == COMPONENT_INDEX_NOT_FOUND)
                {
                    logger.LogError($"'{NetworkIdentity.DescribeNode(this)}' resolves to {identity}, but it is not in that identity's network node list. " +
                        (identity.IsSpawned
                            ? "The list is fixed when the object spawns; network nodes added after that are not networked. Give the added part its own NetworkIdentity."
                            : "This should not happen; please report it."));
                }

                // not cached: before spawn the tree may still change, and at spawn the identity pushes the index
                return index;
            }
        }

        /// <summary>Called by the identity after it pushed this node's state at spawn.</summary>
        internal void OnSpawnStateAssigned()
        {
            if (_watchingTree)
                return;
            _watchingTree = true;
            // A signal, not _EnterTree or _Notification: C# overrides of those don't call the base class automatically,
            // so a subclass that overrides them would silently switch this off.
            TreeEntered += OnTreeEnteredWhileWatching;
        }

        private void OnTreeEnteredWhileWatching()
        {
            var spawned = NetworkState.Identity;
            if (spawned == null || !IsInstanceValid(spawned) || !spawned.IsSpawned)
                return;

            // Spawned: the index layout is fixed, so the behaviour must stay with its identity.
            // Check after the whole subtree has entered, when every identity in it has registered again.
            Callable.From(CheckStillOwnedBySpawnedIdentity).CallDeferred();
        }

        private void CheckStillOwnedBySpawnedIdentity()
        {
            var spawned = NetworkState.Identity;
            if (!IsInstanceValid(this) || spawned == null || !IsInstanceValid(spawned) || !spawned.IsSpawned || !IsInsideTree())
                return;

            var now = NetworkIdentity.FindFor(this);
            if (now != spawned)
            {
                logger.LogError($"NetworkBehaviour '{NetworkIdentity.DescribeNode(this)}' moved from {spawned} to {(now?.ToString() ?? "no identity")} while spawned. " +
                    "It stays registered with the old identity (component indexes are fixed while spawned), so its RPCs and SyncVars still go through the old object. " +
                    "Move whole network objects (their root) instead, or unspawn before moving behaviours between objects.");
            }
        }

        public SyncSettings SyncSettings => new SyncSettings(From, To, Timing, Interval);

        public virtual int GetRpcCount()
        {
            // generated by weaver
            return 0;
        }

        public virtual void RegisterRpc(RemoteCallCollection remoteCallCollection)
        {
            // generated by weaver
        }

        public virtual bool SerializeSyncVars(NetworkWriter writer, bool initial)
        {
            // generated by weaver
            return false;
        }

        public virtual void DeserializeSyncVars(NetworkReader reader, bool initial)
        {
            // generated by weaver
        }

        /// <summary>
        /// this gets called in the constructor by the weaver
        /// for every SyncObject in the component (e.g. SyncLists).
        /// We collect all of them and we synchronize them with OnSerialize/OnDeserialize 
        /// </summary>
        /// <param name="syncObject"></param>
        protected internal void InitSyncObject(ISyncObject syncObject)
        {
            NetworkState.SyncObjects.Add(syncObject);
        }

        public struct Id : IEquatable<Id>
        {
            public readonly uint NetId;
            public readonly int ComponentIndex;

            public Id(uint netId, int componentIndex)
            {
                NetId = netId;
                ComponentIndex = componentIndex;
            }

            public Id(NetworkBehaviour behaviour)
            {
                NetId = behaviour.Identity.NetId;
                ComponentIndex = behaviour.ComponentIndex;
            }

            public override int GetHashCode()
            {
                return ((int)NetId * 256) + ComponentIndex;
            }

            public bool Equals(Id other)
            {
                return (NetId == other.NetId) && (ComponentIndex == other.ComponentIndex);
            }

            public override bool Equals(object obj)
            {
                if (obj is Id id)
                    return Equals(id);
                else
                    return false;
            }
        }
    }
}
