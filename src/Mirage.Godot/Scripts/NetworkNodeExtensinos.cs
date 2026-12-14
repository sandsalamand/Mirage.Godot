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
            // GetParent would throw or crash. IsInstanceValid only looks at the managed side.
            if (!GodotObject.IsInstanceValid(behaviour))
                return;

            var spawnedIdentity = FindSpawnedAncestorIdentity(behaviour);
            if (spawnedIdentity == null)
                return;

            if (_reportedUnregistered.TryGetValue(behaviour, out _))
                return;
            _reportedUnregistered.Add(behaviour, _reported);

            var path = behaviour.IsInsideTree() ? behaviour.GetPath().ToString() : behaviour.Name.ToString();
            logger.LogError($"A SyncVar changed on '{path}' after {spawnedIdentity} was spawned, but this NetworkBehaviour is not registered with a NetworkIdentity. " +
                "The change will not be synced and SyncVar hooks will not run. Check that the behaviour's parent is the NetworkIdentity it belongs to.");
        }

        private static NetworkIdentity FindSpawnedAncestorIdentity(Node node)
        {
            for (var parent = node.GetParent(); parent != null; parent = parent.GetParent())
            {
                if (parent is NetworkIdentity identity && identity.IsSpawned)
                    return identity;
            }
            return null;
        }
    }
}
