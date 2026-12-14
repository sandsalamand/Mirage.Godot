using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using Mirage.Serialization;
using Xunit;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// Unspawn and per-frame sync paths of the runtime (the built Mirage.Godot.dll, not a fixture), run without the Godot
    /// engine. Objects are made with GetUninitializedObject and their fields filled by reflection; nothing here may call a
    /// native Godot method (that crashes the test host). GodotObject.IsInstanceValid is false for these objects, which is
    /// how the runtime sees a freed node.
    /// </summary>
    public class RuntimeLifecycleTests
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        /// <summary>
        /// A SyncVar changes and the object is unspawned in the same frame (DestroyObject runs NetworkReset, which clears
        /// World): the next SyncVarSender.Update must drop the object. It threw NullReferenceException from
        /// ClearShouldSync every frame, which in NetworkServer.UpdateSent also skipped the peer's flush.
        /// </summary>
        [Fact]
        public void SyncVarSender_DropsAnObjectUnspawnedInTheSameFrame()
        {
            var identity = NewSpawnedIdentity(out var sender);
            sender.AddDirtyObject(identity);

            Invoke(identity, "NetworkReset");
            Assert.Null(identity.World);

            for (var frame = 0; frame < 3; frame++)
                Invoke(sender, "Update");
            Assert.Empty((HashSet<NetworkIdentity>)Get(sender, "_dirtyObjects"));
        }

        /// <summary>
        /// An INetworkNode from an assembly the weaver doesn't process (this test assembly) uses the interface's default
        /// NetworkState: no state, instead of an exception at spawn. Its identity is looked up from the tree.
        /// </summary>
        [Fact]
        public void UnwovenNode_HasNoNetworkState()
        {
            var node = (INetworkNode)Uninitialized<UnwovenNode>();
            Assert.Null(node.NetworkState);
            // not in a tree (and no native object): no identity, and no exception from the state lookup
            Assert.False(NetworkNodeState.TryGetIdentity(node, out var identity));
            Assert.Null(identity);
        }

        /// <summary>
        /// NetworkReset with a node in the frozen list that has no state (unwoven) and one whose state throws: the reset
        /// still runs to the end. It stopped at the first such node after World and SyncVarSender were already cleared,
        /// leaving the node list frozen and the observers and events as they were.
        /// </summary>
        [Fact]
        public void NetworkReset_RunsToTheEnd_WithStatelessAndFailingNodes()
        {
            var identity = NewSpawnedIdentity(out var sender);
            var woven = new PlainStateNode();
            var nodes = new INetworkNode[] { woven, new PlainUnwovenNode(), new ThrowingStateNode() };
            woven.State.GetType().GetMethod("Assign", All).Invoke(woven.State, new object[] { identity, 0 });
            Set(identity, "_networkBehavioursCache", nodes);
            InvokeEvent(identity, "_onStopServer");
            Assert.True(EventInvoked(identity, "_onStopServer"));

            Invoke(identity, "NetworkReset");

            Assert.Null(Get(identity, "_networkBehavioursCache"));
            Assert.False((bool)Get(identity, "_behavioursFrozen"));
            Assert.False(EventInvoked(identity, "_onStopServer"));
            Assert.Null(woven.State.Identity);
            Assert.Null(identity.World);
            Assert.Null(identity.SyncVarSender);
            Assert.Equal(0u, identity.NetId);
        }

        /// <summary>
        /// A Fixed-timed object that changes on every tick with no observers (a dedicated server before the first client
        /// joins): SyncVarSender drops the changes, since a new observer gets the whole state in its spawn message. It also
        /// moved the next sync time one interval per tick, as if it had synced, which left it a minute ahead after 10 s,
        /// and the node then synced on every tick once observed. Nothing was sent, so the next sync time stays put, and
        /// once observed the node syncs at once and then every interval.
        /// </summary>
        [Fact]
        public void SyncVarSender_NoObservers_DropsChangesWithoutMovingTheSyncTime()
        {
            var identity = NewSpawnedIdentity(out _);
            var node = new SyncVarStateNode(new SyncSettings(SyncFrom.Server, SyncTo.ObserversOnly, SyncTiming.Fixed, 0.1f));
            var syncVars = new NetworkNodeSyncVars(node, identity);
            Set(identity, "_networkBehavioursCache", new INetworkNode[] { node });
            Set(identity, "_networkBehavioursWithSyncVarCache", new[] { syncVars });
            var updateIdentity = typeof(SyncVarSender).GetMethod("UpdateIdentity", BindingFlags.NonPublic | BindingFlags.Static);
            var time = identity.World.Time;
            var setTime = typeof(NetworkTime).GetMethod("UpdateFrameTime", All, new[] { typeof(double) });

            for (var tick = 1; tick <= 600; tick++)
            {
                setTime.Invoke(time, new object[] { tick / 60.0 });
                syncVars.SetDirtyBit(1);
                Assert.False((bool)updateIdentity.Invoke(null, new object[] { identity }), "an object without observers isn't kept dirty");
                Assert.False(syncVars.AnyDirtyBits(), "the change is dropped");
            }
            Assert.Equal(0f, (float)Get(syncVars, "_nextSyncTime"));

            // observed from now on: syncs as NetworkIdentity.ClearShouldSyncDirtyOnly does after each send
            var syncs = new List<int>();
            for (var tick = 601; tick <= 1200; tick++)
            {
                var now = (float)(tick / 60.0);
                if (!syncVars.TimeToSync(now))
                    continue;
                syncVars.ClearShouldSync(now);
                syncs.Add(tick);
            }
            Assert.Equal(601, syncs[0]);
            Assert.InRange(syncs.Count, 100, 101);
        }

        // ---- objects without the engine ----------------------------------------------------------------------------

        /// <summary>An identity in the state ServerObjectManager.Spawn leaves it in, with an empty frozen node list.</summary>
        private static NetworkIdentity NewSpawnedIdentity(out SyncVarSender sender)
        {
            var identity = Uninitialized<NetworkIdentity>();
            // field initializers don't run without a constructor
            Set(identity, "observers", new HashSet<NetworkPlayer>());
            foreach (var name in new[] { "_onStartServer", "_onStartClient", "_onStartLocalPlayer", "_onStopClient", "_onStopServer" })
                Set(identity, name, Activator.CreateInstance(EventType("Mirage.Events.AddLateEvent"), true));
            Set(identity, "_onAuthorityChanged", Activator.CreateInstance(EventType("Mirage.Events.AddLateEvent`1").MakeGenericType(typeof(bool)), true));
            Set(identity, "_onOwnerChanged", Activator.CreateInstance(EventType("Mirage.Events.AddLateEvent`1").MakeGenericType(typeof(NetworkPlayer)), true));
            Set(identity, "_networkBehavioursCache", Array.Empty<INetworkNode>());
            Set(identity, "_networkBehavioursWithSyncVarCache", Array.Empty<NetworkNodeSyncVars>());
            Set(identity, "_behavioursFrozen", true);
            Set(identity, "NetId", 5u);
            sender = new SyncVarSender();
            Set(identity, "World", new NetworkWorld());
            Set(identity, "SyncVarSender", sender);
            return identity;
        }

        private static Type EventType(string name) => typeof(NetworkIdentity).Assembly.GetType(name, throwOnError: true);

        private static T Uninitialized<T>()
        {
            var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
            // a GodotObject's finalizer would call into the engine
            GC.SuppressFinalize(obj);
            return obj;
        }

        private static void InvokeEvent(object identity, string field)
        {
            var ev = Get(identity, field);
            ev.GetType().GetMethod("Invoke", All, Type.EmptyTypes).Invoke(ev, null);
        }

        private static bool EventInvoked(object identity, string field)
        {
            var ev = Get(identity, field);
            return (bool)EventType("Mirage.Events.AddLateEventBase").GetProperty("HasInvoked", All).GetValue(ev);
        }

        private static object Invoke(object target, string method)
        {
            try
            {
                return target.GetType().GetMethod(method, All, Type.EmptyTypes).Invoke(target, null);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        private static object Get(object target, string name)
        {
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, All | BindingFlags.DeclaredOnly);
                if (field != null)
                    return field.GetValue(target);
            }
            throw new MissingFieldException(target.GetType().Name, name);
        }

        private static void Set(object target, string name, object value)
        {
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, All | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    field.SetValue(target, value);
                    return;
                }
                var property = type.GetProperty(name, All | BindingFlags.DeclaredOnly);
                if (property?.GetSetMethod(true) is MethodInfo setter)
                {
                    setter.Invoke(target, new[] { value });
                    return;
                }
            }
            throw new MissingMemberException(target.GetType().Name, name);
        }

        // Network nodes. Except UnwovenNode they aren't Godot objects: the runtime skips freed Godot objects (and objects
        // made without the engine look freed), and a live node is what these stand for.

        /// <summary>A Godot node class that implements INetworkNode, from an assembly the weaver doesn't process.</summary>
        public class UnwovenNode : Node, INetworkNode { }

        /// <summary>A live network node with state, as the weaver or NetworkBehaviour gives it.</summary>
        private sealed class PlainStateNode : INetworkNode
        {
            public readonly NetworkNodeState State = new NetworkNodeState();
            public StringName Name => null;
            NetworkNodeState INetworkNode.NetworkState => State;
        }

        /// <summary>A live network node with sync state and its own sync settings, as a woven node with a SyncVar has.</summary>
        private sealed class SyncVarStateNode : INetworkNodeWithSyncVar, INetworkNodeWithSettings
        {
            public readonly NetworkNodeState State = new NetworkNodeState();
            public SyncVarStateNode(SyncSettings settings) => SyncSettings = settings;
            public StringName Name => null;
            public SyncSettings SyncSettings { get; }
            NetworkNodeState INetworkNode.NetworkState => State;
            public bool SerializeSyncVars(NetworkWriter writer, bool initial) => false;
            public void DeserializeSyncVars(NetworkReader reader, bool initial) { }
        }

        /// <summary>A live network node that isn't woven: the default NetworkState.</summary>
        private sealed class PlainUnwovenNode : INetworkNode
        {
            public StringName Name => null;
        }

        /// <summary>A live network node whose state getter fails.</summary>
        private sealed class ThrowingStateNode : INetworkNode
        {
            public StringName Name => null;
            NetworkNodeState INetworkNode.NetworkState => throw new InvalidOperationException("state getter failed");
        }
    }
}
