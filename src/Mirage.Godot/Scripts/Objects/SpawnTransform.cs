using Godot;
using Mirage.Logging;
using Mirage.Messages;

namespace Mirage
{
    /// <summary>
    /// Moves spawn transforms between the server's tree and the client's tree.
    /// <para>
    /// The client-side helpers work on a root that is not in the tree yet, so the values are applied before
    /// <c>AddChild</c>, and <c>_EnterTree</c>, <c>_Ready</c> and physics registration see the final transform.
    /// </para>
    /// <para>
    /// They never set <c>Global*</c> on a node outside the tree (checked in Godot 4.5.1):
    /// <list type="bullet">
    /// <item>Node2D: <c>GlobalPosition</c> outside the tree is relative to the top of the detached subtree, so on a fresh
    /// instance it just sets <c>Position</c>. That is only right if the future parent sits at the origin.</item>
    /// <item>Node3D: reading <c>GlobalTransform</c> outside the tree logs an error and returns identity, and setting
    /// <c>GlobalPosition</c> on a child of a detached parent gives the wrong local value.</item>
    /// </list>
    /// Instead they compute the local transform from the future parent's global transform and set that.
    /// </para>
    /// </summary>
    public static class SpawnTransform
    {
        private static readonly ILogger logger = LogFactory.GetLogger(typeof(SpawnTransform));

        /// <summary>
        /// The frame a 2D child of <paramref name="parent"/> is expressed in: the parent's global transform, or identity
        /// when the parent is not a CanvasItem (a plain Node breaks the 2D transform chain) or the child is top-level.
        /// </summary>
        public static Transform2D ParentFrame2D(Node parent, Node2D child = null)
        {
            if (child != null && child.TopLevel)
                return Transform2D.Identity;
            return parent is CanvasItem canvasItem ? canvasItem.GetGlobalTransform() : Transform2D.Identity;
        }

        /// <summary>
        /// The frame a 3D child of <paramref name="parent"/> is expressed in: the parent's global transform, or identity
        /// when the parent is not a Node3D or the child is top-level.
        /// </summary>
        public static Transform3D ParentFrame3D(Node parent, Node3D child = null)
        {
            if (child != null && child.TopLevel)
                return Transform3D.Identity;
            if (parent is not Node3D node3d)
                return Transform3D.Identity;
            if (!node3d.IsInsideTree())
            {
                logger.LogWarning($"'{node3d.Name}' is not inside the tree, so its global transform is unknown. Using its local transform.");
                return node3d.Transform;
            }
            return node3d.GlobalTransform;
        }

        /// <summary>
        /// Server side: writes <paramref name="root"/>'s transform into <paramref name="values"/>.
        /// </summary>
        /// <param name="frame">
        /// The node the values are relative to: the network parent's root (the client may attach the object under a node
        /// below it, <see cref="SpawnValues.ParentPath"/>), or null for world space.
        /// </param>
        internal static void Capture(Node root, Node frame, NetworkSpawnSettings settings, ref SpawnValues values)
        {
            if (!settings.SendPosition && !settings.SendRotation && !settings.SendScale)
                return;

            if (root is Node2D node2d)
            {
                Transform2D transform;
                if (frame != null && node2d.GetParent() == frame && !node2d.TopLevel)
                {
                    // exact, no round trip through the global transform
                    transform = node2d.Transform;
                }
                else
                {
                    if (!node2d.IsInsideTree())
                        logger.LogWarning($"Spawning '{node2d.Name}' while it is outside the tree. Its global transform is relative to its detached parent.");
                    var global = node2d.GlobalTransform;
                    transform = frame != null ? ParentFrame2D(frame).AffineInverse() * global : global;
                }

                if (settings.SendPosition) values.Position2d = transform.Origin;
                if (settings.SendRotation) values.Rotation2d = transform.Rotation;
                if (settings.SendScale) values.Scale2d = transform.Scale;
            }
            else if (root is Node3D node3d)
            {
                Transform3D transform;
                if (frame != null && node3d.GetParent() == frame && !node3d.TopLevel)
                {
                    transform = node3d.Transform;
                }
                else if (!node3d.IsInsideTree())
                {
                    logger.LogWarning($"Spawning '{node3d.Name}' while it is outside the tree. Sending its local transform.");
                    transform = node3d.Transform;
                }
                else
                {
                    var global = node3d.GlobalTransform;
                    transform = frame != null ? ParentFrame3D(frame).AffineInverse() * global : global;
                }

                if (settings.SendPosition) values.Position = transform.Origin;
                if (settings.SendRotation) values.Rotation = transform.Basis.GetRotationQuaternion();
                if (settings.SendScale) values.Scale = transform.Basis.Scale;
            }
        }

