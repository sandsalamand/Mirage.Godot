// SyncVars of NetworkIdentity / NetworkBehaviour type are stored in wrapper structs
// (NetworkIdentitySyncvar / NetworkBehaviorSyncvar). Field initializers and constructor bodies
// still stored/loaded the original reference type into the struct field.
using Mirage;

namespace WeaverFixtures
{
    public partial class WrappedInitBehaviour : NetworkBehaviour
    {
        [SyncVar] public NetworkIdentity target = Pick();
        [SyncVar] public NetworkBehaviour other = null;
        [SyncVar(hook = nameof(OnSelfChanged))] public WrappedInitBehaviour self = null;
        [SyncVar] public int plain = 5;

        public bool targetWasNullInCtor;

        public WrappedInitBehaviour()
        {
            targetWasNullInCtor = target == null;
            other = null;
        }

        private static NetworkIdentity Pick() => null;
        private void OnSelfChanged(WrappedInitBehaviour oldValue, WrappedInitBehaviour newValue) { }
    }
}
