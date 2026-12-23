// Guard attributes with the default error=true need MethodInvocationException(string),
// one of several MethodInvocationException constructor overloads.
using Mirage;

namespace WeaverFixtures
{
    public partial class GuardBehaviour : NetworkBehaviour
    {
        public int Calls;

        [Server] public void ServerOnly() { Calls++; }
        [Client] public void ClientOnly() { Calls++; }
        [HasAuthority] public void AuthorityOnly() { Calls++; }
        [MainCharacter] public void MainCharacterOnly() { Calls++; }
        [NetworkMethod(NetworkFlags.Server | NetworkFlags.Client)] public void ActiveOnly() { Calls++; }

        // error=false path: early return with default value / out param
        [Server(error = false)] public int ServerOnlyNoThrow() { Calls++; return 5; }
        [Server(error = false)] public void ServerOnlyOut(out int x) { Calls++; x = 5; }
    }
}
