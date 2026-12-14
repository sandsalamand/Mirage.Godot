using System;
using System.Linq;
using Mirage.CodeGen;
using Mirage.RemoteCalls;
using Mirage.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using PropertyAttributes = Mono.Cecil.PropertyAttributes;

namespace Mirage.Weaver
{
    /// <summary>
    /// Turns the first class in a hierarchy that implements <see cref="INetworkNode"/> without deriving from
    /// <see cref="NetworkBehaviour"/> (eg <c>partial class Player : RigidBody2D, INetworkNode</c>) into a full network node.
    /// It adds what NetworkBehaviour would otherwise give it as a base class:
    /// <list type="bullet">
    /// <item>a private <see cref="NetworkNodeState"/> field and an explicit <c>INetworkNode.NetworkState</c> implementation
    /// that creates the state on first use, so it works from any constructor and from field initializers</item>
    /// <item><see cref="INetworkNodeWithRpc"/> and <see cref="INetworkNodeWithSyncVar"/> in the type's interface list</item>
    /// <item>public virtual stubs for the interface methods that <see cref="NetworkBehaviourProcessor"/> did not generate
    /// (no RPCs, no SyncVars), so derived classes override them and call base, exactly like with NetworkBehaviour</item>
    /// </list>
    /// <para>
    /// <c>Identity</c>, <c>ComponentIndex</c> and <c>SyncObjects</c> come from default interface members, which read the state.
    /// </para>
    /// </summary>
    internal class NetworkNodeRootProcessor
    {
        public const string StateFieldName = "<Mirage>NetworkState";
        private const string ExplicitStateProperty = "Mirage.INetworkNode.NetworkState";

        private readonly TypeDefinition td;
        private readonly ModuleDefinition module;
        private readonly IWeaverLogger logger;

        public NetworkNodeRootProcessor(TypeDefinition td, IWeaverLogger logger)
        {
            this.td = td;
            module = td.Module;
            this.logger = logger;
        }

        /// <summary>
        /// True if <paramref name="type"/> implements INetworkNode but its base class does not, and it isn't a NetworkBehaviour.
        /// </summary>
        public static bool IsInterfaceRoot(TypeDefinition type)
        {
            if (type.Is<NetworkBehaviour>() || !type.Implements<INetworkNode>())
                return false;

            var baseType = type.BaseType;
            if (baseType == null || baseType.Is<NetworkBehaviour>())
                return false;

            var baseDef = baseType.TryResolve();
            return baseDef == null || !baseDef.Implements<INetworkNode>();
        }

        public void Process()
        {
            Weaver.DebugLog(td, "NetworkNodeRootProcessor");

            if (td.HasGenericParameters)
            {
                logger.Error($"{td.Name} is a generic class that implements INetworkNode. Generic network node roots are not supported; derive a non-generic class from a NetworkBehaviour, or move INetworkNode to a non-generic class.", td);
                return;
            }

            AddInterface(module.ImportReference<INetworkNodeWithRpc>());
            AddInterface(module.ImportReference<INetworkNodeWithSyncVar>());

            AddStateIfMissing();

            AddStubIfMissing(nameof(INetworkNodeWithRpc.GetRpcCount), typeof(int), m => { }, w =>
            {
                w.Emit(OpCodes.Ldc_I4_0);
                w.Emit(OpCodes.Ret);
            });
            AddStubIfMissing(nameof(INetworkNodeWithRpc.RegisterRpc), typeof(void), m => m.AddParam<RemoteCallCollection>("collection"), w =>
            {
                w.Emit(OpCodes.Ret);
            });
            AddStubIfMissing(nameof(INetworkNodeWithSyncVar.SerializeSyncVars), typeof(bool), m =>
            {
                m.AddParam<NetworkWriter>("writer");
                m.AddParam<bool>("initialize");
            }, w =>
            {
                w.Emit(OpCodes.Ldc_I4_0);
                w.Emit(OpCodes.Ret);
            });
            AddStubIfMissing(nameof(INetworkNodeWithSyncVar.DeserializeSyncVars), typeof(void), m =>
            {
                m.AddParam<NetworkReader>("reader");
                m.AddParam<bool>("initialState");
            }, w =>
            {
                w.Emit(OpCodes.Ret);
            });
        }

        private void AddInterface(TypeReference iface)
        {
            if (td.Interfaces.Any(i => i.InterfaceType.FullName == iface.FullName))
                return;

            td.Interfaces.Add(new InterfaceImplementation(iface));
        }

        private void AddStateIfMissing()
        {
            // the class implements the state itself
            if (td.Properties.Any(p => p.Name == nameof(INetworkNode.NetworkState) || p.Name == ExplicitStateProperty))
                return;

            var stateType = module.ImportReference<NetworkNodeState>();
            var stateCtor = module.ImportReference(() => new NetworkNodeState());
            var interfaceGetter = module.ImportReference((INetworkNode n) => n.NetworkState);

            // private NetworkNodeState <Mirage>NetworkState;
            var field = new FieldDefinition(StateFieldName, FieldAttributes.Private, stateType);
            td.Fields.Add(field);

            // NetworkNodeState INetworkNode.NetworkState => <Mirage>NetworkState ??= new NetworkNodeState();
            var getter = new MethodDefinition("Mirage.INetworkNode.get_NetworkState",
                MethodAttributes.Private | MethodAttributes.Final | MethodAttributes.Virtual | MethodAttributes.NewSlot |
                MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                stateType);
            getter.Overrides.Add(interfaceGetter);
            td.Methods.Add(getter);

            var w = getter.Body.GetILProcessor();
            var load = w.Create(OpCodes.Ldarg_0);
            w.Append(w.Create(OpCodes.Ldarg_0));
            w.Append(w.Create(OpCodes.Ldfld, field));
            w.Append(w.Create(OpCodes.Brtrue, load));
            w.Append(w.Create(OpCodes.Ldarg_0));
            w.Append(w.Create(OpCodes.Newobj, stateCtor));
            w.Append(w.Create(OpCodes.Stfld, field));
            w.Append(load);
            w.Append(w.Create(OpCodes.Ldfld, field));
            w.Append(w.Create(OpCodes.Ret));

            var property = new PropertyDefinition(ExplicitStateProperty, PropertyAttributes.None, stateType)
            {
                GetMethod = getter,
            };
            td.Properties.Add(property);
        }

        private void AddStubIfMissing(string name, Type returnType, Action<MethodDefinition> addParams, Action<ILProcessor> body)
        {
            if (td.GetMethod(name) != null)
                return;

            // the shape NetworkBehaviour's virtual methods have, so derived classes override them and call base
            var method = td.AddMethod(name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig,
                returnType);
            addParams(method);
            body(method.Body.GetILProcessor());
        }
    }
}
