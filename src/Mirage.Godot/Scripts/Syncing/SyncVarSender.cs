using System;
using System.Collections.Generic;
using Mirage.Logging;
using Mirage.Messages;
using Mirage.Serialization;

namespace Mirage
{
    /// <summary>
    /// Class that Syncs syncvar and other <see cref="NetworkIdentity"/> State
    /// </summary>
    public class SyncVarSender
    {
        private static readonly ILogger logger = LogFactory.GetLogger<SyncVarSender>();

        private readonly HashSet<NetworkIdentity> _dirtyObjects = new HashSet<NetworkIdentity>();
        private readonly List<NetworkIdentity> _dirtyObjectsTmp = new List<NetworkIdentity>();

        public void AddDirtyObject(NetworkIdentity dirty)
        {
            var added = _dirtyObjects.Add(dirty);
            if (added && logger.LogEnabled())
                logger.Log($"New Dirty Object [netId={dirty.NetId} name={dirty.Name}]");
        }

        /// <summary>
        /// Forgets <paramref name="identity"/>'s pending changes. Called when it unspawns: an unspawned object has nothing
        /// to send, and its World and owner are about to be cleared.
        /// </summary>
        internal void RemoveDirtyObject(NetworkIdentity identity)
        {
            _dirtyObjects.Remove(identity);
        }

        internal void Update()
        {
            if (_dirtyObjects.Count == 0)
                return;

            if (logger.LogEnabled())
                logger.Log($"SyncVar Sender Update, {_dirtyObjects.Count} dirty objects");

            _dirtyObjectsTmp.Clear();

            try
            {
                foreach (var identity in _dirtyObjects)
                {
                    // Unspawned (NetworkReset) or freed since it became dirty, eg a SyncVar change and a destroy in the same
                    // frame: nothing to send, and World may already be cleared. Dropped. IsInstanceValid only reads the
                    // managed side, so it is safe on a freed object.
                    if (identity is null || !Godot.GodotObject.IsInstanceValid(identity) || !identity.IsSpawned)
                        continue;

                    // One object must not stop the others, or the peer's flush that runs after this every frame
                    // (NetworkServer.UpdateSent). An object that fails is dropped, so it is reported once, not every frame.
                    try
                    {
                        if (UpdateIdentity(identity))
                            _dirtyObjectsTmp.Add(identity);
                    }
                    catch (Exception e)
                    {
                        logger.LogException(e);
                    }
                }
            }
            finally
            {
                _dirtyObjects.Clear();

                foreach (var obj in _dirtyObjectsTmp)
                    _dirtyObjects.Add(obj);
            }
        }

        /// <returns>True if the object is still dirty (some changes wait for their sync interval).</returns>
        private static bool UpdateIdentity(NetworkIdentity identity)
        {
            // on client
            // - if the object is dirty, then it must have atleast one owner->server change,
            //   so we check HasAuthority to make sure it should still sync (otherwise, clear dirty)

            if (identity.observers.Count > 0 || identity.HasAuthority)
            {
                if (logger.LogEnabled()) logger.Log($"Sending syncvars to {identity.observers.Count} observers [netId={identity.NetId} name={identity.Name}]");

                SendUpdateVarsMessage(identity);

                // todo, why didn't it sync? is it from interval? can we return still dirty from SendUpdateVarsMessage, instead of having to recheck everything?
                return identity.StillDirty();
            }

            if (logger.LogEnabled()) logger.Log($"No observers, Clearing dirty bits [netId={identity.NetId} name={identity.Name}]");

            // Clear every node's dirty bits: a new observer gets the whole state in its spawn message anyway. The next sync
            // time stays as it is, since nothing was sent. Moving it here as if the node had synced pushed a Fixed node's
            // next sync time one interval further on every tick it changed, a minute ahead after 10 s unobserved.
            foreach (var node in identity.NetworkBehaviours)
                node.NetworkState?.SyncVars?.ClearDirtyBits();
            return false;
        }

        internal static void SendUpdateVarsMessage(NetworkIdentity identity)
        {
            // one writer for owner, one for observers
            using (PooledNetworkWriter ownerWriter = NetworkWriterPool.GetWriter(), observersWriter = NetworkWriterPool.GetWriter())
            {
                // serialize all the dirty components and send
                (var ownerWritten, var observersWritten) = identity.OnSerializeAll(false, ownerWriter, observersWriter);
                if (ownerWritten || observersWritten)
                {
                    var varsMessage = new UpdateVarsMessage
                    {
                        NetId = identity.NetId
                    };

                    // send ownerWriter to owner
                    // (only if we serialized anything for owner)
                    // (only if there is a connection (e.g. if not a monster),
                    //  and if connection is ready because we use SendToReady
                    //  below too)
                    if (ownerWritten)
                    {
                        SendToRemoteOwner(identity, ownerWriter, varsMessage);
                    }

                    // send observersWriter to everyone but owner
                    // (only if we serialized anything for observers)
                    if (observersWritten)
                    {
                        varsMessage.Payload = observersWriter.ToArraySegment();
                        identity.Server.SendToObservers(identity, varsMessage, excludeLocalPlayer: true, excludeOwner: true);
                    }

                    // clear dirty bits only for the components that we serialized
                    // DO NOT clean ALL component's dirty bits, because
                    // components can have different syncIntervals and we don't
                    // want to reset dirty bits for the ones that were not
                    // synced yet.
                    // (we serialized only the IsDirty() components, or all of
                    //  them if initialState. clearing the dirty ones is enough.)
                    // TODO move this inside OnSerializeAll
                    identity.ClearShouldSyncDirtyOnly();
                }
            }
        }

        private static void SendToRemoteOwner(NetworkIdentity identity, PooledNetworkWriter ownerWriter, UpdateVarsMessage varsMessage)
        {
            NetworkPlayer player;

            if (identity.IsServer)
            {
                player = identity.OwnerPlayer;

                // if target player is host, dont send
                if (player == identity.Server.LocalPlayer)
                    return;
            }
            else if (identity.HasAuthority) // client only and auth
                player = identity.Client.Player;
            else
                throw new InvalidOperationException("Should be server or have auth if sending to OwnerWriter");

            // check player is ready
            if (player != null)
            {
                varsMessage.Payload = ownerWriter.ToArraySegment();
                player.Send(varsMessage);
            }
        }
    }
}
