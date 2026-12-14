using System.Reflection;
using Mirage.RemoteCalls;
using Mono.Cecil;
using Xunit;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// The weaver writes code by importing methods from the Mirage.Godot copy it was compiled against
    /// (lambdas / typeof), and PostProcessorReflectionImporter remaps them to the Mirage types compiled into the game.
    /// These tests cover overload matching (guard attributes), generic method instances (Task<T> RPCs) and signature drift between the two copies.
    /// </summary>
    public class ReflectionImporterTests
    {
        /// <summary>A module that contains a fake Mirage type, as the game assembly would.</summary>
        private static ModuleDefinition CreateModuleWith(Action<ModuleDefinition, TypeDefinition> build, string ns, string name)
        {
            var module = ModuleDefinition.CreateModule("FakeGame", new ModuleParameters
            {
                Kind = ModuleKind.Dll,
                ReflectionImporterProvider = new PostProcessorReflectionImporterProvider(),
            });
            var type = new TypeDefinition(ns, name, Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, module.TypeSystem.Object);
            module.Types.Add(type);
            build(module, type);
            return module;
        }

        private static MethodDefinition AddMethod(TypeDefinition type, string name, TypeReference returnType, params TypeReference[] parameters)
        {
            var md = new MethodDefinition(name, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, returnType);
            foreach (var p in parameters)
                md.Parameters.Add(new ParameterDefinition(p));
            type.Methods.Add(md);
            return md;
        }

        [Fact]
        public void Overloads_AreMatchedByParameters()
        {
            // MethodInvocationException has 4 constructors in the runtime; the weaver wants (string)
            var module = new WeaverFixtureModule("Plain").Module;
            var ctor = module.ImportReference(typeof(MethodInvocationException).GetConstructor(new[] { typeof(string) }));

            Assert.Equal("Mirage.MethodInvocationException", ctor.DeclaringType.FullName);
            Assert.Equal(new[] { "System.String" }, ctor.Parameters.Select(p => p.ParameterType.FullName));
            Assert.Same(module, ctor.Module);
        }

        [Fact]
        public void ConstructedGenericMethod_ReturnsGenericInstance()
        {
            var module = new WeaverFixtureModule("Plain").Module;
            var method = typeof(RemoteCallCollection).GetMethods().Single(m => m.Name == nameof(RemoteCallCollection.RegisterRequest)).MakeGenericMethod(typeof(int));

            var imported = module.ImportReference(method);

            var generic = Assert.IsType<GenericInstanceMethod>(imported);
            Assert.Equal("System.Int32", generic.GenericArguments[0].FullName);
            Assert.Equal("Mirage.RemoteCalls.RemoteCallCollection", generic.DeclaringType.FullName);
        }

        [Fact]
        public void SingleCandidate_WithDifferentSignature_Throws()
        {
            // the game's copy of the runtime has IsServer(int) instead of IsServer(INetworkNode):
            // the weaver must refuse instead of emitting a call with the wrong arguments
            var module = CreateModuleWith((m, t) => AddMethod(t, "IsServer", m.TypeSystem.Boolean, m.TypeSystem.Int32), "Mirage", "NetworkNodeExtensions");

            var info = typeof(NetworkNodeExtensions).GetMethod(nameof(NetworkNodeExtensions.IsServer));
            var e = Assert.ThrowsAny<Exception>(() => module.ImportReference(info));
            Assert.Contains("IsServer", e.Message);
        }

        [Fact]
        public void MissingOverload_Throws_WithClearMessage()
        {
            // ShouldInvokeLocally gained an excludeOwner parameter; an old runtime copy only has 3 parameters
            var module = CreateModuleWith((m, t) =>
            {
                AddMethod(t, "ShouldInvokeLocally", m.TypeSystem.Boolean, m.TypeSystem.Object, m.TypeSystem.Int32, m.TypeSystem.Object);
                AddMethod(t, "ShouldInvokeLocally", m.TypeSystem.Boolean, m.TypeSystem.Object);
            }, "Mirage.RemoteCalls", "ClientRpcSender");

            var info = typeof(ClientRpcSender).GetMethod(nameof(ClientRpcSender.ShouldInvokeLocally));
            var e = Assert.ThrowsAny<Exception>(() => module.ImportReference(info));
            Assert.Contains("ShouldInvokeLocally", e.Message);
        }

        /// <summary>Reads an (unwoven) fixture so we have a module with the real runtime types in it.</summary>
        private sealed class WeaverFixtureModule
        {
            public ModuleDefinition Module { get; }

            public WeaverFixtureModule(string fixture)
            {
                var dll = WeaverHarness.CompileFixture(fixture, outSuffix: "importer");
                var resolver = new DefaultAssemblyResolver();
                resolver.AddSearchDirectory(AppContext.BaseDirectory);
                Module = ModuleDefinition.ReadModule(dll, new ReaderParameters
                {
                    AssemblyResolver = resolver,
                    ReflectionImporterProvider = new PostProcessorReflectionImporterProvider(),
                });
            }
        }
    }
}
