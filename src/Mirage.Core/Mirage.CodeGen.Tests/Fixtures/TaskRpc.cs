// RPCs returning Task<T>. Before the fix the weaver crashed with a NullReferenceException
// in RegisterRpc.CreateGenericRequestDelegate.
using System.Threading.Tasks;
using Mirage;

namespace WeaverFixtures
{
    public partial class TaskRpcBehaviour : NetworkBehaviour
    {
        [ServerRpc] public Task<int> AskServer(int x) { return Task.FromResult(x + 1); }
        [ClientRpc(target = RpcTarget.Owner)] public Task<string> AskOwner() { return Task.FromResult("owner"); }
    }
}
