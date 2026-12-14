using Godot;

namespace Mirage
{
    /// <summary>
    /// Spawn a prefab at a global transform under any parent. The local transform is computed and set before AddChild,
    /// so _EnterTree, _Ready and physics registration see the final position on the server too.
    /// </summary>
    public static class ServerSpawnExtensions
    {
        public static NetworkIdentity Spawn2D(this ServerObjectManager manager, PackedScene prefab, Node parent, Transform2D globalTransform, NetworkPlayer owner = null)
        {
            return manager.Spawn(prefab, parent, clone =>
            {
                if (clone is Node2D node2d)
                    node2d.Transform = SpawnTransform.ParentFrame2D(parent, node2d).AffineInverse() * globalTransform;
            }, owner);
        }

        public static NetworkIdentity Spawn2D(this ServerObjectManager manager, PackedScene prefab, Node parent, Vector2 globalPosition, NetworkPlayer owner = null)
        {
            return manager.Spawn(prefab, parent, clone =>
            {
                if (clone is Node2D node2d)
                    node2d.Position = SpawnTransform.ParentFrame2D(parent, node2d).AffineInverse() * globalPosition;
            }, owner);
        }

        public static NetworkIdentity Spawn3D(this ServerObjectManager manager, PackedScene prefab, Node parent, Transform3D globalTransform, NetworkPlayer owner = null)
        {
            return manager.Spawn(prefab, parent, clone =>
            {
                if (clone is Node3D node3d)
                    node3d.Transform = SpawnTransform.ParentFrame3D(parent, node3d).AffineInverse() * globalTransform;
            }, owner);
        }
    }
}
