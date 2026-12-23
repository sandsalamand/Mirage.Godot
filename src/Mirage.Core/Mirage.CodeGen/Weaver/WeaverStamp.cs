using System.Linq;
using Mono.Cecil;

namespace Mirage.Weaver
{
    /// <summary>
    /// Marks a woven assembly with <c>[assembly: AssemblyMetadata("Mirage.Weaver", "&lt;weaver id&gt;")]</c>.
    /// <para>
    /// The weaver id is the MVID of the weaver assembly, which the (deterministic) compiler changes whenever the
    /// weaver's code changes. This is the marker the weaver trusts: MSBuild's own marker file only says "this target
    /// ran", while the stamp says which weaver produced the IL that is actually in the file.
    /// </para>
    /// </summary>
    public static class WeaverStamp
    {
        private const string Key = "Mirage.Weaver";
        private const string AttributeNamespace = "System.Reflection";
        private const string AttributeName = "AssemblyMetadataAttribute";

        public static readonly string Current = typeof(WeaverStamp).Assembly.ManifestModule.ModuleVersionId.ToString();

        public static string Read(AssemblyDefinition assembly)
        {
            foreach (var attribute in assembly.CustomAttributes)
            {
                if (attribute.AttributeType.Namespace != AttributeNamespace || attribute.AttributeType.Name != AttributeName)
                    continue;
                if (attribute.ConstructorArguments.Count == 2 && (attribute.ConstructorArguments[0].Value as string) == Key)
                    return attribute.ConstructorArguments[1].Value as string;
            }
            return null;
        }

        public static void Write(AssemblyDefinition assembly)
        {
            var module = assembly.MainModule;
            var typeSystem = module.TypeSystem;

            // reference the attribute through the module's own core library (System.Runtime for SDK projects),
            // instead of importing it from the weaver's runtime which would add a System.Private.CoreLib reference
            var attributeType = new TypeReference(AttributeNamespace, AttributeName, module, typeSystem.CoreLibrary);
            var ctor = new MethodReference(".ctor", typeSystem.Void, attributeType) { HasThis = true };
            ctor.Parameters.Add(new ParameterDefinition(typeSystem.String));
            ctor.Parameters.Add(new ParameterDefinition(typeSystem.String));

            var attribute = new CustomAttribute(ctor);
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(typeSystem.String, Key));
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(typeSystem.String, Current));

            // remove a stale stamp, if any, so there is only ever one
            foreach (var old in assembly.CustomAttributes.Where(a => a.AttributeType.Name == AttributeName && a.ConstructorArguments.Count == 2 && (a.ConstructorArguments[0].Value as string) == Key).ToList())
                assembly.CustomAttributes.Remove(old);
            assembly.CustomAttributes.Add(attribute);
        }
    }
}
