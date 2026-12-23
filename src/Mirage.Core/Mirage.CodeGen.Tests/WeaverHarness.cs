using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Mirage.CodeGen;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using Mirage.Weaver;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// Compiles a fixture together with the Mirage runtime sources (the same way a Godot game
    /// compiles Mirage into its own assembly), runs Godot's source generators, and weaves the
    /// result in-process.
    /// </summary>
    public static class WeaverHarness
    {
        // Same defines a Godot 4.5.1 Debug (editor) build uses, minus the game-specific ones.
        private static readonly string[] GodotDefines =
        {
            "GODOT", "GODOT_LINUXBSD", "GODOT_PC", "GODOT4", "GODOT4_5", "GODOT4_5_1", "GODOT4_OR_GREATER",
            "GODOT4_0_OR_GREATER", "GODOT4_1_OR_GREATER", "GODOT4_2_OR_GREATER", "GODOT4_3_OR_GREATER",
            "GODOT4_4_OR_GREATER", "GODOT4_5_OR_GREATER", "GODOT4_5_0_OR_GREATER", "GODOT4_5_1_OR_GREATER",
            "DEBUG", "TOOLS",
        };

        public static string RuntimeDir { get; } = GetMetadata("MirageRuntimeDir");
        public static string OutputRoot { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures-out");
        public static string FixturesDir { get; } = Path.Combine(AppContext.BaseDirectory, "Fixtures");

        private static readonly Lazy<(string path, string text)[]> s_runtimeSources = new Lazy<(string, string)[]>(() =>
            Directory.GetFiles(RuntimeDir, "*.cs", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => (p, File.ReadAllText(p)))
                .ToArray());

        private static readonly Lazy<MetadataReference[]> s_references = new Lazy<MetadataReference[]>(() =>
        {
            var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator);
            var refs = new List<MetadataReference>();
            foreach (var path in tpa)
            {
                var name = Path.GetFileNameWithoutExtension(path);
                // framework only, plus the 3 assemblies a Mirage game references
                var isFramework = path.Contains($"{Path.DirectorySeparatorChar}Microsoft.NETCore.App{Path.DirectorySeparatorChar}");
                var isMirageDependency = name == "GodotSharp" || name == "Mirage.Logging" || name == "Mirage.SocketLayer";
                if (isFramework || isMirageDependency)
                    refs.Add(MetadataReference.CreateFromFile(path));
            }
            return refs.ToArray();
        });

        private static readonly Lazy<ImmutableArray<ISourceGenerator>> s_generators = new Lazy<ImmutableArray<ISourceGenerator>>(() =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "generators", "Godot.SourceGenerators.dll");
            var reference = new AnalyzerFileReference(path, new SimpleAnalyzerLoader());
            return reference.GetGenerators(LanguageNames.CSharp);
        });

        private static string GetMetadata(string key)
        {
            return typeof(WeaverHarness).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == key).Value;
        }

        /// <summary>
        /// Compiles Fixtures/{fixtureName}.cs (+ runtime), then weaves it.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<WeaveResult>> s_cache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<WeaveResult>>();

        /// <summary>Compiles and weaves a fixture once per test run (results are cached by fixture + defines).</summary>
        public static WeaveResult CompileAndWeave(string fixtureName, params string[] extraDefines)
        {
            var key = fixtureName + "|" + string.Join(",", extraDefines);
            return s_cache.GetOrAdd(key, _ => new Lazy<WeaveResult>(() => CompileAndWeave(fixtureName, extraDefines, null, null))).Value;
        }

        /// <summary>
        /// Compiles Fixtures/{fixtureName}.cs (+ runtime), then weaves it.
        /// <para>
        /// If <paramref name="dependencySource"/> is given it is compiled to FixtureDep.dll and referenced by the fixture.
        /// If <paramref name="dependencySourceAtWeave"/> is given, FixtureDep.dll is replaced with that version before weaving
        /// (simulates the weaver seeing a different dependency than the compiler did).
        /// </para>
        /// </summary>
        public static WeaveResult CompileAndWeave(string fixtureName, string[] extraDefines, string dependencySource, string dependencySourceAtWeave)
        {
            var dllPath = CompileFixture(fixtureName, extraDefines, dependencySource, dependencySourceAtWeave);
            return Weave(dllPath, Path.GetDirectoryName(dllPath));
        }

        /// <summary>
        /// Compiles the fixture without weaving it. Returns the path of the dll.
        /// </summary>
        public static string CompileFixture(string fixtureName, string[] extraDefines = null, string dependencySource = null, string dependencySourceAtWeave = null, string outSuffix = null)
        {
            extraDefines ??= Array.Empty<string>();
            var fixturePath = Path.Combine(FixturesDir, fixtureName + ".cs");
            var outDir = Path.Combine(OutputRoot, fixtureName
                + (extraDefines.Length > 0 ? "_" + string.Join("_", extraDefines) : "")
                + (outSuffix != null ? "_" + outSuffix : ""));
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);

            var assemblyName = "Fixture_" + fixtureName;
            var dllPath = Path.Combine(outDir, assemblyName + ".dll");
            var pdbPath = Path.Combine(outDir, assemblyName + ".pdb");

            var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: GodotDefines.Concat(extraDefines));
            var trees = s_runtimeSources.Value
                .Select(s => CSharpSyntaxTree.ParseText(SourceText.From(s.text, System.Text.Encoding.UTF8), parseOptions, s.path))
                .Append(CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(fixturePath), System.Text.Encoding.UTF8), parseOptions, fixturePath))
                .ToArray();

            var references = s_references.Value.ToList();
            var depPath = Path.Combine(outDir, "FixtureDep.dll");
            if (dependencySource != null)
            {
                EmitDependency(dependencySource, depPath);
                references.Add(MetadataReference.CreateFromFile(depPath));
            }

            var compilation = CSharpCompilation.Create(assemblyName, trees, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true,
                    optimizationLevel: OptimizationLevel.Debug,
                    nullableContextOptions: NullableContextOptions.Disable));

            var projectDir = CommonRoot(RuntimeDir, FixturesDir);
            var driver = CSharpGeneratorDriver.Create(s_generators.Value,
                parseOptions: parseOptions,
                optionsProvider: new GodotOptionsProvider(projectDir));
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var generatorDiagnostics);

            var errors = generatorDiagnostics.Concat(generated.GetDiagnostics())
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToArray();
            if (errors.Length > 0)
                throw new InvalidOperationException($"Fixture {fixtureName} failed to compile:\n" + string.Join("\n", errors.Take(20)));

            using (var pe = File.Create(dllPath))
            using (var pdb = File.Create(pdbPath))
            {
                var emit = generated.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                if (!emit.Success)
                    throw new InvalidOperationException($"Fixture {fixtureName} failed to emit:\n" + string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20)));
            }

            // keep the generated sources next to the dll, useful when reading IL dumps
            foreach (var tree in generated.SyntaxTrees.Skip(trees.Length))
            {
                var name = Path.GetFileName(tree.FilePath);
                File.WriteAllText(Path.Combine(outDir, "gen_" + name), tree.ToString());
            }

            if (dependencySourceAtWeave != null)
                EmitDependency(dependencySourceAtWeave, depPath);

            return dllPath;
        }

        private static void EmitDependency(string source, string path)
        {
            var dep = CSharpCompilation.Create("FixtureDep",
                new[] { CSharpSyntaxTree.ParseText(source) },
                s_references.Value,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = File.Create(path);
            var emit = dep.Emit(stream);
            if (!emit.Success)
                throw new InvalidOperationException("FixtureDep failed to compile:\n" + string.Join("\n", emit.Diagnostics));
        }

        private static WeaveResult Weave(string dllPath, string outDir)
        {
            var referenceNames = ReadReferenceNames(dllPath);
            var compiled = new CompiledAssembly(dllPath, Path.ChangeExtension(dllPath, ".pdb"), referenceNames, Array.Empty<string>());
            var logger = new WeaverLogger(false);
            var weaver = new Mirage.Weaver.Weaver(logger);

            Result result;
            var stdout = Console.Out;
            var captured = new StringWriter();
            Console.SetOut(captured);
            try
            {
                result = weaver.Process(compiled, new[] { Path.GetDirectoryName(dllPath), AppContext.BaseDirectory });
            }
            finally
            {
                Console.SetOut(stdout);
            }

            string wovenPath = null;
            if (result.Type == ResultType.Success)
            {
                wovenPath = Path.Combine(outDir, "woven", Path.GetFileName(dllPath));
                Directory.CreateDirectory(Path.GetDirectoryName(wovenPath));
                File.WriteAllBytes(wovenPath, result.InMemoryAssembly.PeData);
                File.WriteAllBytes(Path.ChangeExtension(wovenPath, ".pdb"), result.InMemoryAssembly.PdbData);
            }

            return new WeaveResult(result.Type, result.Diagnostics ?? new List<DiagnosticMessage>(), wovenPath, captured.ToString());
        }

        private static string[] ReadReferenceNames(string dllPath)
        {
            using var asm = AssemblyDefinition.ReadAssembly(dllPath);
            return asm.MainModule.AssemblyReferences.Select(r => r.Name).ToArray();
        }

        private static string CommonRoot(string a, string b)
        {
            var pa = Path.GetFullPath(a).Split(Path.DirectorySeparatorChar);
            var pb = Path.GetFullPath(b).Split(Path.DirectorySeparatorChar);
            var n = 0;
            while (n < pa.Length && n < pb.Length && pa[n] == pb[n]) n++;
            return string.Join(Path.DirectorySeparatorChar, pa.Take(n)) + Path.DirectorySeparatorChar;
        }

        private sealed class SimpleAnalyzerLoader : IAnalyzerAssemblyLoader
        {
            public void AddDependencyLocation(string fullPath) { }
            public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
        }

        private sealed class GodotOptionsProvider : AnalyzerConfigOptionsProvider
        {
            private readonly Options _global;

            public GodotOptionsProvider(string projectDir)
            {
                _global = new Options(new Dictionary<string, string>
                {
                    ["build_property.GodotProjectDir"] = projectDir,
                    ["build_property.GodotProjectDirBase64"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(projectDir)),
                    ["build_property.GodotSourceGenerators"] = "",
                    ["build_property.GodotDisabledSourceGenerators"] = "",
                    ["build_property.IsGodotToolsProject"] = "",
                });
            }

            public override AnalyzerConfigOptions GlobalOptions => _global;
            public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Options.Empty;
            public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Options.Empty;

            private sealed class Options : AnalyzerConfigOptions
            {
                public static readonly Options Empty = new Options(new Dictionary<string, string>());
                private readonly Dictionary<string, string> _values;
                public Options(Dictionary<string, string> values) { _values = values; }
                public override bool TryGetValue(string key, out string value) => _values.TryGetValue(key, out value);
            }
        }
    }

    public sealed class WeaveResult
    {
        public ResultType Type { get; }
        public IReadOnlyList<DiagnosticMessage> Diagnostics { get; }
        public string WovenPath { get; }
        public string WeaverOutput { get; }

        public IEnumerable<string> Errors => Diagnostics.Where(d => d.DiagnosticType == DiagnosticMessage.Type.Error).Select(d => d.MessageData);

        private AssemblyDefinition _woven;

        public WeaveResult(ResultType type, IReadOnlyList<DiagnosticMessage> diagnostics, string wovenPath, string weaverOutput)
        {
            Type = type;
            Diagnostics = diagnostics;
            WovenPath = wovenPath;
            WeaverOutput = weaverOutput;
        }

        public string DescribeDiagnostics() => string.Join("\n", Diagnostics.Select(d => $"[{d.DiagnosticType}] {d.MessageData}"));

        /// <summary>Fails with the full diagnostic text if weaving did not succeed cleanly.</summary>
        public void AssertSuccess()
        {
            if (Type != ResultType.Success || Errors.Any())
                throw new Xunit.Sdk.XunitException($"Weave failed ({Type}):\n{DescribeDiagnostics()}\n--- weaver output ---\n{WeaverOutput}");
        }

        public AssemblyDefinition Woven
        {
            get
            {
                if (_woven == null)
                {
                    var resolver = new DefaultAssemblyResolver();
                    resolver.AddSearchDirectory(AppContext.BaseDirectory);
                    _woven = AssemblyDefinition.ReadAssembly(WovenPath, new ReaderParameters { AssemblyResolver = resolver });
                }
                return _woven;
            }
        }

        public TypeDefinition Type_(string fullName)
        {
            var type = Woven.MainModule.GetAllTypes().FirstOrDefault(t => t.FullName == fullName);
            if (type == null) throw new Xunit.Sdk.XunitException($"type {fullName} not found in woven assembly");
            return type;
        }

        public MethodDefinition Method(string typeFullName, string methodName, int? paramCount = null)
        {
            var type = Type_(typeFullName);
            var matches = type.Methods.Where(m => m.Name == methodName && (paramCount == null || m.Parameters.Count == paramCount)).ToArray();
            if (matches.Length != 1) throw new Xunit.Sdk.XunitException($"expected 1 method {typeFullName}.{methodName}, found {matches.Length}");
            return matches[0];
        }

        /// <summary>
        /// Loads the woven assembly in an isolated context and JIT-compiles every non-generic method body.
        /// Returns "Type::Method: Exception" for each method the JIT rejects (InvalidProgramException etc).
        /// </summary>
        public List<string> JitAllMethods(Func<MethodBase, bool> filter = null)
        {
            var failures = new List<string>();
            var alc = new FixtureLoadContext(Path.GetDirectoryName(WovenPath));
            try
            {
                var asm = alc.LoadFromAssemblyPath(WovenPath);
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); failures.AddRange(e.LoaderExceptions.Select(x => "TypeLoad: " + x.Message)); }

                foreach (var type in types)
                {
                    if (type.ContainsGenericParameters) continue;
                    const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
                    var methods = type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all));
                    foreach (var method in methods)
                    {
                        if (method.IsAbstract || method.ContainsGenericParameters) continue;
                        if (method.GetMethodBody() == null) continue;
                        if (filter != null && !filter(method)) continue;
                        try
                        {
                            RuntimeHelpers.PrepareMethod(method.MethodHandle);
                        }
                        catch (Exception e)
                        {
                            failures.Add($"{type.FullName}::{method.Name}: {e.GetType().Name}: {e.Message}");
                        }
                    }
                }
            }
            finally
            {
                alc.Unload();
            }
            return failures;
        }

        /// <summary>
        /// Loads the woven assembly so its methods can be executed. Godot objects are created with
        /// RuntimeHelpers.GetUninitializedObject (no engine needed, constructors are not run), so only
        /// code paths that do not call into the engine can be executed.
        /// </summary>
        public FixtureRuntime LoadForExecution() => new FixtureRuntime(WovenPath);

        internal sealed class FixtureLoadContext : AssemblyLoadContext
        {
            private readonly string _dir;
            public FixtureLoadContext(string dir) : base(isCollectible: true) { _dir = dir; }

            protected override Assembly Load(AssemblyName name)
            {
                // share framework, GodotSharp and Mirage.* deps with the default context
                return null;
            }
        }
    }

    public sealed class FixtureRuntime : IDisposable
    {
        private readonly WeaveResult.FixtureLoadContext _alc;
        public Assembly Assembly { get; }

        public FixtureRuntime(string path)
        {
            _alc = new WeaveResult.FixtureLoadContext(Path.GetDirectoryName(path));
            Assembly = _alc.LoadFromAssemblyPath(path);
        }

        public Type Type(string fullName) => Assembly.GetType(fullName, throwOnError: true);

        /// <summary>
        /// Creates an object without running its constructor (Godot constructors need the engine).
        /// For network nodes, pushes an unspawned NetworkIdentity into the node's NetworkNodeState (as the identity does at
        /// spawn) so guards/hooks can query state, and optionally a NetworkNodeSyncVars (as if spawned) so dirty bits can be read.
        /// </summary>
        public object New(string fullName, bool withIdentity = true, bool withSyncVars = false)
        {
            var type = Type(fullName);
            var obj = RuntimeHelpers.GetUninitializedObject(type);
            GC.SuppressFinalize(obj);

            if (Type("Mirage.INetworkNode").IsAssignableFrom(type))
            {
                var state = State(obj);
                if (withIdentity)
                {
                    var identity = RuntimeHelpers.GetUninitializedObject(Type("Mirage.NetworkIdentity"));
                    GC.SuppressFinalize(identity);
                    state.GetType().GetMethod("Assign", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(state, new[] { identity, (object)0 });
                }
                if (withSyncVars)
                {
                    var syncVars = RuntimeHelpers.GetUninitializedObject(Type("Mirage.NetworkNodeSyncVars"));
                    state.GetType().GetProperty("SyncVars").SetValue(state, syncVars);
                }
            }
            return obj;
        }

        /// <summary>The node's NetworkNodeState, through the INetworkNode.NetworkState interface property.</summary>
        public object State(object node) => Type("Mirage.INetworkNode").GetProperty("NetworkState").GetValue(node);

        /// <summary>Invokes a method, unwrapping TargetInvocationException</summary>
        public object Call(object target, string method, params object[] args)
        {
            var m = target.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .First(x => x.Name == method && x.GetParameters().Length == args.Length);
            try
            {
                return m.Invoke(target, args);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        public object CallStatic(string typeFullName, string method, params object[] args)
        {
            var m = Type(typeFullName).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .First(x => x.Name == method && x.GetParameters().Length == args.Length);
            try
            {
                return m.Invoke(null, args);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        public object Get(object target, string field) =>
            target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);

        public ulong DirtyBits(object node)
        {
            var state = State(node);
            var syncVars = state.GetType().GetProperty("SyncVars").GetValue(state);
            return (ulong)syncVars.GetType().GetField("_syncVarDirtyBits", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(syncVars);
        }

        public void Dispose()
        {
            _alc.Unload();
        }
    }

    public static class IlExtensions
    {
        public static string Describe(this Instruction i)
        {
            var operand = i.Operand switch
            {
                null => "",
                Instruction target => $"IL_{target.Offset:x4}",
                MethodReference m => m.FullName,
                FieldReference f => f.FullName,
                TypeReference t => t.FullName,
                string s => $"\"{s}\"",
                _ => i.Operand.ToString(),
            };
            return $"IL_{i.Offset:x4}: {i.OpCode} {operand}".TrimEnd();
        }

        public static string Dump(this MethodDefinition md) =>
            md.FullName + "\n" + string.Join("\n", md.Body.Instructions.Select(i => "  " + i.Describe()));

        public static IEnumerable<MethodReference> Calls(this MethodDefinition md) =>
            md.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt || i.OpCode == OpCodes.Newobj)
                .Select(i => (MethodReference)i.Operand);
    }
}
