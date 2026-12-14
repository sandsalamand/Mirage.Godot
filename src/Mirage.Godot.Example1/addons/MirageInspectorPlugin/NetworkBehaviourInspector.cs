#if TOOLS
using Godot;

namespace Mirage.Editor
{
    /// <summary>
    /// Inspector panel for network nodes: shows the NetworkIdentity that owns the node and its ComponentIndex.
    /// It is the one place an orphan network node (no identity owns it) shows up in the editor.
    /// </summary>
    /// <remarks>
    /// Detection never instantiates the script. The old version called <c>script.New()</c> on every selection, which
    /// leaked a Node each time and ran the class's constructor (including weaver-injected code) in the editor.
    /// <see cref="NetworkIdentity.IsNetworkNode"/> looks the C# type up from the script's resource path instead, so it also
    /// recognises scripts that implement INetworkNode directly (eg a RigidBody2D script), which walking
    /// <c>Script.GetBaseScript()</c> up to NetworkBehaviour can't.
    /// </remarks>
    public partial class NetworkBehaviourInspector : EditorInspectorPlugin
    {
        public override bool _CanHandle(GodotObject @object)
        {
            return @object is Node node && @object is not NetworkIdentity && NetworkIdentity.IsNetworkNode(node);
        }

        public override void _ParseEnd(GodotObject @object)
        {
            if (@object is not Node node)
                return;

            // the same rule as the runtime: the nearest identity whose Root is this node or an ancestor
            var identity = NetworkIdentity.FindFor(node);

            AddCustomControl(Separator());
            AddCustomControl(new Label { Text = "Network Inspector", HorizontalAlignment = HorizontalAlignment.Center });

            var grid = new GridContainer { Columns = 2 };
            AddCustomControl(grid);
            grid.AddChild(new Label { Text = "Network Identity" });

            if (identity != null)
            {
                var button = new Button
                {
                    Text = identity.Name,
                    TooltipText = identity.GetPath(),
                    FocusMode = Control.FocusModeEnum.None,
                    Flat = true,
                };
                button.Pressed += () => EditorInterface.Singleton.InspectObject(identity);
                grid.AddChild(button);

                var index = identity.CollectNetworkNodes().IndexOf(node);
                grid.AddChild(new Label { Text = "Component Index" });
                grid.AddChild(new Label { Text = index >= 0 ? index.ToString() : "not in list" });
            }
            else
            {
                var errorLabel = new Label
                {
                    Text = "None: no ancestor is a NetworkIdentity's Root",
                    AutowrapMode = TextServer.AutowrapMode.WordSmart,
                };
                var theme = EditorInterface.Singleton.GetBaseControl().Theme;
                if (theme.HasColor("error_color", "Editor"))
                    errorLabel.AddThemeColorOverride("font_color", theme.GetColor("error_color", "Editor"));
                grid.AddChild(errorLabel);
            }

            AddCustomControl(Separator());
        }

        private static HSeparator Separator()
        {
            var separator = new HSeparator();
            var sb = new StyleBoxLine { Color = new Color(.3f, .3f, .3f), Thickness = 4 };
            separator.AddThemeConstantOverride("separation", 30);
            separator.AddThemeStyleboxOverride("separator", sb);
            return separator;
        }
    }
}
#endif
