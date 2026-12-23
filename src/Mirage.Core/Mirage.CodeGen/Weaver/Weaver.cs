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
                        if (foundType.IsNetworkNode)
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

            // Any Godot Node class that implements INetworkNode is woven like a NetworkBehaviour (RigidBody2D, CharacterBody2D,
            // Area2D, Node2D, ...). NetworkBehaviour itself is excluded: it implements the interfaces by hand.
            var isNetworkNode = isNetworkBehaviour
                || (isMonoBehaviour && !type.Is<NetworkBehaviour>() && type.Implements<INetworkNode>());

            foundTypes.Add(new FoundType(type, isNetworkNode, isMonoBehaviour));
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

                // The first class in the chain that implements INetworkNode without deriving from NetworkBehaviour gets
                // what NetworkBehaviour would have given it as a base class. Done right after that class is processed and
                // before its derived classes, so they can override its methods and call base.
                if (NetworkNodeRootProcessor.IsInterfaceRoot(behaviour))
                {
                    new NetworkNodeRootProcessor(behaviour, logger).Process();
                    modified = true;
                }
            }
            return modified;
        }

        /// <summary>
        /// Returns all base types that are between the type and NetworkBehaviour,
        /// or between the type and the first base class that is not a network node in this module (eg RigidBody2D)
        /// </summary>
        /// <param name="foundType"></param>
        /// <returns></returns>
        private static List<TypeDefinition> FindAllBaseTypes(FoundType foundType)
        {
            var behaviourClasses = new List<TypeDefinition>();

            var module = foundType.TypeDefinition.Module;
            var type = foundType.TypeDefinition;
            while (type != null)
            {
                if (type.Is<NetworkBehaviour>())
                {
                    break;
                }

                // engine types, other assemblies and classes that are not network nodes are not woven
                if (type.Module != module || !type.Implements<INetworkNode>())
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
        /// Derived from NetworkBehaviour, or a Godot Node class that implements INetworkNode
        /// </summary>
        public readonly bool IsNetworkNode;

        public readonly bool IsMonoBehaviour;

        public FoundType(TypeDefinition typeDefinition, bool isNetworkNode, bool isMonoBehaviour)
        {
            TypeDefinition = typeDefinition;
            IsNetworkNode = isNetworkNode;
            IsMonoBehaviour = isMonoBehaviour;
        }

        public override string ToString()
        {
            return TypeDefinition.ToString();
        }
    }
}
