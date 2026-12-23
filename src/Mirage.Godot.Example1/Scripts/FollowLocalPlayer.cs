using Godot;
using Mirage;

namespace Example1
{
    /// <summary>
    /// Points <see cref="FollowTarget"/> at the first object this client spawns with authority (its player).
    /// <para>
    /// It listens to the client world's onSpawn only while it is in the tree. The world outlives this node (a scene change
    /// frees the node, and the world lasts the whole session), so a handler left on it would run for every later spawn
    /// on a freed node.
    /// </para>
    /// </summary>
    public partial class FollowLocalPlayer : Node
    {
        [Export] private NetworkManager _networkManager;
        [Export] private FollowTarget _followTarget;

        /// <summary>The world whose onSpawn this node listens to. Each client session has its own.</summary>
        private NetworkWorld _world;

        public override void _EnterTree()
        {
            // runs ClientStarted at once if the client has started already
            _networkManager.Client.Started.AddListener(ClientStarted);
        }

        public override void _ExitTree()
        {
            if (IsInstanceValid(_networkManager) && IsInstanceValid(_networkManager.Client))
                _networkManager.Client.Started.RemoveListener(ClientStarted);
            StopListening();
        }

        private void ClientStarted()
        {
            StopListening();
            _world = _networkManager.Client.World;
            _world.onSpawn += World_onSpawn;
        }

        private void StopListening()
        {
            if (_world != null)
                _world.onSpawn -= World_onSpawn;
            _world = null;
        }

        private void World_onSpawn(NetworkIdentity obj)
        {
            // already set, dont need to set again
            if (_followTarget.HasValidTarget())
                return;

            if (obj.HasAuthority)
            {
                var root = obj.Root;
                if (root is Node3D node3D)
                    _followTarget.Target = node3D;
                else
                    GD.PrintErr("Player's Root node was not a Node3D");
            }
        }
    }
}
