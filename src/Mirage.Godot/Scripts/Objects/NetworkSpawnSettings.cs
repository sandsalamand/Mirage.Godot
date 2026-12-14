namespace Mirage
{
    /// <summary>
    /// Spawn Settings for <see cref="NetworkIdentity"/>
    /// </summary>
    [System.Serializable]
    public struct NetworkSpawnSettings
    {
        public bool SendPosition;
        public bool SendRotation;
        /// <summary>
        /// Off by default: Godot physics bodies don't support scaling, and 2D flips are usually done on a child.
        /// When scale isn't sent, the client keeps the prefab's scale.
        /// </summary>
        public bool SendScale;
        public bool SendName;
        public SyncActiveOption SendActive;
        /// <summary>How the server picks the network parent it sends. See <see cref="SpawnParentingMode"/>.</summary>
        public SpawnParentingMode SendParent;

        public NetworkSpawnSettings(bool sendPosition, bool sendRotation, bool sendName, SyncActiveOption sendActive) : this()
        {
            SendPosition = sendPosition;
            SendRotation = sendRotation;
            SendName = sendName;
            SendActive = sendActive;
        }

        public NetworkSpawnSettings(bool sendPosition, bool sendRotation, bool sendScale, bool sendName, SyncActiveOption sendActive, SpawnParentingMode sendParent) : this()
        {
            SendPosition = sendPosition;
            SendRotation = sendRotation;
            SendScale = sendScale;
            SendName = sendName;
            SendActive = sendActive;
            SendParent = sendParent;
        }

        public NetworkSpawnSettings(bool sendPosition, bool sendRotation) : this()
        {
            SendPosition = sendPosition;
            SendRotation = sendRotation;
        }

        public static NetworkSpawnSettings Default => new NetworkSpawnSettings(
            sendPosition: true,
            sendRotation: true,
            sendScale: false,
            sendName: false,
            sendActive: SyncActiveOption.ForceEnable,
            sendParent: SpawnParentingMode.Auto);
    }


    public enum SyncActiveOption
    {
        /// <summary>
        /// Do nothing - leave the object in its current state. A scene object that a remote client deactivated until it
        /// spawned gets back the visibility and ProcessMode the scene gave it.
        /// </summary>
        DoNothing,

        /// <summary>
        /// Synchronize the active state of the object with the server's state: the root's visibility (CanvasItem and Node3D
        /// roots) and whether it processes (ProcessMode not Disabled), each as the server has it. A root that is hidden but
        /// processing on the server is hidden but processing on the client.
        /// </summary>
        SyncWithServer,

        /// <summary>
        /// Force-enable the object, even if the server's version is disabled: visible and processing on the client, also a
        /// root that is hidden on the server or in the scene. The server's own object is not changed.
        /// </summary>
        ForceEnable,
    }

    /// <summary>
    /// How the server decides whether a spawned object has a network parent.
    /// </summary>
    public enum SpawnParentingMode
    {
        /// <summary>
        /// <see cref="NetworkIdentity.NetworkParent"/> if set, otherwise the nearest ancestor of Root that is the Root of a
        /// spawned object. The default (it is 0, so a settings struct made with any constructor gets it).
        /// </summary>
        Auto = 0,

        /// <summary>
        /// No network parent. The client puts the object under its spawn parent at the server's global transform.
        /// </summary>
        None = 1,

        /// <summary>
        /// Only <see cref="NetworkIdentity.NetworkParent"/>.
        /// </summary>
        Manual = 2,
    }
}
