// Sanity fixture: ordinary SyncVar + RPCs. Must weave cleanly and every method must JIT.
using Mirage;

namespace WeaverFixtures
{
    public partial class PlainBehaviour : NetworkBehaviour
    {
        [SyncVar(hook = nameof(OnHealthChanged))] public int health;

        private void OnHealthChanged(int oldValue, int newValue) { }

        [ServerRpc] public void CmdDoThing(int x) { health = x; }
        [ClientRpc] public void RpcDoThing(int x) { }
    }
}