        /// <summary>
        /// Client side: sets <paramref name="root"/>'s local transform so that it ends up where <paramref name="values"/>
        /// says. Works whether or not the root is inside the tree yet (<paramref name="parent"/> and
        /// <paramref name="valuesFrame"/> must be). Components that were not sent keep the root's current values, expressed
        /// in the same space. A top-level root's transform is global, whatever its parent.
        /// </summary>
        /// <param name="parent">The node the root is, or will be, a child of.</param>
        /// <param name="valuesFrame">
        /// The node the values are relative to: the network parent's root (which is <paramref name="parent"/>, or an ancestor
        /// of it when the server sent a <see cref="SpawnValues.ParentPath"/>), or null when the values are in world space.
        /// </param>
        public static void Apply(Node root, in SpawnValues values, Node parent, Node valuesFrame)
        {
            if (root is Node2D node2d)
            {
                if (!values.Position2d.HasValue && !values.Rotation2d.HasValue && !values.Scale2d.HasValue)
                    return;

                // already in the root's own space: exact, no round trip through global transforms
                var exact = valuesFrame != null && valuesFrame == parent && !node2d.TopLevel;
                // the space the root's Transform is in (identity when top-level), and the space the values are in
                var nodeFrame = exact ? Transform2D.Identity : ParentFrame2D(parent, node2d);
                var valueFrame = exact || valuesFrame == null ? Transform2D.Identity : ParentFrame2D(valuesFrame);
                // the root's current transform in the values' space, for the components that were not sent
                var current = exact ? node2d.Transform : valueFrame.AffineInverse() * nodeFrame * node2d.Transform;
                var wanted = new Transform2D(
                    values.Rotation2d ?? current.Rotation,
                    values.Scale2d ?? current.Scale,
                    current.Skew,
                    values.Position2d ?? current.Origin);

                node2d.Transform = exact ? wanted : nodeFrame.AffineInverse() * valueFrame * wanted;
            }
            else if (root is Node3D node3d)
            {
                if (!values.Position.HasValue && !values.Rotation.HasValue && !values.Scale.HasValue)
                    return;

                var exact = valuesFrame != null && valuesFrame == parent && !node3d.TopLevel;
                var nodeFrame = exact ? Transform3D.Identity : ParentFrame3D(parent, node3d);
                var valueFrame = exact || valuesFrame == null ? Transform3D.Identity : ParentFrame3D(valuesFrame);
                var current = exact ? node3d.Transform : valueFrame.AffineInverse() * nodeFrame * node3d.Transform;
                var rotation = values.Rotation ?? current.Basis.GetRotationQuaternion();
                var scale = values.Scale ?? current.Basis.Scale;
                var wanted = new Transform3D(new Basis(rotation) * Basis.FromScale(scale), values.Position ?? current.Origin);

                node3d.Transform = exact ? wanted : nodeFrame.AffineInverse() * valueFrame * wanted;
            }
        }

        /// <summary>
        /// Active means visible (for CanvasItem and Node3D roots) and not <see cref="Node.ProcessModeEnum.Disabled"/>.
        /// <para>The spawn message sends the two separately (<see cref="SpawnValues.Visible"/>, <see cref="SpawnValues.Processing"/>).</para>
        /// </summary>
        public static bool IsActive(Node root) => root.ProcessMode != Node.ProcessModeEnum.Disabled && IsVisible(root);

        /// <summary>The root's own Visible for CanvasItem and Node3D roots; true for any other node, which has no visibility.</summary>
        public static bool IsVisible(Node root)
        {
            return root switch
            {
                CanvasItem canvasItem => canvasItem.Visible,
                Node3D node3d => node3d.Visible,
                _ => true,
            };
        }

        /// <summary>True for roots that have a visibility (CanvasItem and Node3D).</summary>
        public static bool HasVisibility(Node root) => root is CanvasItem || root is Node3D;

        internal static void SetVisible(Node root, bool visible)
        {
            if (root is CanvasItem canvasItem)
                canvasItem.Visible = visible;
            else if (root is Node3D node3d)
                node3d.Visible = visible;
        }
    }
}
