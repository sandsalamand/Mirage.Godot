using Godot;

namespace Mirage
{
    /// <summary>
    /// Inspector-editable sync settings for network nodes that don't derive from <see cref="NetworkBehaviour"/>, used
    /// through <see cref="INetworkNodeWithSettingsResource"/>. One resource can be shared by many nodes, for example a
    /// "PlayerInput.tres" preset, or be an inline sub-resource.
    /// </summary>
    [GlobalClass, Tool]
    public partial class NetworkSyncSettings : Resource
    {
        [Export(PropertyHint.Flags)] public SyncFrom From = SyncSettings.Default.From;
        [Export(PropertyHint.Flags)] public SyncTo To = SyncSettings.Default.To;
        [Export(PropertyHint.Flags)] public SyncTiming Timing = SyncSettings.Default.Timing;
        [Export] public float Interval = SyncSettings.Default.Interval;

        public SyncSettings Value => new SyncSettings(From, To, Timing, Interval);
    }
}
