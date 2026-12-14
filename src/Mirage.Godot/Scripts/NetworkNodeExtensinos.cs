using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;
using Mirage.Collections;
using Mirage.Logging;

namespace Mirage
{
    /// <summary>
    /// Extension and static methods, mostly used by weaver
    /// </summary>
    public static class NetworkNodeExtensions
    {
        private static readonly ILogger logger = LogFactory.GetLogger(typeof(NetworkNodeExtensions));
        private static readonly ConditionalWeakTable<Node, object> _reportedUnregistered = new ConditionalWeakTable<Node, object>();
        private static readonly object _reported = new object();

        // todo decide which of these should be extension methods vs static only
        public static bool IsServer(this INetworkNode node) => node.Identity.IsServer;
        public static bool IsClient(this INetworkNode node) => node.Identity.IsClient;
        public static bool IsHost(this INetworkNode node) => node.Identity.IsHost;
        public static bool HasAuthority(this INetworkNode node) => node.Identity.HasAuthority;
        public static bool IsMainCharacter(this INetworkNode node) => node.Identity.IsMainCharacter;

        public static NetworkServer ServerMethod(this INetworkNode node) => node.Identity.Server;
        public static NetworkClient ClientMethod(this INetworkNode node) => node.Identity.Client;

        public static NetworkPlayer GetClientPlayer(INetworkNode node) => node.Identity.Client.Player;
        public static NetworkPlayer GetServerLocalPlayer(INetworkNode node) => node.Identity.Server.LocalPlayer;

        // The weaver-called helpers take INetworkNode, so they work for NetworkBehaviour and for any other node class that
        // implements INetworkNode (eg a RigidBody2D script). They reach the per-node state through INetworkNode.NetworkState.
        // No overloads: the weaver imports these by name and checks the signature.
        public static void InitSyncObject(INetworkNode node, ISyncObject syncObject) => node.NetworkState.SyncObjects.Add(syncObject);
        public static void SetDeserializeMask(INetworkNode node, ulong dirtyBit, int offset) => node.NetworkState.SyncVars.SetDeserializeMask(dirtyBit, offset);
        public static ulong SyncVarDirtyBits(INetworkNode node) => node.NetworkState.SyncVars._syncVarDirtyBits;
        public static void SetDirtyBit(INetworkNode node, ulong bitMask)
        {
            var syncVars = node.NetworkState.SyncVars;
            if (syncVars == null)
            {
                ReportIfUnregisteredAfterSpawn(node);
                return;
            }

            syncVars.SetDirtyBit(bitMask);
        }

        // note: hook guard will return true before setup,
        //       this means that syncvar hooks will never be invoked before setup
        //       this should be fine because before setup should only be the constructor most of the time
        public static bool GetSyncVarHookGuard(INetworkNode node, ulong bitMask)
        {
            var syncVars = node.NetworkState.SyncVars;
            if (syncVars == null)
            {
                ReportIfUnregisteredAfterSpawn(node);
                return true;
            }

            return syncVars.GetSyncVarHookGuard(bitMask);
        }

        public static void SetSyncVarHookGuard(INetworkNode node, ulong bitMask, bool value) => node.NetworkState.SyncVars?.SetSyncVarHookGuard(bitMask, value);
        public static bool SyncVarEqual<T>(T value, T fieldValue) => EqualityComparer<T>.Default.Equals(value, fieldValue);

        /// <summary>
        /// A null <see cref="NetworkNodeState.SyncVars"/> is expected before the object is spawned
        /// (for example a SyncVar set in a constructor or _Ready). After spawn it means the NetworkIdentity never
        /// registered this node, so its SyncVars won't sync and its hooks won't run. Log that once per
        /// node instead of failing silently.
        /// </summary>
        private static void ReportIfUnregisteredAfterSpawn(INetworkNode node)
        {
            // a freed node, or an object without a native Godot instance (eg in engine-less tests), can't be checked:
            // the tree walk would throw or crash. IsInstanceValid only looks at the managed side.
            if (node is not Node godotNode || !GodotObject.IsInstanceValid(godotNode))
                return;

            // the same rule as every other lookup: the nearest identity whose Root is this node or an ancestor.
            // TryGetIdentity, not Identity: a setter on an orphan node must not throw here.
            if (!NetworkNodeState.TryGetIdentity(node, out var identity) || !identity.IsSpawned)
                return;

            if (_reportedUnregistered.TryGetValue(godotNode, out _))
                return;
            _reportedUnregistered.Add(godotNode, _reported);

            var path = NetworkIdentity.DescribeNode(godotNode);
            logger.LogError($"A SyncVar changed on '{path}' after {identity} was spawned, but this node is not in that identity's network node list. " +
                "The change will not be synced and SyncVar hooks will not run. The list is fixed at spawn: was this node added (or moved here) after the object spawned?");
        }
    }
}
