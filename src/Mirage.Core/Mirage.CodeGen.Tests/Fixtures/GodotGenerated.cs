// Godot's source generators emit SetGodotClassPropertyValue / GetGodotClassPropertyValue /
// SaveGodotObjectData / RestoreGodotObjectData that touch every Variant-compatible field,
// including SyncVar backing fields.
using Godot;
using Mirage;

namespace WeaverFixtures
{
    public partial class ExportedSyncVarBehaviour : NetworkBehaviour
    {
        [Export, SyncVar(hook = nameof(OnSpeedChanged))] public float speed = 1f;
        [SyncVar] public int notExported;
        [Export, SyncVar] public NetworkIdentity target;
        [Export, SyncVar] public ExportedSyncVarBehaviour peer;

        public int HookCalls;
        private void OnSpeedChanged(float oldValue, float newValue) { HookCalls++; }
    }
}
