using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Godot;
using Mirage.Logging;
using Mirage.Messages;
using Mirage.RemoteCalls;
using Mirage.Serialization;

namespace Mirage
{
    [GlobalClass]
    public partial class ClientObjectManager : Node
    {
        private static readonly ILogger logger = LogFactory.GetLogger(typeof(ClientObjectManager));

        /// <summary>
        /// Seconds an RPC that returns a value (<c>Task&lt;T&gt;</c>) waits for the server's reply before its task fails with a
        /// <see cref="System.TimeoutException"/>. 0 (the default) waits until the reply arrives, the client disconnects
        /// or the object is despawned.
        /// </summary>
        [Export] public float ReplyTimeout;

        internal RpcHandler _rpcHandler;

        private NetworkClient _client;
        public NetworkClient Client => _client;

        /// <summary>
        /// The parent for spawned prefabs that have no network parent, when <see cref="SpawnParentResolver"/> doesn't pick one.
        /// <para>If null, freed or outside the tree, the tree's root is used instead.</para>
        /// </summary>
        [Export] public Node SpawnParent;

        /// <summary>
        /// Optional: picks the parent for a spawned prefab that has no network parent. Return null to fall back to
        /// <see cref="SpawnParent"/>.
        /// <para>Called before the object is instantiated, so it sees only the message.</para>
        /// </summary>
        public Func<SpawnMessage, Node> SpawnParentResolver;

        /// <summary>
        /// Spawn messages whose network parent isn't spawned on this client yet, by the parent's netId. The server sends
        /// parents first, so this only fills up while an async spawn handler is still creating the parent.
        /// </summary>
        private readonly Dictionary<uint, List<SpawnMessage>> _waitingForParent = new Dictionary<uint, List<SpawnMessage>>();

        /// <summary>NetIds whose async spawn handler is still running.</summary>
        private readonly HashSet<uint> _asyncInFlight = new HashSet<uint>();

        /// <summary>NetIds the server destroyed while their async spawn handler was still running.</summary>
        private readonly HashSet<uint> _destroyedWhileAsync = new HashSet<uint>();

        /// <summary>
        /// The newest spawn message for a netId whose async spawn handler was still running when it arrived (the server sent
        /// the object again, for example after AssignClientAuthority). Applied to the object when the handler finishes.
        /// </summary>
        private readonly Dictionary<uint, SpawnMessage> _spawnAfterAsync = new Dictionary<uint, SpawnMessage>();

        /// <summary>Counts disconnects, so an async spawn handler can tell that the session it started in has ended.</summary>
        private int _session;

        /// <summary>
        /// NetIds of objects this client freed itself before the server destroyed them (see <see cref="OnIdentityFreedLocally"/>),
        /// so their destroy message, if it still comes, isn't reported as unknown.
        /// </summary>
        private readonly HashSet<uint> _freedLocally = new HashSet<uint>();

        /// <summary>
        /// List of prefabs that will be registered with the spawning system.
        /// <para>For each of these prefabs, ClientManager.RegisterPrefab() will be automatically invoke.</para>
        /// </summary>
        [Export] public PackedScene[] PackedScenes;

        /// <summary>
        /// On a remote client, deactivate scene objects (hidden and ProcessMode Disabled, see
        /// <see cref="NetworkIdentity.SetNetworkActive"/>) until the server spawns them, like Unity Mirage does. Without
        /// it they run their own logic on the client before the server's state arrives, and one the server destroyed
        /// before this client joined stays alive here.
        /// <para>
        /// Deactivation starts once the client is connected (not while it is still connecting), for the scene objects
        /// registered then and in every later <see cref="PrepareToSpawnSceneObjects"/>. When the session ends (a disconnect,
        /// a connect that failed, the server stopping or the host leaving), every scene object gets back the ProcessMode and
        /// visibility it had before this client changed them, so the scene works offline and a host started afterwards
        /// spawns it as the scene saved it.
        /// </para>
        /// <para>
        /// Off by default: while connected, a scene object the server never spawns stays disabled, so only turn it on when
        /// scene ids are known to match (for example with a scene manifest check in the scene-ready handshake). Never
        /// applies to the host.
        /// </para>
        /// </summary>
        [Export] public bool DeactivateSceneObjectsUntilSpawned;

        /// <summary>
        /// Scene objects whose active state this client changed in the current session (deactivated until spawned,
        /// unspawned, or given the spawn message's active state). <see cref="OnClientDisconnected"/> puts them back.
        /// </summary>
        private readonly HashSet<NetworkIdentity> _activeStateChanged = new HashSet<NetworkIdentity>();

        /// <summary>
        /// This is a dictionary of the prefabs and deligates that are registered on the client with ClientScene.RegisterPrefab().
        /// <para>The key to the dictionary is the prefab asset Id.</para>
        /// </summary>
        internal readonly Dictionary<int, SpawnHandler> _handlers = new Dictionary<int, SpawnHandler>();

        /// <summary>
        /// List of handler that will be used
        /// </summary>
        internal readonly List<DynamicSpawnHandlerDelegate> _dynamicHandlers = new List<DynamicSpawnHandlerDelegate>();

        /// <summary>
        /// This is dictionary of the disabled NetworkIdentity objects in the scene that could be spawned by messages from the server.
        /// <para>The key to the dictionary is the NetworkIdentity sceneId.</para>
        /// </summary>
        public readonly Dictionary<ulong, NetworkIdentity> spawnableObjects = new Dictionary<ulong, NetworkIdentity>();

        internal void ClientStarted(NetworkClient client)
        {
            if (_client != null && _client != client)
                throw new InvalidOperationException($"ClientObjectManager already in use by another NetworkClient, current:{_client}, new:{client}");

            _client = client;
            _client.Disconnected.AddListener(OnClientDisconnected);
            if (!_client.IsLocalClient)
                _client.Connected.AddListener(OnClientConnected);

            RegisterPrefabs(PackedScenes, true);

            // prepare objects right away so objects in first scene can be spawned
            // if user changes scenes without NetworkSceneManager then they will need to manually call it again
            // (not connected yet: DeactivateSceneObjectsUntilSpawned waits for OnClientConnected)
            PrepareToSpawnSceneObjects();

            if (_client.IsLocalClient)
            {
                RegisterHostHandlers();
            }
            else
            {
                RegisterMessageHandlers();
            }
        }

