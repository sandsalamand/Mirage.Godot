using System.Reflection;
using Mirage.CodeGen;
using Mirage.Weaver.NetworkBehaviours;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using Xunit.Abstractions;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// Executes woven methods (not just JIT-compiles them). Objects are created without constructors,
    /// so these cover the paths that don't need the Godot engine; engine-dependent behaviour
    /// (spawning, RPC round trips, host mode) is covered by the headless Godot test in the game repo.
    /// </summary>
    public class WeaverExecutionTests
    {
        private const string NS = "WeaverFixtures.";
        private readonly ITestOutputHelper _output;

        public WeaverExecutionTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Guard_Throws_WhenNotServer()
        {
            var result = WeaverHarness.CompileAndWeave("GuardAttributes");
            result.AssertSuccess();
            using var rt = result.LoadForExecution();

            var behaviour = rt.New(NS + "GuardBehaviour");
            var e = Assert.ThrowsAny<Exception>(() => rt.Call(behaviour, "ServerOnly"));
            Assert.Equal("Mirage.MethodInvocationException", e.GetType().FullName);
            _output.WriteLine(e.Message);
            Assert.Equal(0, (int)rt.Get(behaviour, "Calls"));

            // error=false: early return with default values
            Assert.Equal(0, (int)rt.Call(behaviour, "ServerOnlyNoThrow"));
            var args = new object[] { 123 };
            behaviour.GetType().GetMethod("ServerOnlyOut").Invoke(behaviour, args);
            Assert.Equal(0, (int)args[0]);
            Assert.Equal(0, (int)rt.Get(behaviour, "Calls"));
        }

        [Fact]
        public void Guard_NoThrow_TaskMethods_ReturnCompletedTasks()
        {
            var result = WeaverHarness.CompileAndWeave("GuardTask");
            result.AssertSuccess();
            using var rt = result.LoadForExecution();
            var behaviour = rt.New(NS + "TaskGuardBehaviour");

            var task = (Task)rt.Call(behaviour, "ServerTask");
            Assert.NotNull(task);
            Assert.True(task.IsCompletedSuccessfully);

            var taskInt = (Task<int>)rt.Call(behaviour, "ServerTaskInt");
            Assert.NotNull(taskInt);
            Assert.Equal(0, taskInt.Result);

            var asyncString = (Task<string>)rt.Call(behaviour, "ServerAsyncString");
            Assert.NotNull(asyncString);
            Assert.Null(asyncString.Result);

            var valueTask = (ValueTask<int>)rt.Call(behaviour, "ServerValueTask");
            Assert.True(valueTask.IsCompletedSuccessfully);
        }

        [Fact]
        public void WrappedSyncVar_AccessorsExecute()
        {
            var result = WeaverHarness.CompileAndWeave("WrappedIdentityInit");
            result.AssertSuccess();
            using var rt = result.LoadForExecution();

            // unspawned (no NetworkNodeSyncVars): setter stores, no dirty bits, no crash
            var behaviour = rt.New(NS + "WrappedIdentityInitBehaviour");
            var identity = rt.New("Mirage.NetworkIdentity");
            rt.Call(behaviour, "set_Networktarget", identity);
            Assert.Same(identity, rt.Call(behaviour, "get_Networktarget"));
            rt.Call(behaviour, "set_Networktarget", new object[] { null });
            Assert.Null(rt.Call(behaviour, "get_Networktarget"));

            // spawned: setter marks the dirty bit of that SyncVar
            var spawned = rt.New(NS + "WrappedIdentityInitBehaviour", withSyncVars: true);
            rt.Call(spawned, "set_Networknulled", identity);
            Assert.Equal(2UL, rt.DirtyBits(spawned));
        }

        [Fact]
        public void SerializeSyncVars_InitialRoundTrip()
        {
            var result = WeaverHarness.CompileAndWeave("Plain");
            result.AssertSuccess();
            using var rt = result.LoadForExecution();

            var source = rt.New(NS + "PlainBehaviour", withSyncVars: true);
            rt.Call(source, "set_Networkhealth", 77);

            var writer = rt.CallStatic("Mirage.Serialization.NetworkWriterPool", "GetWriter");
            Assert.True((bool)rt.Call(source, "SerializeSyncVars", writer, true));
            var segment = rt.Call(writer, "ToArraySegment");
            _output.WriteLine($"serialized {((ArraySegment<byte>)segment).Count} bytes");

            var reader = rt.CallStatic("Mirage.Serialization.NetworkReaderPool", "GetReader", segment, null);
            var target = rt.New(NS + "PlainBehaviour", withSyncVars: true);
            rt.Call(target, "DeserializeSyncVars", reader, true);
            Assert.Equal(77, (int)rt.Call(target, "get_Networkhealth"));
        }

        /// <summary>
        /// The compiler ends the name of the data of such a span with the alignment that it needs, after the 64 digits of its hash.
        /// Mono.Cecil 0.11.4 wrote all data back to back.
        /// </summary>
        [Fact]
        public void SpansOfConstants_StayAligned()
        {
            var result = WeaverHarness.CompileAndWeave("SpanConstants");
            result.AssertSuccess();

            var needed = result.Woven.MainModule.GetType("<PrivateImplementationDetails>").Fields
                .Where(f => f.RVA != 0 && f.Name.Length == 65)
                .Select(f => (f.Name, f.RVA, alignment: f.Name[64] - '0'))
                .ToArray();
            Assert.True(needed.Length >= 5, $"the fixture has spans that need an alignment (found {needed.Length})");
            Assert.All(needed, f => Assert.True(f.RVA % f.alignment == 0, $"{f.Name} is at {f.RVA:x}, and needs an alignment of {f.alignment}"));

            using var rt = result.LoadForExecution();
            var behaviour = rt.New(NS + "SpanConstantsBehaviour");
            Assert.Equal(22, rt.Call(behaviour, "Bytes"));
            Assert.Equal((short)30, rt.Call(behaviour, "Shorts"));
            Assert.Equal(500, rt.Call(behaviour, "Ints"));
            Assert.Equal(3.5f, rt.Call(behaviour, "Floats"));
            Assert.Equal(1L << 42, rt.Call(behaviour, "Longs"));
            Assert.Equal(0.75, rt.Call(behaviour, "Doubles"));
        }

        /// <summary>
        /// SerializeSyncVars for a type with no base SerializeSyncVars (eg a root node implementing INetworkNode
        /// instead of deriving from NetworkBehaviour) used to emit `stloc` with an empty stack.
        /// </summary>
        [Fact]
        public void SerializeHelper_WithoutBaseMethod_DoesNotStoreEmptyStack()
        {
            var dll = WeaverHarness.CompileFixture("Plain", outSuffix: "nobase");
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(dll));
            resolver.AddSearchDirectory(AppContext.BaseDirectory);
            var module = ModuleDefinition.ReadModule(dll, new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReflectionImporterProvider = new PostProcessorReflectionImporterProvider(),
            });

            // a class whose base chain has no SerializeSyncVars
            var nodeType = module.ImportReference(typeof(Godot.Node));
            var td = new TypeDefinition("WeaverFixtures", "NoBaseNode", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, nodeType);
            module.Types.Add(td);

            var helper = new SerializeHelper(module, new FoundNetworkBehaviour(module, td));
            helper.AddMethod();
            helper.WriteReturnDirty();

            _output.WriteLine(helper.Method.Dump());
            var first = helper.Method.Body.Instructions;
            // ldarg.0; call SyncVarDirtyBits; stloc dirtyBits; then NO second stloc before anything is pushed
            Assert.Equal(OpCodes.Stloc, first[2].OpCode);
            Assert.NotEqual(OpCodes.Stloc, first[3].OpCode);

            // and the JIT accepts it (before the fix: InvalidProgramException here).
            // Not executed: `this` is not a NetworkBehaviour, so SyncVarDirtyBits would read a foreign object.
            var outPath = Path.Combine(Path.GetDirectoryName(dll), "nobase_written", Path.GetFileName(dll));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath));
            module.Write(outPath);
            var alc = new System.Runtime.Loader.AssemblyLoadContext("nobase", isCollectible: true);
            try
            {
                var method = alc.LoadFromAssemblyPath(outPath).GetType("WeaverFixtures.NoBaseNode").GetMethod("SerializeSyncVars");
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
            }
            finally
            {
                alc.Unload();
            }
        }
    }
}
