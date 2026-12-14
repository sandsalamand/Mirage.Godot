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
        private static readonly ConditionalWeakTable<NetworkBehaviour, object> _reportedUnregistered = new ConditionalWeakTable<NetworkBehaviour, object>();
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

        public static void InitSyncObject(NetworkBehaviour behaviour, ISyncObject syncObject) => behaviour.InitSyncObject(syncObject);
        public static void SetDeserializeMask(NetworkBehaviour behaviour, ulong dirtyBit, int offset) => behaviour.NetworkNodeSyncVars.SetDeserializeMask(dirtyBit, offset);
        public static ulong SyncVarDirtyBits(NetworkBehaviour behaviour) => behaviour.NetworkNodeSyncVars._syncVarDirtyBits;
        public static void SetDirtyBit(NetworkBehaviour behaviour, ulong bitMask)
        {
            var syncVars = behaviour.NetworkNodeSyncVars;
            if (syncVars == null)
            {
                ReportIfUnregisteredAfterSpawn(behaviour);
                return;
            }

            syncVars.SetDirtyBit(bitMask);
        }

        // note: hook guard will return true before setup,
        //       this means that syncvar hooks will never be invoked before setup
        //       this should be fine because before setup should only be the constructor most of the time
        public static bool GetSyncVarHookGuard(NetworkBehaviour behaviour, ulong bitMask)
        {
            var syncVars = behaviour.NetworkNodeSyncVars;
            if (syncVars == null)
            {
                ReportIfUnregisteredAfterSpawn(behaviour);
                return true;
            }

            return syncVars.GetSyncVarHookGuard(bitMask);
        }

        public static void SetSyncVarHookGuard(NetworkBehaviour behaviour, ulong bitMask, bool value) => behaviour.NetworkNodeSyncVars?.SetSyncVarHookGuard(bitMask, value);
        public static bool SyncVarEqual<T>(T value, T fieldValue) => EqualityComparer<T>.Default.Equals(value, fieldValue);

        /// <summary>
        /// A null <see cref="NetworkBehaviour.NetworkNodeSyncVars"/> is expected before the object is spawned
        /// (for example a SyncVar set in a constructor or _Ready). After spawn it means the NetworkIdentity never
        /// registered this behaviour, so its SyncVars won't sync and its hooks won't run. Log that once per
        /// behaviour instead of failing silently.
        /// </summary>
        private static void ReportIfUnregisteredAfterSpawn(NetworkBehaviour behaviour)
        {
            // a freed node, or an object without a native Godot instance (eg in engine-less tests), can't be checked:
            // the tree walk would throw or crash. IsInstanceValid only looks at the managed side.
            if (!GodotObject.IsInstanceValid(behaviour))
                return;

            // the same rule as every other lookup: the nearest identity whose Root is this node or an ancestor.
            // TryGetIdentity, not Identity: a setter on an orphan node must not throw here.
            if (!behaviour.TryGetIdentity(out var identity) || !identity.IsSpawned)
                return;

            if (_reportedUnregistered.TryGetValue(behaviour, out _))
                return;
            _reportedUnregistered.Add(behaviour, _reported);

            var path = NetworkIdentity.DescribeNode(behaviour);
            logger.LogError($"A SyncVar changed on '{path}' after {identity} was spawned, but this NetworkBehaviour is not in that identity's network node list. " +
                "The change will not be synced and SyncVar hooks will not run. The list is fixed at spawn: was this node added (or moved here) after the object spawned?");
        }
    }
}
