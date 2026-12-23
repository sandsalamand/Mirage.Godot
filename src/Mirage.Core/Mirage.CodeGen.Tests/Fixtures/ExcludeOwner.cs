// [ClientRpc(excludeOwner = true)] must not run locally on a host that owns the object.
using Mirage;

namespace WeaverFixtures
{
    public partial class ExcludeOwnerBehaviour : NetworkBehaviour
    {
        [ClientRpc(excludeOwner = true)] public void RpcExcludeOwner(int x) { }
        [ClientRpc] public void RpcObservers(int x) { }
    }
}
