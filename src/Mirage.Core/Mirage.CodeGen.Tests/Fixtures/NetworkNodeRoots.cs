// Godot node classes that implement INetworkNode instead of deriving from NetworkBehaviour. The weaver must give the first
// class in each chain its state field, INetworkNodeWithRpc/INetworkNodeWithSyncVar, and stubs for the methods it didn't
// generate, so SyncVars, SyncObjects and both RPC kinds work like on a NetworkBehaviour.
// Hooks only count: these objects are made without running constructors, so field initializers don't run.
using Godot;
using Mirage;
using Mirage.Collections;

namespace WeaverFixtures
{
    /// <summary>RigidBody2D root: SyncVar with hook, SyncList, ServerRpc, ClientRpc, settings resource.</summary>
    public partial class RbRoot : RigidBody2D, INetworkNodeWithSettingsResource
    {
        [Export] public NetworkSyncSettings SyncSettingsResource { get; set; }

        [SyncVar(hook = nameof(OnHealthChanged))] public int Health;

        public readonly SyncList<string> Items = new SyncList<string>();

        public int HealthHookCalls;
        public int Pings;

        private void OnHealthChanged(int oldValue, int newValue) => HealthHookCalls++;

        [ServerRpc] public void CmdPing(int value) { Pings++; RpcPong(value + 1); }
        [ClientRpc] public void RpcPong(int value) { }
    }

    /// <summary>Node2D root of an inheritance chain.</summary>
    public partial class N2DRoot : Node2D, INetworkNode
    {
        [SyncVar] public int BaseValue;

        [ClientRpc] public void RpcBase(int value) { }
    }

    /// <summary>Derived from a root: its generated methods override the root's and call base.</summary>
    public partial class DerivedN2D : N2DRoot
    {
        [SyncVar(hook = nameof(OnDerivedChanged))] public string DerivedValue;

        public int DerivedHookCalls;

        private void OnDerivedChanged(string oldValue, string newValue) => DerivedHookCalls++;

        [ServerRpc] public void CmdDerived(string text) { RpcBase(99); }
    }

    /// <summary>CharacterBody2D root with a SyncVar and a ClientRpc.</summary>
    public partial class CbRoot : CharacterBody2D, INetworkNode
    {
        [SyncVar] public float Speed;

        [ClientRpc] public void RpcCb(int value) { }
    }

    /// <summary>Area2D root with only a SyncObject: no SyncVars and no RPCs, so every interface method is a stub.</summary>
    public partial class AreaRoot : Area2D, INetworkNode
    {
        public readonly SyncDictionary<string, int> Scores = new SyncDictionary<string, int>();
    }

    /// <summary>A root that keeps its own state: the weaver must not add a second one.</summary>
    public partial class HandWrittenRoot : Node2D, INetworkNode
    {
        private NetworkNodeState _state;
        public NetworkNodeState NetworkState => _state ??= new NetworkNodeState();
    }

    /// <summary>Not a Godot node, so never woven: it has no INetworkNodeWithRpc (RPC offsets must still count it).</summary>
    public class PlainNetworkNode : INetworkNode
    {
        private readonly NetworkNodeState _state = new NetworkNodeState();
        public StringName Name => null;
        public NetworkNodeState NetworkState => _state;
    }

    /// <summary>A SyncVar typed as a root that implements INetworkNode is wrapped like a NetworkBehaviour SyncVar.</summary>
    public partial class RootReferenceBehaviour : NetworkBehaviour
    {
        [SyncVar] public RbRoot Target;
    }
}
