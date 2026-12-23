// Guard attributes on static methods: there is no `this` to check.
// Before the fix the weaver emitted `ldarg.0` anyway (invalid IL with no params,
// or the first argument passed as the INetworkNode with params).
using Mirage;

namespace WeaverFixtures
{
    public partial class StaticGuardBehaviour : NetworkBehaviour
    {
#if STATIC_NO_PARAMS
        [Server(error = false)] public static void StaticServerOnly() { }
#endif
#if STATIC_WITH_PARAM
        [Client(error = false)] public static int StaticClientOnly(int value) { return value; }
#endif
    }
}
