using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Loader;
using Mirage.Logging;

namespace Mirage
{
    public static class GeneratedCode
    {
        private static readonly ILogger logger = LogFactory.GetLogger(typeof(GeneratedCode));

        public const string GENERATED_NAMEPACE = "_MirageGenerated";
        public const string GENERATED_CLASS = "GeneratedNetworkCode";
        public const string INIT_METHOD = "InitReadWriters";
        private static bool hasInit = false;

        public static void Init()
        {
            if (hasInit)
                return;

            var found = false;
            foreach (var assembly in GetCandidateAssemblies())
            {
                Type type;
                try
                {
                    // Direct lookup by name. Unlike GetTypes() this doesn't load every type in the assembly,
                    // so an unrelated type that fails to load (as one in Steamworks.NET 20.2.0 did) can't break it.
                    type = assembly.GetType($"{GENERATED_NAMEPACE}.{GENERATED_CLASS}", throwOnError: false);
                }
                catch (Exception e)
                {
                    logger.LogWarning($"Could not look up {GENERATED_NAMEPACE}.{GENERATED_CLASS} in {assembly.FullName}: {e.Message}");
                    continue;
                }

                if (type == null)
                    continue;

                var method = type.GetMethod(INIT_METHOD, BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (method == null)
                {
                    logger.LogError($"{type.FullName} in {assembly.FullName} has no public static {INIT_METHOD}()");
                    continue;
                }

                if (logger.LogEnabled()) logger.Log($"Init Generated code in {assembly.FullName}");
                method.Invoke(null, null);
                found = true;
            }

            if (!found)
                logger.LogError($"Found no {GENERATED_NAMEPACE}.{GENERATED_CLASS}, so network readers, writers and messages are not registered. Check that the Mirage weaver ran on the game assembly.");

            hasInit = true;
        }

        /// <summary>
        /// Assemblies in the same load context as Mirage.
        /// <para>
        /// Godot loads the game assembly into a collectible load context that is replaced on every editor
        /// hot-reload, so searching the whole AppDomain can also find stale copies from earlier reloads.
        /// </para>
        /// </summary>
        private static IEnumerable<Assembly> GetCandidateAssemblies()
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(GeneratedCode).Assembly);
            return context != null ? context.Assemblies : AppDomain.CurrentDomain.GetAssemblies();
        }
    }
}
