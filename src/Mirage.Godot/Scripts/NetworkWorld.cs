using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Mirage.Logging;

namespace Mirage
{
    /// <summary>
    /// Event that can be used to check authority
    /// </summary>
    /// <param name="hasAuthority">if the owner now has authority or if it was removed</param>
    /// <param name="owner">the new or old owner. Owner value might be null on client side. But will be set on server</param>
    public delegate void AuthorityChanged(NetworkIdentity identity, bool hasAuthority, NetworkPlayer owner);

    /// <summary>
    /// Holds collection of spawned network objects
    /// <para>This class works on both server and client</para>
    /// </summary>
    public class NetworkWorld : IObjectLocator
    {
        private static readonly ILogger logger = LogFactory.GetLogger<NetworkWorld>();

        /// <summary>
        /// Raised when object is spawned
        /// <para>
        /// Each handler runs on its own: one that throws is logged, and the other handlers and the spawn still run. A
        /// handler that outlives its object (a freed node still subscribed) must not stop every later spawn.
        /// </para>
        /// </summary>
        public event Action<NetworkIdentity> onSpawn;

        /// <summary>
        /// Raised when object is unspawned or destroyed
        /// <para>Each handler runs on its own, as for <see cref="onSpawn"/>.</para>
        /// </summary>
        public event Action<NetworkIdentity> onUnspawn;

        /// <summary>
        /// Raised when authority is given or removed from an identity. It is invoked on both server and client
        /// <para>
        /// Can be used when you need to check for authority on all objects, rather than adding an event to each object.
        /// </para>
        /// <para>Each handler runs on its own, as for <see cref="onSpawn"/>.</para>
        /// </summary>
        public event AuthorityChanged OnAuthorityChanged;

        /// <summary>
        /// Time kept in this world
        /// </summary>
        public NetworkTime Time { get; } = new NetworkTime();

        private readonly Dictionary<uint, NetworkIdentity> _spawnedObjects = new Dictionary<uint, NetworkIdentity>();
        public IReadOnlyCollection<NetworkIdentity> SpawnedIdentities => _spawnedObjects.Values;

        bool IObjectLocator.TryGetIdentity(uint netId, out NetworkIdentity identity)
        {
            if (TryGetIdentity(netId, out var networkNode))
            {
                identity = networkNode;
                return true;
            }
            else
            {
                identity = null;
                return false;
            }
        }
        public bool TryGetIdentity(uint netId, out NetworkIdentity identity)
        {
            return _spawnedObjects.TryGetValue(netId, out identity) && identity != null;
        }

        /// <summary>
        /// Adds Identity to world and invokes spawned event
        /// </summary>
        /// <param name="netId"></param>
        /// <param name="identity"></param>
        internal void AddIdentity(uint netId, NetworkIdentity identity)
        {
            if (netId == 0) throw new ArgumentException("id can not be zero", nameof(netId));
            if (identity == null) throw new ArgumentNullException(nameof(identity));
            if (netId != identity.NetId) throw new ArgumentException("NetworkNode did not have matching netId", nameof(identity));
            if (_spawnedObjects.TryGetValue(netId, out var existing) && existing != null) throw new ArgumentException("An Identity with same id already exists in network world", nameof(netId));

            if (logger.LogEnabled()) logger.Log($"Adding [netId={netId}, name={identity.Name}] to World");

            // dont use add, netId might already exist but have been destroyed
            // this can happen client side. we check for this case in TryGetValue above
            _spawnedObjects[netId] = identity;
            InvokeEach(onSpawn, identity, nameof(onSpawn));

            // owner might be set before World is
            // so we need to invoke authChange now if the object has an owner
            if (identity.OwnerPlayer != null)
                InvokeOnAuthorityChanged(identity, true, identity.OwnerPlayer);
        }

        internal void RemoveIdentity(NetworkIdentity identity)
        {
            var netId = identity.NetId;
            RemoveInternal(netId, identity);
        }

        internal void RemoveIdentity(uint netId)
        {
            if (netId == 0) throw new ArgumentException("id can not be zero", nameof(netId));

            _spawnedObjects.TryGetValue(netId, out var identity);
            RemoveInternal(netId, identity);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemoveInternal(uint netId, NetworkIdentity identity)
        {
            var removed = _spawnedObjects.Remove(netId);
            // only invoke event if values was successfully removed
            if (removed)
            {
                // ToString, not Name: the identity may be freed already
                if (logger.LogEnabled()) logger.Log($"Removing [netId={netId}, {identity}] from World");
                InvokeEach(onUnspawn, identity, nameof(onUnspawn));
            }
            else
            {
                if (logger.LogEnabled()) logger.Log($"Did not remove [netId={netId}, {identity}] from World. Maybe it was previously removed?");
            }
        }

        internal void RemoveDestroyedObjects()
        {
            if (logger.LogEnabled()) logger.Log($"Removing destroyed objects");
            var removalCollection = new List<NetworkIdentity>(SpawnedIdentities);

            foreach (var identity in removalCollection)
            {
                if (identity == null)
                {
                    if (logger.LogEnabled()) logger.Log($"Removing destroyed object:[netId={identity.NetId}]");
                    _spawnedObjects.Remove(identity.NetId);
                }
            }
        }

        internal void ClearSpawnedObjects()
        {
            _spawnedObjects.Clear();
        }

        internal void InvokeOnAuthorityChanged(NetworkIdentity identity, bool hasAuthority, NetworkPlayer owner)
        {
            var handlers = OnAuthorityChanged;
            if (handlers == null)
                return;

            foreach (AuthorityChanged handler in handlers.GetInvocationList())
            {
                try
                {
                    handler.Invoke(identity, hasAuthority, owner);
                }
                catch (Exception e)
                {
                    LogHandlerException(logger, nameof(OnAuthorityChanged), identity, e);
                }
            }
        }

        /// <summary>
        /// Invokes each handler of <paramref name="handlers"/> on its own. These events are raised in the middle of
        /// spawning and unspawning (before the spawn message is sent, inside a client's message handler): a handler that
        /// throws must not skip the others or abort that.
        /// </summary>
        internal static void InvokeEach(Action<NetworkIdentity> handlers, NetworkIdentity identity, string eventName, ILogger log = null)
        {
            if (handlers == null)
                return;

            foreach (Action<NetworkIdentity> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler.Invoke(identity);
                }
                catch (Exception e)
                {
                    LogHandlerException(log ?? logger, eventName, identity, e);
                }
            }
        }

        internal static void LogHandlerException(ILogger log, string eventName, NetworkIdentity identity, Exception e)
        {
            // ToString, not Name: the identity may be freed already
            log.LogError($"{e.GetType()} in an {eventName} handler for {identity} (see stack below). The other handlers still run.\n{e}");
        }

        public NetworkWorld()
        {

        }
    }
}
