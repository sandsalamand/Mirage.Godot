using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using Xunit.Abstractions;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// Godot node classes that implement INetworkNode without deriving from NetworkBehaviour (Fixtures/NetworkNodeRoots.cs).
    /// The IL is checked, JIT-compiled and executed: RuntimeHelpers.PrepareMethod alone missed the invalid IL a root class
    /// used to get (a `stloc` on an empty stack in SerializeSyncVars).
    /// </summary>
    public class NetworkNodeRootTests
    {
        private const string NS = "WeaverFixtures.";
        private readonly ITestOutputHelper _output;

        public NetworkNodeRootTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static WeaveResult Weave()
        {
            var result = WeaverHarness.CompileAndWeave("NetworkNodeRoots");
            result.AssertSuccess();
            return result;
        }

        [Fact]
        public void Roots_WeaveAndJit()
        {
            var result = Weave();
            var failures = result.JitAllMethods(m => m.DeclaringType.Namespace == "WeaverFixtures");
            Assert.True(failures.Count == 0, "JIT rejected woven methods:\n" + string.Join("\n", failures));
        }

        [Theory]
        [InlineData("RbRoot")]
        [InlineData("N2DRoot")]
        [InlineData("CbRoot")]
        [InlineData("AreaRoot")]
        public void Root_GetsInterfacesStateAndMethods(string name)
        {
            var type = Weave().Type_(NS + name);
            var interfaces = type.Interfaces.Select(i => i.InterfaceType.FullName).ToArray();
            Assert.Contains("Mirage.INetworkNodeWithRpc", interfaces);
            Assert.Contains("Mirage.INetworkNodeWithSyncVar", interfaces);

            var field = type.Fields.Single(f => f.Name == "<Mirage>NetworkState");
            Assert.Equal("Mirage.NetworkNodeState", field.FieldType.FullName);
            var getter = type.Methods.Single(m => m.Name == "Mirage.INetworkNode.get_NetworkState");
            Assert.Equal("get_NetworkState", getter.Overrides.Single().Name);

            foreach (var method in new[] { "GetRpcCount", "RegisterRpc", "SerializeSyncVars", "DeserializeSyncVars" })
            {
                var md = type.Methods.Single(m => m.Name == method);
                Assert.True(md.IsPublic && md.IsVirtual, $"{name}.{method} is public virtual");
            }
        }

        [Fact]
        public void DerivedClass_IsNotARoot_AndCallsBase()
        {
            var result = Weave();
            var derived = result.Type_(NS + "DerivedN2D");
            Assert.DoesNotContain(derived.Fields, f => f.Name == "<Mirage>NetworkState");
            Assert.DoesNotContain(derived.Interfaces, i => i.InterfaceType.FullName == "Mirage.INetworkNodeWithRpc");

            var serialize = result.Method(NS + "DerivedN2D", "SerializeSyncVars");
            _output.WriteLine(serialize.Dump());
            Assert.Contains(serialize.Calls(), c => c.Name == "SerializeSyncVars" && c.DeclaringType.FullName == NS + "N2DRoot");
            var register = result.Method(NS + "DerivedN2D", "RegisterRpc");
            Assert.Contains(register.Calls(), c => c.Name == "RegisterRpc" && c.DeclaringType.FullName == NS + "N2DRoot");
        }

        [Fact]
        public void HandWrittenState_IsKept()
        {
            var type = Weave().Type_(NS + "HandWrittenRoot");
            Assert.DoesNotContain(type.Fields, f => f.Name == "<Mirage>NetworkState");
            Assert.Contains(type.Interfaces, i => i.InterfaceType.FullName == "Mirage.INetworkNodeWithSyncVar");
        }

        [Fact]
        public void SyncVarOfRootType_IsWrapped()
        {
            var type = Weave().Type_(NS + "RootReferenceBehaviour");
            var field = type.Fields.Single(f => f.Name == "Target");
            Assert.Equal("Mirage.NetworkBehaviorSyncvar", field.FieldType.FullName);
        }

        [Fact]
        public void Root_StateSyncVarsAndHooks_Execute()
        {
            using var rt = Weave().LoadForExecution();
            var node = rt.New(NS + "RbRoot", withSyncVars: true);

            // the woven explicit NetworkState getter creates the state on first use and keeps it
            var state = rt.State(node);
            Assert.NotNull(state);
            Assert.Same(state, rt.State(node));

            // default interface members read the state: Identity and ComponentIndex were pushed by New()
            var identity = rt.Type("Mirage.INetworkNode").GetProperty("Identity").GetValue(node);
            Assert.NotNull(identity);
            Assert.Equal(0, (int)rt.Type("Mirage.INetworkNode").GetProperty("ComponentIndex").GetValue(node));
            var syncObjects = rt.Type("Mirage.INetworkNodeWithSyncVar").GetProperty("SyncObjects").GetValue(node);
            Assert.Same(state.GetType().GetField("SyncObjects").GetValue(state), syncObjects);

            // setter: dirty bit of the first SyncVar; the hook doesn't run because the object isn't spawned
            rt.Call(node, "set_NetworkHealth", 5);
            Assert.Equal(5, (int)rt.Call(node, "get_NetworkHealth"));
            Assert.Equal(1UL, rt.DirtyBits(node));
            Assert.Equal(0, (int)rt.Get(node, "HealthHookCalls"));

            // settings come from the resource through INetworkNodeWithSettingsResource (none set: the defaults)
            var settings = rt.Type("Mirage.INetworkNodeWithSettings").GetProperty("SyncSettings").GetValue(node);
            Assert.Equal(rt.Type("Mirage.SyncSettings").GetField("Default").GetValue(null), settings);
        }

        [Fact]
        public void Root_WithoutIdentity_ThrowsInvalidOperation()
        {
            using var rt = Weave().LoadForExecution();
            var node = rt.New(NS + "CbRoot", withIdentity: false);
            var e = Assert.Throws<TargetInvocationException>(() => rt.Type("Mirage.INetworkNode").GetProperty("Identity").GetValue(node));
            Assert.IsType<InvalidOperationException>(e.InnerException);
            _output.WriteLine(e.InnerException.Message);
        }

        [Theory]
        [InlineData("RbRoot")]
        [InlineData("DerivedN2D")]
        [InlineData("CbRoot")]
        public void Root_SerializeSyncVars_InitialRoundTrip(string name)
        {
            using var rt = Weave().LoadForExecution();
            var source = rt.New(NS + name, withSyncVars: true);
            var target = rt.New(NS + name, withSyncVars: true);
            switch (name)
            {
                case "RbRoot": rt.Call(source, "set_NetworkHealth", 77); break;
                case "CbRoot": rt.Call(source, "set_NetworkSpeed", 2.5f); break;
                case "DerivedN2D":
                    rt.Call(source, "set_NetworkBaseValue", 3);
                    rt.Call(source, "set_NetworkDerivedValue", "derived");
                    Assert.Equal(3UL, rt.DirtyBits(source)); // base bit 1, derived bit 2
                    break;
            }

            var writer = rt.CallStatic("Mirage.Serialization.NetworkWriterPool", "GetWriter");
            Assert.True((bool)rt.Call(source, "SerializeSyncVars", writer, true));
            var segment = rt.Call(writer, "ToArraySegment");
            var reader = rt.CallStatic("Mirage.Serialization.NetworkReaderPool", "GetReader", segment, null);
            rt.Call(target, "DeserializeSyncVars", reader, true);

            switch (name)
            {
                case "RbRoot": Assert.Equal(77, (int)rt.Call(target, "get_NetworkHealth")); break;
                case "CbRoot": Assert.Equal(2.5f, (float)rt.Call(target, "get_NetworkSpeed")); break;
                case "DerivedN2D":
                    Assert.Equal(3, (int)rt.Call(target, "get_NetworkBaseValue"));
                    Assert.Equal("derived", (string)rt.Call(target, "get_NetworkDerivedValue"));
                    break;
            }
        }

        [Fact]
        public void StubsOnly_Execute()
        {
            using var rt = Weave().LoadForExecution();
            var area = rt.New(NS + "AreaRoot", withSyncVars: true);
            Assert.Equal(0, (int)rt.Call(area, "GetRpcCount"));
            var writer = rt.CallStatic("Mirage.Serialization.NetworkWriterPool", "GetWriter");
            Assert.False((bool)rt.Call(area, "SerializeSyncVars", writer, true));
            var reader = rt.CallStatic("Mirage.Serialization.NetworkReaderPool", "GetReader", rt.Call(writer, "ToArraySegment"), null);
            rt.Call(area, "DeserializeSyncVars", reader, true);
        }

        /// <summary>
        /// RPCs of roots, derived classes and a node without INetworkNodeWithRpc register on one identity without
        /// colliding: the offset after a node without RPCs must still count the nodes before it.
        /// </summary>
        [Fact]
        public void Rpcs_RegisterWithOffsets()
        {
            using var rt = Weave().LoadForExecution();
            var rb = rt.New(NS + "RbRoot");
            var derived = rt.New(NS + "DerivedN2D");
            var plain = Activator.CreateInstance(rt.Type(NS + "PlainNetworkNode"));
            Assert.Equal(2, (int)rt.Call(rb, "GetRpcCount"));
            Assert.Equal(2, (int)rt.Call(derived, "GetRpcCount")); // RpcBase + CmdDerived

            var nodeType = rt.Type("Mirage.INetworkNode");
            var nodes = Array.CreateInstance(nodeType, 3);
            nodes.SetValue(rb, 0);
            nodes.SetValue(plain, 1);
            nodes.SetValue(derived, 2);
            for (var i = 0; i < 3; i++)
            {
                var state = rt.State(nodes.GetValue(i));
                var identity = rt.Type("Mirage.INetworkNode").GetProperty("Identity").GetValue(rb);
                state.GetType().GetMethod("Assign", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(state, new[] { identity, (object)i });
            }

            var collection = Activator.CreateInstance(rt.Type("Mirage.RemoteCalls.RemoteCallCollection"));
            rt.Call(collection, "RegisterAll", nodes);
            Assert.Equal(new[] { 0, 2, 2 }, (int[])rt.Get(collection, "IndexOffset"));
            var calls = (Array)rt.Get(collection, "RemoteCalls");
            Assert.Equal(4, calls.Length);
            var names = calls.Cast<object>().Select(c => (string)c.GetType().GetField("Name").GetValue(c)).ToArray();
            _output.WriteLine(string.Join(", ", names));
            Assert.All(names, Assert.NotNull);
        }
    }
}
