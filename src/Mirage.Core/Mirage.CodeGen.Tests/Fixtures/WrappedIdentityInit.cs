// Wrapped SyncVar initializers, NetworkIdentity only: the field type becomes NetworkIdentitySyncvar (a struct), but the
// constructor still does `stfld NetworkIdentity` / `ldfld` on it.
using Mirage;

namespace WeaverFixtures
{
    public partial class WrappedIdentityInitBehaviour : NetworkBehaviour
    {
        [SyncVar] public NetworkIdentity target = Pick();
        // explicit default: Roslyn still emits the store in Debug builds
        [SyncVar] public NetworkIdentity nulled = null;

        public bool targetWasNullInCtor;

        public WrappedIdentityInitBehaviour()
        {
            targetWasNullInCtor = target == null;
        }

        private static NetworkIdentity Pick() => null;
    }
}