        /// <summary>Called by <see cref="NetworkClient.UpdateReceive"/> every frame</summary>
        internal void UpdateReplyTimeouts()
        {
            _rpcHandler?.ExpireTimedOut(ReplyTimeout);
        }

        /// <summary>
        /// The remote client is connected: with <see cref="DeactivateSceneObjectsUntilSpawned"/>, its unspawned scene objects
        /// are deactivated from now on. Not earlier, so a connect that fails never touches them.
        /// </summary>
        private void OnClientConnected(NetworkPlayer _)
        {
            if (DeactivateSceneObjectsUntilSpawned)
                PrepareToSpawnSceneObjects();
        }

        private void OnClientDisconnected(ClientStoppedReason reason)
        {
            try
            {
                _rpcHandler?.CancelAll($"the client disconnected ({reason})");
                _session++;
                _waitingForParent.Clear();
                // a handler still running sees _client == null when it finishes, and frees what it made
                _asyncInFlight.Clear();
                _destroyedWhileAsync.Clear();
                _spawnAfterAsync.Clear();
                _freedLocally.Clear();
                ClearSpawners();
                DestroyAllClientObjects();
            }
            finally
            {
                // The session is over, however it ended (a disconnect, a failed connect, the server stopping or the host
                // leaving): every scene object this client deactivated or changed gets back the state the scene gave it,
                // so the scene works offline again and a host started next spawns it as saved.
                RestoreSceneObjects();
                spawnableObjects.Clear();

                // reset for next run
                _client.Connected.RemoveListener(OnClientConnected);
                _client.Disconnected.RemoveListener(OnClientDisconnected);
                _client = null;
            }
        }

