using System.Collections.Generic;
using System.Linq;
using Mirage.CodeGen;
using Mono.Cecil;

namespace Mirage.Weaver
{
    /// <summary>
    /// Checks that the Mirage runtime inside the assembly being woven has every type and member the weaver was compiled against.
    /// <para>
    /// The weaver is compiled against a copy of the runtime (Mirage.Godot.csproj), but at weave time
    /// <see cref="PostProcessorReflectionImporter"/> resolves everything by name in the woven assembly, which contains
    /// its own (vendored, possibly modified) copy of the runtime. When the two copies drift, the import fails deep inside
    /// a processor or, worse, picks the wrong overload. This check runs first and names every gap.
    /// </para>
    /// <para>
    /// The contract is read from the weaver's own metadata (its TypeRefs and MemberRefs into Mirage.Godot), so it can't go stale.
    /// Only names and parameter counts are compared.
    /// </para>
    /// </summary>
    public static class RuntimeContract
    {
        private const string RuntimeAssemblyName = "Mirage.Godot";

        public static void Check(ModuleDefinition target, IWeaverLogger logger)
        {
            var missing = FindMissing(target);
            if (missing.Count == 0)
                return;

            logger.Report(DiagnosticMessage.Type.Warning, DiagnosticCodes.RuntimeContract,
                $"The Mirage runtime in {target.Assembly.Name.Name} differs from the copy the weaver was built against ({missing.Count} missing): {string.Join(", ", missing)}. " +
                "Weaving fails if it needs one of these. Keep the weaver's Mirage.Godot sources in sync with the game's vendored runtime.", null, null);
        }

        public static List<string> FindMissing(ModuleDefinition target)
        {
            var missing = new List<string>();
            var weaverPath = typeof(RuntimeContract).Assembly.Location;
            using (var weaver = ModuleDefinition.ReadModule(weaverPath))
            {
                var runtimeRef = weaver.AssemblyReferences.FirstOrDefault(a => a.Name == RuntimeAssemblyName);
                if (runtimeRef == null)
                    return missing;

                var resolved = new Dictionary<string, TypeDefinition>();
                foreach (var typeRef in weaver.GetTypeReferences())
                {
                    if (!IsFromRuntime(typeRef, runtimeRef))
                        continue;
                    var name = typeRef.FullName;
                    var td = target.GetType(name);
                    resolved[name] = td;
                    if (td == null)
                        missing.Add(name);
                }

                foreach (var memberRef in weaver.GetMemberReferences())
                {
                    if (!(memberRef.DeclaringType is TypeReference declaring) || declaring.IsGenericInstance || !IsFromRuntime(declaring, runtimeRef))
                        continue;
                    if (!resolved.TryGetValue(declaring.FullName, out var td) || td == null)
                        continue; // already reported as a missing type

                    var found = memberRef is MethodReference method
                        ? td.Methods.Any(m => m.Name == method.Name && m.Parameters.Count == method.Parameters.Count)
                        : td.Fields.Any(f => f.Name == memberRef.Name);
                    if (!found)
                        missing.Add($"{declaring.FullName}::{memberRef.Name}" + (memberRef is MethodReference mr ? $"({mr.Parameters.Count} params)" : ""));
                }
            }
            return missing.Distinct().ToList();
        }

        private static bool IsFromRuntime(TypeReference type, AssemblyNameReference runtimeRef)
        {
            while (type.DeclaringType != null)
                type = type.DeclaringType;
            return type.Scope is AssemblyNameReference scope && scope.Name == runtimeRef.Name;
        }
    }
}
