using Godot;

namespace Mirage
{
    /// <summary>
    /// Unspawns a spawned object when its <see cref="NetworkIdentity.Root"/> is freed, while every node of the object is
    /// still alive. The identity adds it at spawn, on the server and on a remote client, as an internal child of Root, and
    /// NetworkReset removes it. On the server the object is destroyed for every client; on a remote client (whose copy was
    /// freed by its own scene change, or with its network parent) it is stopped and forgotten, so OnStopClient runs there too.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When a node is freed (QueueFree, Free, a freed ancestor, or a scene change, which in Godot 4.5 takes the old scene
    /// out of the tree at once and frees it a frame later), Godot first removes it from its parent and then frees its
    /// children, the most recently added first. In the leaf layout (<c>Player/[NetworkIdentity, NetworkTransform2D, ...]</c>)
    /// the identity's own NOTIFICATION_PREDELETE comes after every node added after it was freed, so their OnStopServer and
    /// OnStopClient handlers ran on disposed objects. This node is added after the object's own nodes, so it is freed
    /// first, and its PREDELETE runs while they are all alive.
    /// </para>
    /// <para>
    /// By then the nodes are out of the tree (GetTree() is null), but nothing is busy: a handler can still move a node out
    /// of the object or add one to the old parent. ServerObjectManager.Destroy unspawns inside the tree.
    /// A Reparent or RemoveChild frees nothing, so it doesn't unspawn.
    /// </para>
    /// <para>
    /// The identity keeps it the last child added to Root (a node added after it would be freed first), and puts a new
    /// one in its place when only the watcher is freed. A freed watcher whose Root is out of the tree with no parent can't
    /// tell on its own whether Root is being freed or was only taken out of the tree: the identity adds an unconfirmed
    /// watcher in its place, which Godot frees next if Root is being freed, and which unspawns the object then.
    /// </para>
    /// <para>Internal: GetChildren(), GetChildCount() and node searches don't see it, and it is never saved.</para>
    /// </remarks>
    public sealed partial class NetworkRootWatcher : Node
    {
        private NetworkIdentity _identity;

        /// <summary>
        /// True for a watcher that took the place of one freed while Root was out of the tree with no parent, until the next
        /// deferred calls run. Freed before that, it was freed along with Root (see
        /// <see cref="NetworkIdentity.OnRootWatcherFreed"/>).
        /// </summary>
        internal bool Unconfirmed { get; private set; }

        internal void Watch(NetworkIdentity identity) => _identity = identity;

        internal void MarkUnconfirmed()
        {
            Unconfirmed = true;
            // a local, so the deferred call doesn't belong to this node, which may be freed by then
            var self = this;
            Callable.From(() =>
            {
                if (IsInstanceValid(self))
                    self.Unconfirmed = false;
            }).CallDeferred();
        }

        /// <summary>The identity unspawned: freeing this node must not unspawn it again.</summary>
        internal void Disarm() => _identity = null;

        public override void _Notification(int what)
        {
            if (what != NotificationPredelete)
                return;

            var identity = _identity;
            _identity = null;
            if (identity != null && IsInstanceValid(identity))
                identity.OnRootWatcherFreed(this);
        }
    }
}
