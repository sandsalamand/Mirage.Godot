using System;
using System.Text;
using Godot;

namespace Mirage.Messages
{
    [NetworkMessage]
    public struct SpawnMessage
    {
        public uint NetId;
        public bool IsOwner;
        public bool IsMainCharacter;
        public int PrefabHash;
        public int? SceneHash;
        public SpawnValues SpawnValues;
        public ArraySegment<byte> Payload;

        public override string ToString()
        {
            return $"SpawnMessage[NetId:{NetId},PrefabHash:{PrefabHash:X},IsOwner:{IsOwner},{SpawnValues},Payload:{Payload.Count}bytes]";
        }
    }

    /// <summary>
    /// Values the client applies to the spawned object's root. For a prefab they are applied before the root enters the
    /// tree, so _EnterTree, _Ready and physics see them.
    /// <para>
    /// The transform is:
    /// <list type="bullet">
    /// <item>no <see cref="ParentNetId"/>: world space, the root's global transform on the server. The client converts it
    /// into the local space of whatever spawn parent it picks, so the two peers' parents don't have to match.</item>
    /// <item><see cref="ParentNetId"/> set: the local space of the parent identity's root. The client attaches the object
    /// under the node at <see cref="ParentPath"/> below that root (the root itself when it is empty, or when the client's
    /// copy has no such node) and converts the transform into that node's space.</item>
    /// </list>
    /// A top-level root's transform is global on both peers, so the client converts the values to global.
    /// </para>
    /// <para>Each value is optional and costs one bit when it is not sent.</para>
    /// </summary>
    public struct SpawnValues
    {
        public Vector3? Position;
        public Quaternion? Rotation;
        public Vector3? Scale;
        public Vector2? Position2d;
        public float? Rotation2d;
        public Vector2? Scale2d;
        /// <summary>Name of the object's root node (not the NetworkIdentity node). Engine-generated names are not sent.</summary>
        public string Name;
        /// <summary>
        /// The root's visibility (CanvasItem and Node3D roots). Sent apart from <see cref="Processing"/>: a hidden root can
        /// still process. See <see cref="NetworkIdentity.SetNetworkActiveState"/>.
        /// </summary>
        public bool? Visible;
        /// <summary>
        /// The root processes: its ProcessMode is not <see cref="Node.ProcessModeEnum.Disabled"/> (Disabled also takes its
        /// CollisionObjects out of physics). See <see cref="NetworkIdentity.SetNetworkActiveState"/>.
        /// </summary>
        public bool? Processing;
        /// <summary>NetId of the network parent. Only set if the receiving client already has that parent.</summary>
        public uint? ParentNetId;
        /// <summary>Path from the parent identity's root to the node to attach under. Empty means the parent root itself. The transform stays relative to the parent root.</summary>
        public string ParentPath;

        [ThreadStatic]
        private static StringBuilder builder;

        public override string ToString()
        {
            if (builder == null)
                builder = new StringBuilder();
            else
                builder.Clear();

            builder.Append("SpawnValues(");
            var first = true;

            if (Position.HasValue)
                Append(ref first, $"Position={Position.Value}");

            if (Rotation.HasValue)
                Append(ref first, $"Rotation={Rotation.Value}");

            if (Scale.HasValue)
                Append(ref first, $"Scale={Scale.Value}");

            if (Position2d.HasValue)
                Append(ref first, $"Position2d={Position2d.Value}");

            if (Rotation2d.HasValue)
                Append(ref first, $"Rotation2d={Rotation2d.Value}");

            if (Scale2d.HasValue)
                Append(ref first, $"Scale2d={Scale2d.Value}");

            if (!string.IsNullOrEmpty(Name))
                Append(ref first, $"Name={Name}");

            if (Visible.HasValue)
                Append(ref first, $"Visible={Visible.Value}");

            if (Processing.HasValue)
                Append(ref first, $"Processing={Processing.Value}");

            if (ParentNetId.HasValue)
                Append(ref first, $"ParentNetId={ParentNetId.Value}");

            if (!string.IsNullOrEmpty(ParentPath))
                Append(ref first, $"ParentPath={ParentPath}");

            builder.Append(")");
            return builder.ToString();
        }

        private static void Append(ref bool first, string value)
        {
            if (!first) builder.Append(", ");
            first = false;
            builder.Append(value);
        }
    }
}
