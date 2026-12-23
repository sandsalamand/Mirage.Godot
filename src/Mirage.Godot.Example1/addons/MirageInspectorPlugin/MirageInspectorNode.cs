#if TOOLS
using Godot;

namespace Mirage.Editor
{
    /// <summary>
    /// Adds a "Network Inspector" panel to network nodes, showing which NetworkIdentity owns them and at what index.
    /// <para>
    /// NetworkIdentity needs no panel: it shows its resolved network nodes in its own read-only "Network Nodes"
    /// property and reports problems as configuration warnings (NetworkIdentity is [Tool]).
    /// </para>
    /// </summary>
    [Tool]
    public partial class MirageInspectorNode : EditorPlugin
    {
        private NetworkBehaviourInspector _behaviourInspector;

        public override void _EnterTree()
        {
            _behaviourInspector = new NetworkBehaviourInspector();
            AddInspectorPlugin(_behaviourInspector);
        }

        public override void _ExitTree()
        {
            RemoveInspectorPlugin(_behaviourInspector);
        }
    }
}
#endif
