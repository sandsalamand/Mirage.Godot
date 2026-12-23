// FindAllClasses only looked one level into nested types.
using Mirage;

namespace WeaverFixtures
{
    public partial class Outer : Godot.Node
    {
        public partial class Middle : Godot.Node
        {
            public partial class DeepBehaviour : NetworkBehaviour
            {
                [SyncVar] public int deepValue;
                [ServerRpc] public void CmdDeep(int x) { deepValue = x; }
            }
        }

        public partial class ShallowBehaviour : NetworkBehaviour
        {
            [SyncVar] public int shallowValue;
        }
    }
}
