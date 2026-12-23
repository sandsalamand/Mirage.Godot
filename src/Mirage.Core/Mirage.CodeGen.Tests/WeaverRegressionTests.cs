using Mirage.CodeGen;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using Xunit.Abstractions;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// Regression tests for weaver bugs: each section names the bug it covers.
    /// Each test weaves a fixture from Fixtures/ and checks diagnostics, IL shape, and that the IL JIT-compiles.
    /// </summary>
    public class WeaverRegressionTests
    {
        private const string NS = "WeaverFixtures.";
        private readonly ITestOutputHelper _output;

        public WeaverRegressionTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private void AssertJitClean(WeaveResult result, string typeFullName)
        {
            var failures = result.JitAllMethods(m => m.DeclaringType.FullName == typeFullName.Replace('/', '+'));
            Assert.True(failures.Count == 0, "JIT rejected woven methods:\n" + string.Join("\n", failures));
        }

        [Fact]
        public void Plain_WeavesAndJits()
        {
            var result = WeaverHarness.CompileAndWeave("Plain");
            result.AssertSuccess();
            AssertJitClean(result, NS + "PlainBehaviour");
        }

        // ---------- guard attributes ----------

        [Theory]
        [InlineData("ServerOnly", "IsServer")]
        [InlineData("ClientOnly", "IsClient")]
        [InlineData("AuthorityOnly", "HasAuthority")]
        [InlineData("MainCharacterOnly", "IsMainCharacter")]
        public void Guard_ThrowsMethodInvocationException(string method, string predicate)
        {
            var result = WeaverHarness.CompileAndWeave("GuardAttributes");
            result.AssertSuccess();

            var md = result.Method(NS + "GuardBehaviour", method);
            var il = md.Body.Instructions;
            _output.WriteLine(md.Dump());

            Assert.Equal(OpCodes.Ldarg_0, il[0].OpCode);
            Assert.Equal(OpCodes.Call, il[1].OpCode);
            Assert.Equal(predicate, ((MethodReference)il[1].Operand).Name);
            Assert.Equal(OpCodes.Brtrue, il[2].OpCode);
            Assert.Equal(OpCodes.Ldstr, il[3].OpCode);
            Assert.Equal(OpCodes.Newobj, il[4].OpCode);
            var ctor = (MethodReference)il[4].Operand;
            Assert.Equal("Mirage.MethodInvocationException", ctor.DeclaringType.FullName);
            Assert.Equal(new[] { "System.String" }, ctor.Parameters.Select(p => p.ParameterType.FullName));
            Assert.Equal(OpCodes.Throw, il[5].OpCode);
        }

        [Fact]
        public void Guards_AllJit()
        {
            var result = WeaverHarness.CompileAndWeave("GuardAttributes");
            result.AssertSuccess();
            AssertJitClean(result, NS + "GuardBehaviour");

            // NetworkMethod(Server | Client): two checks OR-ed together before the throw
            var md = result.Method(NS + "GuardBehaviour", "ActiveOnly");
            var calls = md.Calls().Select(c => c.Name).ToArray();
            Assert.Contains("IsServer", calls);
            Assert.Contains("IsClient", calls);
            Assert.Contains(".ctor", calls);
        }

        [Theory]
        [InlineData("STATIC_NO_PARAMS", "StaticServerOnly")]
        [InlineData("STATIC_WITH_PARAM", "StaticClientOnly")]
        public void Guard_OnStaticMethod_IsWeaverError(string define, string method)
        {
            var result = WeaverHarness.CompileAndWeave("GuardStatic", define);
            _output.WriteLine(result.DescribeDiagnostics());
            if (result.WovenPath != null)
            {
                // only reached when the weaver accepted the method: show what the JIT thinks of the guard
                var md = result.Method(NS + "StaticGuardBehaviour", method);
                _output.WriteLine(md.Dump());
                _output.WriteLine("JIT: " + string.Join("\n", result.JitAllMethods(m => m.Name == method).DefaultIfEmpty("ok")));
            }

            var errors = result.Errors.ToArray();
            Assert.Contains(errors, e => e.Contains(method) && e.Contains("static"));
        }

        [Fact]
        public void Guard_NoThrow_OnTaskMethods_ReturnsCompletedTask()
        {
            var result = WeaverHarness.CompileAndWeave("GuardTask");
            result.AssertSuccess();

            var task = result.Method(NS + "TaskGuardBehaviour", "ServerTask");
            _output.WriteLine(task.Dump());
            Assert.Contains(task.Calls(), c => c.DeclaringType.FullName == "System.Threading.Tasks.Task" && c.Name == "get_CompletedTask");

            var taskInt = result.Method(NS + "TaskGuardBehaviour", "ServerTaskInt");
            _output.WriteLine(taskInt.Dump());
            Assert.Contains(taskInt.Calls(), c => c is GenericInstanceMethod g && g.Name == "FromResult" && g.GenericArguments[0].FullName == "System.Int32");

            var asyncString = result.Method(NS + "TaskGuardBehaviour", "ServerAsyncString");
            Assert.Contains(asyncString.Calls(), c => c is GenericInstanceMethod g && g.Name == "FromResult" && g.GenericArguments[0].FullName == "System.String");

            // no guard should ever produce `initobj Task` (== null)
            foreach (var md in new[] { task, taskInt, asyncString })
            {
                Assert.DoesNotContain(md.Body.Instructions, i => i.OpCode == OpCodes.Initobj && ((TypeReference)i.Operand).FullName.StartsWith("System.Threading.Tasks.Task"));
            }

            AssertJitClean(result, NS + "TaskGuardBehaviour");
        }

        // ---------- Task<T> RPCs, SendWithReturn<T> ----------

        [Fact]
        public void TaskRpc_Weaves_AndRegistersGenericRequest()
        {
            var result = WeaverHarness.CompileAndWeave("TaskRpc");
            result.AssertSuccess();

            var type = result.Type_(NS + "TaskRpcBehaviour");
            var register = type.Methods.Single(m => m.Name == "RegisterRpc");
            _output.WriteLine(register.Dump());
            var requests = register.Calls().OfType<GenericInstanceMethod>().Where(g => g.Name == "RegisterRequest").ToArray();
            Assert.Equal(new[] { "System.Int32", "System.String" }, requests.Select(r => r.GenericArguments[0].FullName).OrderBy(x => x));

            // the stub returns the reply task directly: the send method must return Task<T>, not Task
            var askServer = result.Method(NS + "TaskRpcBehaviour", "AskServer");
            _output.WriteLine(askServer.Dump());
            var send = askServer.Calls().OfType<GenericInstanceMethod>().Single(c => c.Name == "SendWithReturn");
            Assert.Equal("System.Threading.Tasks.Task`1<T>", send.ElementMethod.ReturnType.FullName);
            Assert.Equal("System.Int32", send.GenericArguments[0].FullName);

            var askOwner = result.Method(NS + "TaskRpcBehaviour", "AskOwner");
            var sendTarget = askOwner.Calls().OfType<GenericInstanceMethod>().Single(c => c.Name == "SendTargetWithReturn");
            Assert.Equal("System.Threading.Tasks.Task`1<T>", sendTarget.ElementMethod.ReturnType.FullName);

            AssertJitClean(result, NS + "TaskRpcBehaviour");
        }

        // ---------- excludeOwner on host ----------

        [Theory]
        [InlineData("RpcExcludeOwner", true)]
        [InlineData("RpcObservers", false)]
        public void ClientRpc_PassesExcludeOwner_ToShouldInvokeLocally(string method, bool excludeOwner)
        {
            var result = WeaverHarness.CompileAndWeave("ExcludeOwner");
            result.AssertSuccess();

            var md = result.Method(NS + "ExcludeOwnerBehaviour", method);
            _output.WriteLine(md.Dump());
            var call = md.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).Name == "ShouldInvokeLocally");
            var callee = (MethodReference)call.Operand;
            Assert.Equal(4, callee.Parameters.Count);
            Assert.Equal("System.Boolean", callee.Parameters[3].ParameterType.FullName);
            Assert.Equal(excludeOwner ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0, call.Previous.OpCode);

            AssertJitClean(result, NS + "ExcludeOwnerBehaviour");
        }

        // ---------- Godot generated property accessors ----------

        /// <summary>
        /// Characterization: Godot's generated property/serialization methods go through the SyncVar accessors.
        /// This is required for wrapped SyncVars (the raw field is a struct) and is what makes
        /// node.Set()/AnimationPlayer/Tween on a server mark the SyncVar dirty.
        /// Scene load and editor reload run before NetworkNodeSyncVars exists, so they cannot set dirty bits or fire hooks
        /// (verified at runtime with a headless Godot host + client test).
        /// Get/Save pass the field by `in` reference, which must be rewritten for wrapped SyncVars (else Godot reads the wrapper struct).
        /// </summary>
        [Fact]
        public void GodotGeneratedMethods_UseSyncVarAccessors_AndJit()
        {
            var result = WeaverHarness.CompileAndWeave("GodotGenerated");
            result.AssertSuccess();
            var typeName = NS + "ExportedSyncVarBehaviour";

            var set = result.Method(typeName, "SetGodotClassPropertyValue");
            _output.WriteLine(set.Dump());
            var setCalls = set.Calls().Select(c => c.Name).ToArray();
            Assert.Contains("set_Networkspeed", setCalls);
            Assert.Contains("set_NetworknotExported", setCalls);
            Assert.Contains("set_Networktarget", setCalls);
            Assert.Contains("set_Networkpeer", setCalls);

            var restore = result.Method(typeName, "RestoreGodotObjectData");
            Assert.Contains("set_Networktarget", restore.Calls().Select(c => c.Name));

            var get = result.Method(typeName, "GetGodotClassPropertyValue");
            Assert.Contains("get_Networktarget", get.Calls().Select(c => c.Name));

            // no raw access to the wrapped (struct) fields outside the generated accessors.
            // Get/Save use Variant.From(in T) / VariantUtils.CreateFrom(in T): an `ldflda` there would hand Godot the wrapper struct
            foreach (var md in new[] { set, restore, get, result.Method(typeName, "SaveGodotObjectData") })
            {
                Assert.DoesNotContain(md.Body.Instructions, i =>
                    (i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Ldfld || i.OpCode == OpCodes.Ldflda) &&
                    i.Operand is FieldReference f && (f.Name == "target" || f.Name == "peer"));
            }

            AssertJitClean(result, typeName);
        }

        // ---------- wrapped SyncVar field initializers ----------

        [Fact]
        public void WrappedSyncVar_FieldInitializerAndCtorAccess_AreRewritten()
        {
            var result = WeaverHarness.CompileAndWeave("WrappedSyncVarInit");
            result.AssertSuccess();
            var typeName = NS + "WrappedInitBehaviour";

            var type = result.Type_(typeName);
            Assert.Equal("Mirage.NetworkIdentitySyncvar", type.Fields.Single(f => f.Name == "target").FieldType.FullName);
            Assert.Equal("Mirage.NetworkBehaviorSyncvar", type.Fields.Single(f => f.Name == "other").FieldType.FullName);

            var ctor = type.Methods.Single(m => m.IsConstructor && !m.IsStatic);
            _output.WriteLine(ctor.Dump());

            // every stfld/ldfld of a wrapped field must be gone (a reference stored into / read from a struct field)
            var wrapped = new HashSet<string> { "target", "other", "self" };
            Assert.DoesNotContain(ctor.Body.Instructions, i =>
                (i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Ldfld) &&
                i.Operand is FieldReference f && wrapped.Contains(f.Name));

            // and no setter calls from the constructor: initializers must not mark dirty or run hooks
            Assert.DoesNotContain(ctor.Calls(), c => c.Name.StartsWith("set_Network"));

            AssertJitClean(result, typeName);
        }

        [Fact]
        public void WrappedIdentitySyncVar_Initializer_JitsAndIsRewritten()
        {
            var result = WeaverHarness.CompileAndWeave("WrappedIdentityInit");
            result.AssertSuccess();
            var typeName = NS + "WrappedIdentityInitBehaviour";

            var ctor = result.Type_(typeName).Methods.Single(m => m.IsConstructor && !m.IsStatic);
            _output.WriteLine(ctor.Dump());

            var failures = result.JitAllMethods(m => m.DeclaringType.FullName == typeName && m.IsConstructor);
            Assert.True(failures.Count == 0, "JIT rejected the constructor:\n" + string.Join("\n", failures));

            Assert.DoesNotContain(ctor.Body.Instructions, i =>
                (i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Ldfld) &&
                i.Operand is FieldReference f && (f.Name == "target" || f.Name == "nulled"));
        }

        // ---------- smaller items ----------

        [Fact]
        public void NestedTypes_AreWoven_AtAnyDepth()
        {
            var result = WeaverHarness.CompileAndWeave("NestedTypes");
            result.AssertSuccess();

            var shallow = result.Type_(NS + "Outer/ShallowBehaviour");
            Assert.Contains(shallow.Methods, m => m.Name == "set_NetworkshallowValue");

            var deep = result.Type_(NS + "Outer/Middle/DeepBehaviour");
            Assert.Contains(deep.Methods, m => m.Name == "set_NetworkdeepValue");
            Assert.Contains(deep.Methods, m => m.Name.StartsWith("UserCode_CmdDeep"));
        }

        [Fact]
        public void UnresolvableFieldType_DoesNotCrashWeaver()
        {
            const string depAtCompile = "namespace FixtureDep { public class Holder { public int value; } }";
            // same assembly name, but the type is gone (e.g. a stale or mismatched dll in the hint path)
            const string depAtWeave = "namespace FixtureDep { public class Other { } }";

            var result = WeaverHarness.CompileAndWeave("UnresolvedField", Array.Empty<string>(), depAtCompile, depAtWeave);
            _output.WriteLine(result.DescribeDiagnostics());
            _output.WriteLine(result.WeaverOutput);

            Assert.Equal(ResultType.Success, result.Type);
            Assert.Empty(result.Errors);
        }
    }
}
