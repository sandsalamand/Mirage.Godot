using Godot;
using Mirage;
using Mirage.Logging;

namespace Example1
{
    public partial class NetworkTransform3D : NetworkBehaviour
    {
        private static readonly ILogger logger = LogFactory.GetLogger<NetworkTransform3D>();

        [Export] private Node3D _target;
        private Vector3 _previousPos;
        private Quaternion _previousRot;
        private Vector3 _targetPos;
        private Quaternion _targetRot;
        /// <summary>
        /// True once an update has arrived. Until then the object stays where its spawn message put it: applying the
        /// default target would snap it to the origin until its owner first moves.
        /// </summary>
        private bool _hasTarget;

        public override void _Process(double delta)
        {
            if (!Identity.IsSpawned)
                return;

            if ((this.IsServer() && Identity.OwnerPlayer == null) || this.HasAuthority())
            {
                if (logger.LogEnabled()) logger.Log($"CheckChanged: {Identity.NetId}");
                CheckChanged();
            }
            else
            {
                if (logger.LogEnabled()) logger.Log($"MoveTowards: {Identity.NetId}");
                MoveTowards();
            }
        }

        private void CheckChanged()
        {
            var currentPos = _target.Position;
            var currentRot = _target.Quaternion;

            if (currentPos.DistanceTo(_previousPos) > 0.01f
                || currentRot.AngleTo(_previousRot) > 0.01f
                )
            {
                if (this.IsServer())
                {
                    SendUpdate(currentPos, currentRot);
                }
                else
                {
                    SendUpdateRelayed(currentPos, currentRot);
                }
                _previousPos = currentPos;
                _previousRot = currentRot;
            }
        }

        [ServerRpc]
        private void SendUpdateRelayed(Vector3 pos, Quaternion rot)
        {
            if (logger.LogEnabled()) logger.Log($"RPC ToServer: {Identity.NetId}, {pos} {rot}");
            _targetPos = pos;
            _targetRot = rot;
            _hasTarget = true;
            SendUpdate(pos, rot);
        }
        [ClientRpc]
        private void SendUpdate(Vector3 pos, Quaternion rot)
        {
            if (logger.LogEnabled()) logger.Log($"RPC ToClient: {Identity.NetId}, {pos} {rot}");
            _targetPos = pos;
            _targetRot = rot;
            _hasTarget = true;
        }

        private void MoveTowards()
        {
            if (!_hasTarget)
                return;

            if (logger.LogEnabled()) logger.Log($"MoveTowards: {Identity.NetId}, from[{_target.Position},{_target.Quaternion}] to[{_targetPos},{_targetRot}]");
            _target.Position = _targetPos;
            _target.Quaternion = _targetRot;
        }
    }
}