        /// <summary>Puts back the ProcessMode and visibility of every scene object this client changed in its session.</summary>
        private void RestoreSceneObjects()
        {
            foreach (var identity in _activeStateChanged)
            {
                // freed with its level during the session
                if (identity == null || !IsInstanceValid(identity))
                    continue;
                try
                {
                    identity.RestoreActiveState();
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
            _activeStateChanged.Clear();
        }

        /// <summary>This client changed a scene object's active state: remember it, to put it back when the session ends.</summary>
        private void TrackActiveStateChange(NetworkIdentity identity)
        {
            identity.ActiveStateChangedByClient = true;
            _activeStateChanged.Add(identity);
        }

        private void DeactivateSceneObject(NetworkIdentity identity)
        {
            // hidden and not processing (a hidden node still processes and simulates physics)
            identity.SetNetworkActive(false);
            TrackActiveStateChange(identity);
        }

        internal void RegisterHostHandlers()
        {
            _client.MessageHandler.RegisterHandler<ObjectDestroyMessage>(msg => { });
            _client.MessageHandler.RegisterHandler<ObjectHideMessage>(msg => { });
            _client.MessageHandler.RegisterHandler<SpawnMessage>(OnHostClientSpawn);
            _client.MessageHandler.RegisterHandler<RemoveAuthorityMessage>(OnRemoveAuthority);
            _client.MessageHandler.RegisterHandler<RemoveCharacterMessage>(OnRemoveCharacter);
        }

        internal void RegisterMessageHandlers()
        {
            _client.MessageHandler.RegisterHandler<ObjectDestroyMessage>(OnObjectDestroy);
            _client.MessageHandler.RegisterHandler<ObjectHideMessage>(OnObjectHide);
            _client.MessageHandler.RegisterHandler<SpawnMessage>(OnSpawn);
            _client.MessageHandler.RegisterHandler<RemoveAuthorityMessage>(OnRemoveAuthority);
            _client.MessageHandler.RegisterHandler<RemoveCharacterMessage>(OnRemoveCharacter);
            _rpcHandler = new RpcHandler(_client.MessageHandler, _client.World, RpcInvokeType.ClientRpc);
        }

        private bool ConsiderForSpawning(NetworkIdentity identity)
        {
            // not spawned yet, not hidden, etc.?
            return !identity.IsSpawned &&
                   identity.IsSceneObject;
        }

        // this is called from message handler for Owner message
        internal void InternalAddCharacter(NetworkIdentity identity)
        {
            if (!_client.Active)
            {
                throw new InvalidOperationException("Can't add character while client is not active");
            }

            _client.Player.Identity = identity;
        }

        /// <summary>
        /// Call this after loading/unloading a scene in the client after connection to register the spawnable objects
        /// </summary>
        public void PrepareToSpawnSceneObjects()
        {
            // Those of a scene that is gone: nothing would let go of them until the client disconnects
            _activeStateChanged.RemoveWhere(identity => !IsInstanceValid(identity));

            // add all unspawned NetworkIdentities to spawnable objects
            spawnableObjects.Clear();
            var sceneObjects = this.GetAllNetworkIdentities().Where(ConsiderForSpawning);

            // the host's objects are the server's, which spawned and activated them. Not before the client is connected: a
            // connect that fails must leave the scene as it is (OnClientConnected deactivates them then)
            var deactivate = DeactivateSceneObjectsUntilSpawned && _client != null && !_client.IsLocalClient && _client.IsConnected;

            foreach (var obj in sceneObjects)
            {
                var sceneId = obj.SceneId.Value;
                if (!spawnableObjects.TryAdd(sceneId, obj))
                {
                    logger.LogError($"Scene id {sceneId:X16} is used by '{spawnableObjects[sceneId].GetPath()}' and '{obj.GetPath()}'. The second one will never spawn.");
                    continue;
                }
                if (deactivate)
                    DeactivateSceneObject(obj);
            }
        }

        #region Spawn Prefabs and handlers
        /// <summary>
        /// Calls <see cref="RegisterPrefab(PackedScene)"/> on each object in the <paramref name="prefabs"/> collection
        /// </summary>
        /// <param name="prefabs"></param>
        /// <param name="skipExisting">Dont call <see cref="RegisterPrefab"/> for prefab's who's hash is already in the list of handlers. This can happen if custom handler is added for a prefab in the insepctor list</param>
        public void RegisterPrefabs(IEnumerable<PackedScene> prefabs, bool skipExisting)
        {
            if (prefabs == null)
                return;

            foreach (var prefab in prefabs)
            {
                if (prefab == null)
                    continue;

                if (skipExisting)
                {
                    // check if the hash is ready in collection
                    // if it is, then skip
                    var prefabHash = PrefabHashHelper.GetPrefabHash(prefab);
                    if (_handlers.ContainsKey(prefabHash))
                        continue;
                }

                RegisterPrefab(prefab);
            }
        }


        /// <summary>
        /// Find the registered or dynamic handler for <paramref name="prefabHash"/>
        /// <para>Useful for debuggers</para>
        /// </summary>
        /// <param name="prefabHash">asset id of the prefab</param>
        /// <returns>true if prefab was registered</returns>
        /// <exception cref="ArgumentException">Thrown when <paramref name="prefabHash"/> is 0</exception>
        /// <exception cref="SpawnObjectException">Thrown prefab </exception>
        public SpawnHandler GetSpawnHandler(int prefabHash)
        {
            ThrowIfZeroHash(prefabHash);

            if (_handlers.TryGetValue(prefabHash, out var registeredHandle))
            {
                if (logger.LogEnabled()) logger.Log($"Found Registered Handle for {prefabHash}");
                return registeredHandle;
            }

            foreach (var dynamicHandler in _dynamicHandlers)
            {
                var handler = dynamicHandler.Invoke(prefabHash);
                if (handler != null)
                {
                    if (logger.LogEnabled()) logger.Log($"Found Dynamic Handle for {prefabHash}");
                    return handler;
                }
            }

            ThrowMissingHandler(prefabHash);
            return null;
        }

        /// <summary>
        /// Registers a prefab with the spawning system.
        /// <para>
        /// When a NetworkIdentity object is spawned on the server with ServerObjectManager.Spawn(),
        /// the server will send a spawn message to the client with the PrefabHash.
        /// the client then finds the prefab registered with RegisterPrefab() to instantiate the client object.
        /// </para>
        /// <para>The ClientObjectManager has a list of spawnable prefabs, it uses this function to register those prefabs with the ClientScene.</para>
        /// <para>The set of current spawnable object is available in the ClientScene static member variable ClientScene.prefabs, which is a dictionary of PrefabHash and prefab references.</para>
        /// </summary>
        /// <param name="identity">A Prefab that will be spawned.</param>
        /// <param name="newPrefabHash">A hash to be assigned to this prefab. This allows a dynamically created game object to be registered for an already known asset Id.</param>
        public void RegisterPrefab(PackedScene identity)
        {
            var hash = PrefabHashHelper.GetPrefabHash(identity);
            RegisterPrefab(identity, hash);
        }

        /// <summary>
        /// Registers a prefab with the spawning system.
        /// <para>
        /// When a NetworkIdentity object is spawned on the server with ServerObjectManager.Spawn(),
        /// the server will send a spawn message to the client with the PrefabHash.
        /// the client then finds the prefab registered with RegisterPrefab() to instantiate the client object.
        /// </para>
        /// <para>The ClientObjectManager has a list of spawnable prefabs, it uses this function to register those prefabs with the ClientScene.</para>
        /// <para>The set of current spawnable object is available in the ClientScene static member variable ClientScene.prefabs, which is a dictionary of PrefabHash and prefab references.</para>
        /// </summary>
        /// <param name="identity">A Prefab that will be spawned.</param>
        // todo does inheritdoc here? instead of having duplicate doc comments for each RegisterPrefab
        public void RegisterPrefab(PackedScene identity, int prefabHash)
        {
            ThrowIfExists(prefabHash, identity);

            if (logger.LogEnabled()) logger.Log($"Registering prefab '{identity.ResourceName}' as asset:{prefabHash:X}");
            _handlers[prefabHash] = new SpawnHandler(identity);
        }

        /// <summary>
        /// Registers an unspawn handler for a prefab
        /// <para>Should be called after RegisterPrefab</para>
        /// </summary>
        /// <param name="identity">Prefab to add handler for</param>
        /// <param name="unspawnHandler">A method to use as a custom un-spawnhandler on clients.</param>
        public void RegisterUnspawnHandler(PackedScene identity, UnSpawnDelegate unspawnHandler)
        {
            if (unspawnHandler == null)
                throw new ArgumentNullException(nameof(unspawnHandler));

            var prefabHash = PrefabHashHelper.GetPrefabHash(identity);
            if (!_handlers.ContainsKey(prefabHash))
            {
                throw new InvalidOperationException($"No prefab with hash {prefabHash:X}. Prefab must be registered before adding unspawn handler");
            }

            if (_handlers[prefabHash].Prefab == null)
            {
                throw new InvalidOperationException($"Existing handler for {prefabHash:X} was not a prefab. Prefab must be registered before adding unspawn handler");
            }

            if (logger.LogEnabled()) logger.Log($"Registering custom prefab '{identity.ResourceName}' as asset:{prefabHash:X} {unspawnHandler.Method.Name}");

            _handlers[prefabHash].AddUnspawnHandler(unspawnHandler);
        }

        /// <summary>
        /// Removes a registered spawn prefab that was setup with ClientScene.RegisterPrefab.
        /// </summary>
        /// <param name="identity">The prefab to be removed from registration.</param>
        public void UnregisterPrefab(NetworkIdentity identity)
        {
            var prefabHash = identity.PrefabHash;

            _handlers.Remove(prefabHash);
        }

        /// <summary>
        /// This is an advanced spawning function that registers a custom prefabHash with the UNET spawning system.
        /// <para>This can be used to register custom spawning methods for an prefabHash - instead of the usual method of registering spawning methods for a prefab. This should be used when no prefab exists for the spawned objects - such as when they are constructed dynamically at runtime from configuration data.</para>
        /// </summary>
        /// <param name="prefabHash"></param>
        /// <param name="spawnHandler">A method to use as a custom spawnhandler on clients.</param>
        /// <param name="unspawnHandler">A method to use as a custom un-spawnhandler on clients.</param>
        public void RegisterSpawnHandler(int prefabHash, SpawnHandlerDelegate spawnHandler, UnSpawnDelegate unspawnHandler)
        {
            ValidateRegisterSpawnHandler(prefabHash, spawnHandler, unspawnHandler);

            _handlers[prefabHash] = new SpawnHandler(spawnHandler, unspawnHandler);
        }

        public void RegisterSpawnHandler(int prefabHash, SpawnHandlerAsyncDelegate spawnHandler, UnSpawnDelegate unspawnHandler)
        {
            ValidateRegisterSpawnHandler(prefabHash, spawnHandler, unspawnHandler);

            _handlers[prefabHash] = new SpawnHandler(spawnHandler, unspawnHandler);
        }

        private void ValidateRegisterSpawnHandler(int prefabHash, Delegate spawnHandler, UnSpawnDelegate unspawnHandler)
        {
            if (spawnHandler == null)
                throw new ArgumentNullException(nameof(spawnHandler));

            ThrowIfZeroHash(prefabHash);
            ThrowIfExists(prefabHash);

            if (logger.LogEnabled())
            {
                var spawnName = spawnHandler?.Method.Name ?? "<NULL>";
                var unspawnName = unspawnHandler?.Method.Name ?? "<NULL>";
                logger.Log($"RegisterSpawnHandler PrefabHash:'{prefabHash:X}' Spawn:{spawnName} UnSpawn:{unspawnName}");
            }
        }

        /// <summary>
        /// Removes a registered spawn handler function that was registered with ClientScene.RegisterHandler().
        /// </summary>
        /// <param name="prefabHash">The prefabHash for the handler to be removed for.</param>
        public void UnregisterSpawnHandler(int prefabHash)
        {
            _handlers.Remove(prefabHash);
        }

        /// <summary>
        /// This clears the registered spawn prefabs and spawn handler functions for this client.
        /// </summary>
        public void ClearSpawners()
        {
            _handlers.Clear();
        }

        public void RegisterDynamicSpawnHandler(DynamicSpawnHandlerDelegate dynamicHandler)
        {
            if (dynamicHandler == null)
                throw new ArgumentNullException(nameof(dynamicHandler));

            _dynamicHandlers.Add(dynamicHandler);
        }

        private static void ThrowIfZeroHash(int prefabHash)
        {
            if (prefabHash == 0)
                throw new ArgumentException("prefabHash is zero", nameof(prefabHash));
        }
        private static void ThrowMissingHandler(int prefabHash)
        {
            throw new SpawnObjectException($"No prefab for {prefabHash:X}. did you forget to add it to the ClientObjectManager?");
        }
        private void ThrowIfExists(int prefabHash, PackedScene newPrefab = null)
        {
            if (_handlers.ContainsKey(prefabHash))
            {
                var old = _handlers[prefabHash];
                // if trying to register the same prefab, dont throw
                if (newPrefab != null && old.Prefab == newPrefab)
                    return;

                var typeString = old.Prefab != null
                    ? "Prefab"
                    : "Handlers";

                throw new InvalidOperationException($"{typeString} with hash {prefabHash:X} already registered. " +
                    $"Unregister before adding new or prefabshandlers. Too add Unspawn handler to prefab use RegisterUnspawnHandler instead");
            }
        }

        #endregion

        private void UnSpawn(NetworkIdentity identity)
        {
            // have to store netid, so we can remove it from world, this is because NetworkReset will clear it
            var netId = identity.NetId;

            logger.Assert(!_client.IsLocalClient, "UnSpawn should not be called in host mode");
            // it is useful to remove authority when destroying the object
            // this can be useful to clean up stuff after a local player is destroyed
            // call before StopClient, but dont reset the HasAuthority bool, people might want to use HasAuthority from stopclient or destroy
            if (identity.HasAuthority)
                identity.CallStopAuthority();

            identity.StopClient();

            // scene objects first: a scene object is never a prefab, whatever its PrefabHash says
            if (identity.IsSceneObject)
            {
                identity.NetworkReset();
                // inactive until the server spawns it again; put back as the scene saved it when the session ends
                DeactivateSceneObject(identity);

                spawnableObjects[identity.SceneId.Value] = identity;
            }
            else if (_handlers.TryGetValue(identity.PrefabHash, out var handler) && handler.UnspawnHandler != null)
            {
                handler.UnspawnHandler.Invoke(identity);
                // need to call reset incase user puts object in pool and wants to re-use it later
                // it needs to be dont after the handler so user still has access to network fields while cleaning it up
                identity.NetworkReset();
            }
            else
            {
                // no NetworkReset here, so HasAuthority and NetId stay readable until the node is freed. Pending
                // owner-to-server changes can't be sent any more (the server destroyed the object), so drop them.
                identity.SyncVarSender?.RemoveDirtyObject(identity);
                // the object is unspawned already: freeing Root must not report it again
                identity.DisarmRootWatcher();
                identity.Root.QueueFree();
            }

            _client.World.RemoveIdentity(netId);
        }

        /// <summary>
        /// Destroys all networked objects on the client.
        /// <para>This can be used to clean up when a network connection is closed.</para>
        /// </summary>
        public void DestroyAllClientObjects()
        {
            // dont destroy objects if we are server
            if (_client.IsLocalClient)
            {
                if (logger.LogEnabled()) logger.Log("Skipping DestroyAllClientObjects because we are host client");
                return;
            }

            // create copy so they can be removed inside loop
            // allocation here are fine because is part of clean up
            var all = _client.World.SpawnedIdentities.ToArray();

            foreach (var identity in all)
            {
                // Root is a native call on the identity: check the identity first (freed here before the server unspawned it)
                if (identity != null && IsInstanceValid(identity) && IsInstanceValid(identity.Root))
                {
                    // each object on its own: a stop handler that throws must not leave the others spawned
                    try
                    {
                        UnSpawn(identity);
                    }
                    catch (Exception e)
                    {
                        logger.LogException(e);
                    }
                }
            }
            _client.World.ClearSpawnedObjects();
        }

        private void ApplySpawnPayload(NetworkIdentity identity, SpawnMessage msg)
        {
            // for a scene object the message's PrefabHash is half of its scene id, not a prefab
            if (!msg.SceneHash.HasValue)
                identity.PrefabHash = msg.PrefabHash;

            identity.SetClientValues(this, msg);

            if (msg.IsMainCharacter)
                InternalAddCharacter(identity);

            // deserialize components if any payload
            // (Count is 0 if there were no components)
            if (msg.Payload.Count > 0)
            {
                using (var payloadReader = NetworkReaderPool.GetReader(msg.Payload, _client.World))
                {
                    identity.OnDeserializeAll(payloadReader, true);
                }
            }

            // objects spawned as part of initial state are started on a second pass
            identity.NotifyAuthority();
            identity.StartClient();
            CheckForLocalPlayer(identity);
        }

        /// <summary>
        /// True once the client has stopped. Messages already received can still be handled after a disconnect, for
        /// example the rest of a batch after a handler disconnected the client (an exception with DisconnectOnException, or
        /// a handler that disconnects on purpose). OnClientDisconnected has cleaned up by then.
        /// </summary>
        private bool IsStopped(string what)
        {
            if (_client != null)
                return false;
            if (logger.LogEnabled()) logger.Log($"Ignoring {what}: the client has stopped");
            return true;
        }

        internal void OnSpawn(SpawnMessage msg)
        {
            if (IsStopped($"spawn of netId {msg.NetId}"))
                return;

            if (msg.PrefabHash == default && msg.SceneHash == default)
                throw new SpawnObjectException($"Empty prefabHash and sceneId for netId: {msg.NetId}");

            if (logger.LogEnabled()) logger.Log($"[ClientObjectManager] Spawn: {msg}");

            // Its async spawn handler is still running: starting another would make a second instance. Keep the newest
            // message and apply it to the object when the handler finishes.
            if (_asyncInFlight.Contains(msg.NetId))
            {
                if (logger.LogEnabled()) logger.Log($"[ClientObjectManager] netId:{msg.NetId} is still being created by its async spawn handler: applying this spawn message when it finishes");
                _spawnAfterAsync[msg.NetId] = KeepPayload(msg);
                return;
            }

            // was the object already spawned?
            var existing = _client.World.TryGetIdentity(msg.NetId, out var identity);

            if (!existing)
            {
                //is the object on the prefab or scene object lists?
                if (msg.SceneHash.HasValue)
                {
                    identity = SpawnSceneObject(msg);
                }
                else
                {
                    // a spawn message for the same object that is still waiting for its parent is replaced by this one
                    RemoveWaiting(msg.NetId);

                    // network parent not spawned here yet: only possible while an async handler is still creating it
                    if (msg.SpawnValues.ParentNetId is uint parentNetId && !_client.World.TryGetIdentity(parentNetId, out _))
                    {
                        if (_asyncInFlight.Contains(parentNetId) || IsWaiting(parentNetId))
                        {
                            WaitForParent(parentNetId, msg);
                            return;
                        }
                        logger.LogWarning($"Spawn netId:{msg.NetId}: its network parent netId:{parentNetId} is not spawned on this client. Spawning it under the spawn parent instead.");
                    }

                    var handler = GetSpawnHandler(msg.PrefabHash);
                    if (handler.IsAsyncSpawn())
                    {
                        _asyncInFlight.Add(msg.NetId);
                        OnSpawnAsync(handler.HandlerAsync, msg).Forget();
                        return;
                    }
                    else
                    {
                        identity = SpawnPrefab(msg, handler);
                    }
                }
                // no else here, should never get here because of check at start of method
            }
            else
            {
                // a spawn message for an object this client already has (Respawn, ReplaceCharacter, AssignClientAuthority)
                ApplyToExistingObject(identity, msg);
            }

            AfterSpawn(msg, existing, identity);
        }

        private void AfterSpawn(SpawnMessage msg, bool alreadyExisted, NetworkIdentity spawnedIdentity)
        {
            // should never happen, Spawn methods above should throw instead
            Debug.Assert(spawnedIdentity != null);

            if (spawnedIdentity.NetId != 0 && spawnedIdentity.NetId != msg.NetId)
                logger.LogWarning($"Spawn Identity already had a netId but SpawnMessage has a differnet NetId. Current Id={spawnedIdentity.NetId}, SpawnMessag Id={msg.NetId}");

            ApplySpawnPayload(spawnedIdentity, msg);

            // add after applying payload, but only if it is new object
            if (!alreadyExisted)
            {
                _client.World.AddIdentity(msg.NetId, spawnedIdentity);
                SpawnWaitingChildren(msg.NetId);
            }
        }

        private void WaitForParent(uint parentNetId, SpawnMessage msg)
        {
            if (logger.LogEnabled()) logger.Log($"[ClientObjectManager] netId:{msg.NetId} waits for its network parent netId:{parentNetId}");

            if (!_waitingForParent.TryGetValue(parentNetId, out var list))
                _waitingForParent[parentNetId] = list = new List<SpawnMessage>();
            list.Add(KeepPayload(msg));
        }

        /// <summary>The message with a copy of its payload: the payload's buffer is reused once the message handler returns.</summary>
        private static SpawnMessage KeepPayload(SpawnMessage msg)
        {
            msg.Payload = msg.Payload.Count > 0 ? new ArraySegment<byte>(msg.Payload.ToArray()) : default;
            return msg;
        }

        /// <summary>
        /// <paramref name="parentNetId"/> will never spawn on this client: its async spawn handler failed, or the server
        /// destroyed it while it was being created or while it waited for its own parent. The server still has the objects
        /// that wait for it, so they spawn now, without their network parent (each with a warning), instead of waiting forever.
        /// </summary>
        private void FlushWaitingChildren(uint parentNetId, string reason)
        {
            if (!_waitingForParent.TryGetValue(parentNetId, out var list))
                return;
            if (list.Count == 0)
            {
                _waitingForParent.Remove(parentNetId);
                return;
            }

            logger.LogWarning($"netId {parentNetId} {reason}: spawning the {list.Count} object(s) waiting for it as their network parent without it.");
            SpawnWaitingChildren(parentNetId);
        }

        private void SpawnWaitingChildren(uint parentNetId)
        {
            if (!_waitingForParent.Remove(parentNetId, out var list))
                return;

            foreach (var msg in list)
            {
                // each child on its own: one that fails must not lose the others
                try
                {
                    OnSpawn(msg);
                }
                catch (Exception e)
                {
                    logger.LogException(e);
                }
            }
        }

        private bool IsWaiting(uint netId)
        {
            foreach (var list in _waitingForParent.Values)
            {
                if (list.Exists(m => m.NetId == netId))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Drops every spawn message for <paramref name="netId"/> that is still waiting for its parent (the server can send
        /// an object again while it waits, for example after AssignClientAuthority). True if there was one.
        /// </summary>
        private bool RemoveWaiting(uint netId)
        {
            var removed = false;
            foreach (var list in _waitingForParent.Values)
                removed |= list.RemoveAll(m => m.NetId == netId) > 0;
            return removed;
        }

        /// <summary>
        /// The parent for a spawned object: the network parent's root (or the node at <see cref="SpawnValues.ParentPath"/>
        /// under it) if the message has one, otherwise <see cref="GetSpawnParent"/>.
        /// <para>Public so custom spawn handlers can follow the same rules.</para>
        /// </summary>
        /// <param name="valuesFrame">
        /// The node the message's transform is relative to, for <see cref="ApplySpawnValuesBeforeEnterTree"/>: the network
        /// parent's root, or null when the transform is in world space.
        /// </param>
        public Node ResolveParent(in SpawnMessage msg, out Node valuesFrame)
        {
            var values = msg.SpawnValues;
            if (values.ParentNetId is uint parentNetId && _client.World.TryGetIdentity(parentNetId, out var parentIdentity) && IsInstanceValid(parentIdentity))
            {
                var parentRoot = parentIdentity.Root;
                Node attach = parentRoot;
                if (!string.IsNullOrEmpty(values.ParentPath))
                {
                    attach = parentRoot.GetNodeOrNull(values.ParentPath);
                    if (attach == null)
                    {
                        // the transform is relative to the parent root, so it still lands where the server has it relative to the root
                        logger.LogWarning($"Spawn netId:{msg.NetId}: '{values.ParentPath}' not found under '{parentRoot.Name}'. Attaching to '{parentRoot.Name}' itself, at the same place relative to it.");
                        attach = parentRoot;
                    }
                }
                valuesFrame = parentRoot;
                return attach;
            }

            valuesFrame = null;
            return GetSpawnParent(msg);
        }

        /// <summary>
        /// The parent for a spawned object without a network parent: <see cref="SpawnParentResolver"/>, then
        /// <see cref="SpawnParent"/>, then the tree's root.
        /// </summary>
        public Node GetSpawnParent(in SpawnMessage msg)
        {
            var resolved = SpawnParentResolver?.Invoke(msg);
            if (IsUsableParent(resolved))
                return resolved;

            if (IsUsableParent(SpawnParent))
                return SpawnParent;

            if (SpawnParentResolver != null || SpawnParent != null)
                logger.LogWarning($"Spawn netId:{msg.NetId}: no usable spawn parent (SpawnParentResolver gave {(resolved == null ? "null" : resolved.Name)}, SpawnParent is {(SpawnParent == null ? "null" : "freed or outside the tree")}). Using the tree's root.");
            return GetTree().Root;
        }

        private static bool IsUsableParent(Node node) => node != null && IsInstanceValid(node) && node.IsInsideTree();

        /// <summary>
        /// Applies the name, transform and active state from <paramref name="values"/> to the identity's Root while it is
        /// not in the tree yet, for the parent it is about to be added to. Custom spawn handlers can call this before their
        /// own AddChild.
        /// </summary>
        /// <param name="valuesFrame">The node the transform is relative to (see <see cref="ResolveParent"/>), or null for world space.</param>
        public static void ApplySpawnValuesBeforeEnterTree(NetworkIdentity identity, in SpawnValues values, Node parent, Node valuesFrame, uint netId = 0)
        {
            var root = identity.Root;
            root.Name = ResolveSpawnName(parent, values.Name, root.Name, netId);
            SpawnTransform.Apply(root, values, parent, valuesFrame);
            identity.SetNetworkActiveState(values.Visible, values.Processing);
        }

        /// <summary>
        /// The name for a spawned root, picked before AddChild so Godot never has to rename it:
        /// <list type="number">
        /// <item>the server's root name, unless it is empty or engine-generated ("@Class@123");</item>
        /// <item>otherwise the prefab's own root name;</item>
        /// <item>if <paramref name="parent"/> already has a child with that name: the name plus "_" and the netId. NetIds
        /// are the same on every peer, so every client picks the same name.</item>
        /// </list>
        /// If even that collides, AddChild(forceReadableName: true) makes it "Name2" instead of "@Class@123".
        /// </summary>
        public static string ResolveSpawnName(Node parent, string sentName, string prefabName, uint netId)
        {
            var name = !string.IsNullOrEmpty(sentName) && !sentName.StartsWith('@') ? sentName : prefabName;
            name = name.ValidateNodeName();
            if (parent != null && netId != 0 && parent.HasNode(name))
                name = $"{name}_{netId}";
            return name;
        }

        /// <summary>
        /// A spawn message for an object this client already has: moves it to the server's transform and active state.
        /// The name is not applied (the node is in the tree, and renaming could collide).
        /// </summary>
        private void ApplyToExistingObject(NetworkIdentity identity, in SpawnMessage msg)
        {
            var values = msg.SpawnValues;
            var root = identity.Root;
            var parent = root.GetParent();
            if (parent == null)
                return;

            if (values.ParentNetId.HasValue)
            {
                // only valid while it is still attached where the server says
                var attach = ResolveParent(msg, out var frame);
                if (frame != null && attach == parent)
                    SpawnTransform.Apply(root, values, parent, frame);
                else if (logger.LogEnabled())
                    logger.Log($"{identity} is not under its network parent {values.ParentNetId} on this client: keeping its transform");
            }
            else
            {
                SpawnTransform.Apply(root, values, parent, null);
            }

            ApplyActiveValues(identity, values);
        }

        /// <summary>The spawn message's visibility and processing state, if it sent them (SyncWithServer, ForceEnable).</summary>
        private void ApplyActiveValues(NetworkIdentity identity, in SpawnValues values)
        {
            if (!values.Visible.HasValue && !values.Processing.HasValue)
                return;
            identity.SetNetworkActiveState(values.Visible, values.Processing);
            if (identity.IsSceneObject)
                TrackActiveStateChange(identity);
        }

        private async Task OnSpawnAsync(SpawnHandlerAsyncDelegate spawnHandler, SpawnMessage msg)
        {
            // the client can disconnect (and even connect again) while the handler runs
            var session = _session;
            try
            {
                // copy payload into new buffer, because it will be release and re-used when this function awaits
                // todo can this be optimized
                using (var writer = NetworkWriterPool.GetWriter())
                {
                    writer.Write(msg.Payload);
                    // use read and write so that payload will look the same as original
                    using (var reader = NetworkReaderPool.GetReader(writer.ToArraySegment(), null))
                    {
                        msg.Payload = reader.Read<ArraySegment<byte>>();

                        var identity = await spawnHandler.Invoke(msg);

                        var stillConnected = session == _session && _client != null && _client.Active;
                        var destroyed = stillConnected && _destroyedWhileAsync.Remove(msg.NetId);
                        SpawnMessage newer = default;
                        var hasNewer = false;
                        if (stillConnected)
                        {
                            _asyncInFlight.Remove(msg.NetId);
                            hasNewer = _spawnAfterAsync.Remove(msg.NetId, out newer);
                        }

                        if (!stillConnected || destroyed)
                        {
                            if (logger.LogEnabled()) logger.Log($"Async spawn of netId {msg.NetId} finished after {(destroyed ? "the server destroyed it" : "the client stopped")}: freeing it");
                            if (identity != null && IsInstanceValid(identity) && IsInstanceValid(identity.Root))
                                identity.Root.QueueFree();
                            // objects outside its subtree (Manual parenting) that wait for it are still on the server
                            if (destroyed)
                                FlushWaitingChildren(msg.NetId, "was destroyed while its async spawn handler ran");
                            return;
                        }

                        AfterSpawn(msg, false, identity);

                        // the server sent it again while the handler ran: apply the newest values to the object
                        if (hasNewer)
                            OnSpawn(newer);
                    }
                }
            }
            // todo, should we allow async message handler? then we can just try/catch in there. Would also simplify spawnasync
            // this async is called from message handler, so we want to catch and maybe disconnect
            catch (Exception e)
            {
                if (session == _session && _client != null)
                {
                    _asyncInFlight.Remove(msg.NetId);
                    _destroyedWhileAsync.Remove(msg.NetId);
                    _spawnAfterAsync.Remove(msg.NetId);
                    _client.MessageHandler.LogAndCheckDisconnect(_client.Player, e);
                    // still connected (DisconnectOnException off): its children must not wait for it forever
                    if (session == _session && _client != null && !_client.World.TryGetIdentity(msg.NetId, out _))
                        FlushWaitingChildren(msg.NetId, "failed to spawn (its async spawn handler threw)");
                }
                else
                {
                    logger.LogException(e);
                }
            }
        }

        private NetworkIdentity SpawnPrefab(SpawnMessage msg, SpawnHandler handler)
        {
            var spawnHandler = handler.Handler;
            if (spawnHandler != null)
            {
                if (logger.LogEnabled()) logger.Log($"[ClientObjectManager] Custom handler for netid:{msg.NetId}");

                var obj = spawnHandler.Invoke(msg);
                if (obj == null)
                    throw new SpawnObjectException($"Spawn handler for prefabHash={msg.PrefabHash:X} returned null");
                return obj;
            }

            // double check async handler is null
            Debug.Assert(handler.HandlerAsync == null);

            var prefab = handler.Prefab;

            if (logger.LogEnabled()) logger.Log($"[ClientObjectManager] Instantiate Prefab for netid:{msg.NetId}, hash:{msg.PrefabHash}, prefab:{prefab.ResourceName}");

            var clone = prefab.Instantiate();
            // one rule for every spawn path: the identity whose Root is the prefab's top node.
            // Checked before AddChild (it works out of the tree), so a bad prefab never enters the scene.
            NetworkIdentity identity;
            try
            {
                identity = NetworkIdentity.GetFromPrefabInstance(clone, prefab.ResourcePath);
            }
            catch
            {
                clone.Free();
                throw;
            }

            Node parent;
            try
            {
                parent = ResolveParent(msg, out var valuesFrame);
                // name, transform and active state before AddChild, so _EnterTree, _Ready and physics see the final values
                ApplySpawnValuesBeforeEnterTree(identity, msg.SpawnValues, parent, valuesFrame, msg.NetId);
            }
            catch
            {
                clone.Free();
                throw;
            }

            // a readable fallback ("Name2") if the name still collides, instead of "@Class@123"
            parent.AddChild(clone, forceReadableName: true);
            return identity;
        }

        internal NetworkIdentity SpawnSceneObject(SpawnMessage msg)
        {
            var sceneId = PrefabHashHelper.ToSceneId(msg.SceneHash, msg.PrefabHash).Value;

            if (spawnableObjects.TryGetValue(sceneId, out var foundSceneObject))
            {
                spawnableObjects.Remove(sceneId);
                if (logger.LogEnabled()) logger.Log($"[ClientObjectManager] Found scene object for netid:{msg.NetId}, sceneId:{sceneId:X}, obj:{foundSceneObject}");

                // start from the scene's own ProcessMode and visibility (this client deactivated it until spawned, or when the
                // server unspawned it), then apply what the server sent: DoNothing keeps the scene's values
                foundSceneObject.RestoreActiveState();

                // A scene object is already in the tree: the server sends its world transform and never a parent. The name
                // is not applied, so the object keeps the path it has in the scene.
                var values = msg.SpawnValues;
                var root = foundSceneObject.Root;
                var parent = root.GetParent();
                if (parent != null)
                    SpawnTransform.Apply(root, values, parent, valuesFrame: null);
                ApplyActiveValues(foundSceneObject, values);

                return foundSceneObject;
            }

            // failed to spawn
            var errorMsg = $"Failed to spawn scene object sceneId={sceneId:X}";
            // dump the whole spawnable objects dict for easier debugging
            if (logger.LogEnabled())
            {
                var builder = new StringBuilder();
                builder.AppendLine($"{errorMsg} SpawnableObjects.Count={spawnableObjects.Count}");

                foreach (var kvp in spawnableObjects)
                    builder.AppendLine($"Spawnable: SceneId={kvp.Key} name={kvp.Value.Name}");

                logger.Log(builder.ToString());
            }

            throw new SpawnObjectException(errorMsg);
        }

        internal void OnRemoveAuthority(RemoveAuthorityMessage msg)
        {
            if (IsStopped($"RemoveAuthorityMessage for netId {msg.NetId}"))
                return;
            if (logger.LogEnabled()) logger.Log($"Client remove auth handler");

            // was the object already spawned?
            var existing = _client.World.TryGetIdentity(msg.NetId, out var identity);

            if (!existing)
            {
                logger.LogWarning($"Could not find object with id {msg.NetId}");
                return;
            }

            identity.HasAuthority = false;

            identity.NotifyAuthority();
        }

        internal void OnRemoveCharacter(RemoveCharacterMessage msg)
        {
            if (IsStopped("RemoveCharacterMessage"))
                return;
            if (logger.LogEnabled()) logger.Log($"Client remove character handler");

            var player = _client.Player;
            var identity = player.Identity;

            if (identity == null)
            {
                logger.LogWarning($"Could not find player's character");
                return;
            }

            player.Identity = null;
            identity.HasAuthority = msg.KeepAuthority;

            identity.NotifyAuthority();
        }

        internal void OnObjectHide(ObjectHideMessage msg)
        {
            DestroyObject(msg.NetId);
        }

        internal void OnObjectDestroy(ObjectDestroyMessage msg)
        {
            DestroyObject(msg.NetId);
        }

        private void DestroyObject(uint netId)
        {
            if (IsStopped($"destroy of netId {netId}"))
                return;
            if (logger.LogEnabled()) logger.Log("ClientScene.OnObjDestroy netId:" + netId);

            if (_client.World.TryGetIdentity(netId, out var localObject))
            {
                // Freed on this client before the server unspawned it, eg a scene change here freed the scene's objects
                // before the server's destroy messages arrived. Nothing is left to unspawn, and unspawning would touch the
                // freed node (and fail this message, which disconnects the client): just forget it.
                if (!IsInstanceValid(localObject))
                {
                    if (logger.LogEnabled()) logger.Log($"netId {netId} was freed on this client before the server destroyed it");
                    _client.World.RemoveIdentity(netId);
                    return;
                }

                UnSpawn(localObject);
            }
            else if (RemoveWaiting(netId))
            {
                if (logger.LogEnabled()) logger.Log($"netId {netId} was destroyed while it was still waiting for its network parent");
                // objects waiting for it as their parent would otherwise wait forever
                FlushWaitingChildren(netId, "was destroyed while it waited for its own network parent");
            }
            else if (_freedLocally.Remove(netId))
            {
                if (logger.LogEnabled()) logger.Log($"netId {netId} was already freed on this client");
            }
            else if (_asyncInFlight.Contains(netId))
            {
                // its handler frees what it made when it finishes
                if (logger.LogEnabled()) logger.Log($"netId {netId} was destroyed while its async spawn handler was running");
                _destroyedWhileAsync.Add(netId);
                _spawnAfterAsync.Remove(netId);
            }
            else
            {
                logger.LogWarning("Did not find target for destroy message for " + netId);
            }
        }

        internal void OnHostClientSpawn(SpawnMessage msg)
        {
            if (IsStopped($"spawn of netId {msg.NetId}"))
                return;
            if (_client.World.TryGetIdentity(msg.NetId, out var localObject))
            {
                if (msg.IsMainCharacter)
                    InternalAddCharacter(localObject);

                localObject.SetClientValues(this, msg);

                localObject.NotifyAuthority();
                localObject.StartClient();
                CheckForLocalPlayer(localObject);
            }
        }

        /// <summary>
        /// A spawned object was freed on this remote client before the server destroyed it: its scene was unloaded here
        /// (a scene change frees the old scene's objects before, or instead of, their destroy messages), or its network
        /// parent was freed and took it along. Called by the identity's <see cref="NetworkRootWatcher"/> while every node
        /// of the object is still alive, or by the identity's own PREDELETE.
        /// <para>
        /// Runs the stop callbacks (authority, then OnStopClient) like a destroy from the server would, and forgets the
        /// object. Its destroy message, if it still comes, is then ignored quietly.
        /// </para>
        /// </summary>
        internal void OnIdentityFreedLocally(NetworkIdentity identity)
        {
            if (_client == null || _client.IsLocalClient)
                return;

            var netId = identity.NetId;
            if (netId == 0 || !_client.World.TryGetIdentity(netId, out var inWorld) || inWorld != identity)
                return;

            if (logger.LogEnabled()) logger.Log($"{identity} was freed on this client before the server destroyed it: stopping it");

            try
            {
                if (identity.HasAuthority)
                    identity.CallStopAuthority();
                identity.StopClient();
            }
            finally
            {
                // nothing can be sent for it any more
                identity.SyncVarSender?.RemoveDirtyObject(identity);
                _client.World.RemoveIdentity(netId);
                _freedLocally.Add(netId);
            }
        }

        private void CheckForLocalPlayer(NetworkIdentity identity)
        {
            if (identity != null && identity == _client.Player?.Identity)
            {
                // Set isLocalPlayer to true on this NetworkIdentity and trigger OnStartLocalPlayer in all scripts on the same GO
                identity.StartLocalPlayer();

                if (logger.LogEnabled()) logger.Log("ClientScene.OnOwnerMessage - player=" + identity.Name);
            }
        }
    }

    public class SpawnHandler
    {
        public readonly PackedScene Prefab;

        public readonly SpawnHandlerDelegate Handler;
        public readonly SpawnHandlerAsyncDelegate HandlerAsync;

        public UnSpawnDelegate UnspawnHandler { get; private set; }

        public SpawnHandler(PackedScene prefab)
        {
            Prefab = prefab ?? throw new ArgumentNullException(nameof(prefab));
        }

        public SpawnHandler(SpawnHandlerDelegate spawnHandler, UnSpawnDelegate unspawnHandler)
        {
            Handler = spawnHandler ?? throw new ArgumentNullException(nameof(spawnHandler));
            // unspawn is allowed to be null
            UnspawnHandler = unspawnHandler;
        }

        public SpawnHandler(SpawnHandlerAsyncDelegate spawnHandlerAsync, UnSpawnDelegate unspawnHandler)
        {
            HandlerAsync = spawnHandlerAsync ?? throw new ArgumentNullException(nameof(spawnHandlerAsync));
            // unspawn is allowed to be null
            UnspawnHandler = unspawnHandler;
        }

        public void AddUnspawnHandler(UnSpawnDelegate unspawnHandler)
        {
            if (Prefab == null)
            {
                throw new InvalidOperationException("Can only add unspawn handler if prefab is already registered");
            }

            UnspawnHandler = unspawnHandler;
        }

        public bool IsAsyncSpawn()
        {
            return HandlerAsync != null;
        }
    }
}
