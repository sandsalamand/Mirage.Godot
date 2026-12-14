using System;
using System.Collections.Generic;
using Godot;
using Mirage.CodeGen;
using Mono.Cecil;
using ConditionalAttribute = System.Diagnostics.ConditionalAttribute;

namespace Mirage.Weaver
{
    /// <summary>
    /// Weaves an Assembly
    /// <para>
    /// Debug Defines:<br />
    /// - <c>WEAVER_DEBUG_LOGS</c><br />
    /// - <c>WEAVER_DEBUG_TIMER</c><br />
    /// </para>
    /// </summary>
    public class Weaver : WeaverBase
    {
        private Readers readers;
        private Writers writers;
        private PropertySiteProcessor propertySiteProcessor;

        [Conditional("WEAVER_DEBUG_LOGS")]
        public static void DebugLog(TypeDefinition td, string message)
        {
            Console.WriteLine($"Weaver[{td.Name}] {message}");
        }

        private static void Log(string msg)
        {
            Console.WriteLine($"[Weaver] {msg}");
        }

        public Weaver(IWeaverLogger logger) : base(logger) { }

        protected override ResultType Process(AssemblyDefinition assembly, CompiledAssembly compiledAssembly)
        {
            Log($"Starting weaver on {compiledAssembly.Name}");
            try
            {
                var module = assembly.MainModule;
                var stamp = WeaverStamp.Read(assembly);
                if (stamp != null || module.HasGeneratedClass())
                {
                    // the in-place weave in MSBuild skips assemblies it already wove, so this only happens when the
                    // incremental marker was lost. Same weaver build: nothing to do. Different build: the output would be
                    // woven twice (or by an old weaver), so ask for a rebuild instead of guessing.
                    if (stamp == WeaverStamp.Current)
                        return ResultType.NoChanges;

                    var by = stamp == null ? "an older Mirage weaver" : $"a different Mirage weaver build ({stamp})";
                    logger.Report(DiagnosticMessage.Type.Error, DiagnosticCodes.AlreadyWovenByOtherWeaver,
                        $"{compiledAssembly.Name} was already woven by {by}. Rebuild the project so the weaver gets fresh compiler output.", null, null);
                    return ResultType.Failed;
                }

                using (timer.Sample("RuntimeContract"))
                {
                    RuntimeContract.Check(module, logger);
                }

                readers = new Readers(module, logger);
                writers = new Writers(module, logger);
                propertySiteProcessor = new PropertySiteProcessor(logger);
                var rwProcessor = new ReaderWriterProcessor(module, readers, writers, logger);

                var modified = false;
                using (timer.Sample("ReaderWriterProcessor"))
                {
                    modified = rwProcessor.Process();
                }

                var foundTypes = FindAllClasses(module);

                using (timer.Sample("AttributeProcessor"))
                {
                    var attributeProcessor = new AttributeProcessor(module, logger);
                    modified |= attributeProcessor.ProcessTypes(foundTypes);
                }

                using (timer.Sample("WeaveNetworkBehavior"))
                {
                    foreach (var foundType in foundTypes)
                    {
                        if (foundType.IsNetworkBehaviour)
                            modified |= WeaveNetworkBehavior(foundType);
                    }
                }

                if (modified)
                {
                    using (timer.Sample("propertySiteProcessor"))
                    {
                        propertySiteProcessor.Process(module);
                    }

                    using (timer.Sample("InitializeReaderAndWriters"))
                    {
                        rwProcessor.InitializeReaderAndWriters();
                    }
                }

                WeaverStamp.Write(assembly);
                return ResultType.Success;
            }
            catch (Exception e)
            {
                // a bug in the weaver, not in user code. The message includes the stack trace (folded to one line by the formatter)
                logger.Report(DiagnosticMessage.Type.Error, DiagnosticCodes.InternalError, $"Mirage weaver crashed on {compiledAssembly.Name}: {e}", null, null);
                return ResultType.Failed;
            }
            finally
            {
                Log($"Finished weaver on {compiledAssembly.Name}");
            }
        }

        private IReadOnlyList<FoundType> FindAllClasses(ModuleDefinition module)
        {
            using (timer.Sample("FindAllClasses"))
            {
                var foundTypes = new List<FoundType>();
                foreach (var type in module.Types)
                {
                    ProcessTypeAndNested(type, foundTypes);
                }

                return foundTypes;
            }
        }

        private void ProcessTypeAndNested(TypeDefinition type, List<FoundType> foundTypes)
        {
            ProcessType(type, foundTypes);

            // nested types at any depth, eg Outer.Middle.MyBehaviour
            foreach (var nested in type.NestedTypes)
            {
                ProcessTypeAndNested(nested, foundTypes);
            }
        }

        private void ProcessType(TypeDefinition type, List<FoundType> foundTypes)
        {
            if (!type.IsClass) return;

            var parent = type.BaseType;
            var isNetworkBehaviour = false;
            var isMonoBehaviour = false;
            while (parent != null)
            {
                if (parent.Is<NetworkBehaviour>())
                {
                    isNetworkBehaviour = true;
                    isMonoBehaviour = true;
                    break;
                }
                if (parent.Is<Node>())
                {
                    isMonoBehaviour = true;
                    break;
                }

                parent = parent.TryResolveParent();
            }

            foundTypes.Add(new FoundType(type, isNetworkBehaviour, isMonoBehaviour));
        }

        private bool WeaveNetworkBehavior(FoundType foundType)
        {
            var behaviourClasses = FindAllBaseTypes(foundType);

            var modified = false;
            // process this and base classes from parent to child order
            for (var i = behaviourClasses.Count - 1; i >= 0; i--)
            {
                var behaviour = behaviourClasses[i];
                if (NetworkBehaviourProcessor.WasProcessed(behaviour)) { continue; }

                modified |= new NetworkBehaviourProcessor(behaviour, readers, writers, propertySiteProcessor, logger).Process();
            }
            return modified;
        }

        /// <summary>
        /// Returns all base types that are between the type and NetworkBehaviour
        /// </summary>
        /// <param name="foundType"></param>
        /// <returns></returns>
        private static List<TypeDefinition> FindAllBaseTypes(FoundType foundType)
        {
            var behaviourClasses = new List<TypeDefinition>();

            var type = foundType.TypeDefinition;
            while (type != null)
            {
                if (type.Is<NetworkBehaviour>())
                {
                    break;
                }

                behaviourClasses.Add(type);
                type = type.BaseType.TryResolve();
            }

            return behaviourClasses;
        }
    }

    public class FoundType
    {
        public readonly TypeDefinition TypeDefinition;

        /// <summary>
        /// Is Derived From NetworkBehaviour
        /// </summary>
        public readonly bool IsNetworkBehaviour;

        public readonly bool IsMonoBehaviour;

        public FoundType(TypeDefinition typeDefinition, bool isNetworkBehaviour, bool isMonoBehaviour)
        {
            TypeDefinition = typeDefinition;
            IsNetworkBehaviour = isNetworkBehaviour;
            IsMonoBehaviour = isMonoBehaviour;
        }

        public override string ToString()
        {
            return TypeDefinition.ToString();
        }
    }
}
