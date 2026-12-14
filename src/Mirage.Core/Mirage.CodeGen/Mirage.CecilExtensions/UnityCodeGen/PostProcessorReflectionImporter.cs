using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

namespace Mirage.CodeGen
{
    internal class PostProcessorReflectionImporterProvider : IReflectionImporterProvider
    {
        public IReflectionImporter GetReflectionImporter(ModuleDefinition module)
        {
            return new PostProcessorReflectionImporter(module);
        }
    }
    // original code under MIT Copyright (c) 2021 Unity Technologies
    // https://github.com/Unity-Technologies/com.unity.netcode.gameobjects/blob/472d51b34520e8fb6f0aa43fd56d162c3029e0b0/com.unity.netcode.gameobjects/Editor/CodeGen/PostProcessorReflectionImporter.cs
    internal class PostProcessorReflectionImporter : DefaultReflectionImporter
    {
        private const string SystemPrivateCoreLib = "System.Private.CoreLib";
        private readonly AssemblyNameReference _correctCorlib;
        private readonly ModuleDefinition _mainModule;

        public PostProcessorReflectionImporter(ModuleDefinition module) : base(module)
        {
            _mainModule = module;
            _correctCorlib = module.AssemblyReferences.FirstOrDefault(a => a.Name == "mscorlib" || a.Name == "netstandard" || a.Name == SystemPrivateCoreLib);
        }

        /// <summary>
        /// This is called per Import, so it needs to be fast
        /// </summary>
        /// <param name="name"></param>
        /// <returns></returns>
        public override AssemblyNameReference ImportReference(AssemblyName name)
        {
            if (_correctCorlib != null && name.Name == SystemPrivateCoreLib)
            {
                return _correctCorlib;
            }

            if (TryImportFast(name, out var reference))
            {
                return reference;
            }

            return base.ImportReference(name);
        }

        /// <summary>
        /// Tries to import a reference faster than the base method does
        /// </summary>
        /// <param name="name"></param>
        /// <param name="assembly_reference"></param>
        /// <returns>false if referene failed to be found</returns>
        private bool TryImportFast(AssemblyName name, out AssemblyNameReference assembly_reference)
        {
            // getting full name is expensive
            // we cant cache it because the AssemblyName object might be different each time (different hashcode)
            // we can get it once before the loop instead of inside the loop, like in DefaultImporter:
            // https://github.com/jbevain/cecil/blob/0.10/Mono.Cecil/Import.cs#L335
            var fullName = name.FullName;

            var references = module.AssemblyReferences;
            for (var i = 0; i < references.Count; i++)
            {
                var reference = references[i];
                if (fullName == reference.FullName)
                {
                    assembly_reference = reference;
                    return true;
                }
            }

            assembly_reference = null;
            return false;
        }


        public override TypeReference ImportReference(Type type, IGenericParameterProvider context)
        {
            if (TryGetMirageType(type, out var mirageType))
            {
                return mirageType;
            }

            return base.ImportReference(type, context);
        }
        /// <summary>
        /// Maps a method from the Mirage.Godot assembly the weaver was compiled against to the matching
        /// method in the module being woven (the game compiles its own copy of Mirage).
        /// <para>
        /// The match is by name, generic arity and parameter type names, even when there is only one candidate:
        /// if the two copies of Mirage have drifted apart we must fail here, instead of emitting a call with the wrong arguments.
        /// </para>
        /// </summary>
        public override MethodReference ImportReference(MethodBase method, IGenericParameterProvider context)
        {
            if (TryGetMirageType(method.DeclaringType, out var mirageType))
            {
                // compare against the open definition, so generic parameters have the same names on both sides (T vs T, not Int32 vs T)
                var definition = GetOpenDefinition(method);
                var match = FindMatchingMethod(mirageType, definition);

                // constructed generic method, eg SyncVarEqual<int> or RegisterRequest<object>:
                // return an instance with the same type arguments, not the open definition
                if (method.IsGenericMethod && !method.IsGenericMethodDefinition)
                {
                    var instance = new GenericInstanceMethod(match);
                    foreach (var argument in method.GetGenericArguments())
                        instance.GenericArguments.Add(ImportReference(argument, context));
                    return instance;
                }

                return match;
            }

            return base.ImportReference(method, context);
        }

        private static MethodBase GetOpenDefinition(MethodBase method)
        {
            var declaringType = method.DeclaringType;
            if (declaringType != null && declaringType.IsConstructedGenericType)
                method = MethodBase.GetMethodFromHandle(method.MethodHandle, declaringType.GetGenericTypeDefinition().TypeHandle);

            if (method is MethodInfo info && info.IsGenericMethod && !info.IsGenericMethodDefinition)
                method = info.GetGenericMethodDefinition();

            return method;
        }

        private static MethodDefinition FindMatchingMethod(TypeDefinition mirageType, MethodBase method)
        {
            var parameters = method.GetParameters();
            var genericArity = method.IsGenericMethod ? method.GetGenericArguments().Length : 0;
            var candidates = mirageType.GetMethods(method.Name);

            MethodDefinition match = null;
            foreach (var candidate in candidates)
            {
                if (candidate.Parameters.Count != parameters.Length)
                    continue;
                if (candidate.GenericParameters.Count != genericArity)
                    continue;
                if (candidate.IsStatic != method.IsStatic)
                    continue;

                var allParamsMatch = true;
                for (var i = 0; i < parameters.Length; i++)
                {
                    if (parameters[i].ParameterType.Name != candidate.Parameters[i].ParameterType.Name)
                    {
                        allParamsMatch = false;
                        break;
                    }
                }

                if (!allParamsMatch)
                    continue;

                if (match != null)
                    throw new Exception($"Multiple methods with the same params. type={method.DeclaringType.FullName} method={method.Name}");

                match = candidate;
            }

            if (match == null)
            {
                var wanted = $"{method.Name}({string.Join(", ", parameters.Select(p => p.ParameterType.Name))})";
                var found = candidates.Length == 0
                    ? "no method with that name"
                    : string.Join("; ", candidates.Select(c => $"{c.Name}({string.Join(", ", c.Parameters.Select(p => p.ParameterType.Name))})"));
                throw new Exception($"Failed to find method {mirageType.FullName}.{wanted} in {mirageType.Module.Name}. Found: {found}. " +
                    "The Mirage runtime compiled into this assembly does not match the Mirage.Godot copy the weaver was built against.");
            }

            return match;
        }
        public override FieldReference ImportReference(FieldInfo field, IGenericParameterProvider context)
        {
            if (TryGetMirageType(field.DeclaringType, out var mirageType))
            {
                var fieldRef = mirageType.GetField(field.Name);
                if (fieldRef == null)
                    throw new Exception($"Failed to find field {mirageType.FullName}.{field.Name} in {mirageType.Module.Name}. " +
                        "The Mirage runtime compiled into this assembly does not match the Mirage.Godot copy the weaver was built against.");
                return fieldRef;
            }

            return base.ImportReference(field, context);
        }

        private bool TryGetMirageType(Type type, out TypeDefinition mirageType)
        {
            if (type.Assembly.FullName == "Mirage.Godot" || type.Assembly.FullName.StartsWith("Mirage.Godot,"))
            {
                mirageType = _mainModule.GetType(type.Namespace, type.Name);
                if (mirageType == null)
                    throw new Exception($"Failed to find type in Mirage.Godot. type={type.FullName}");
                return true;
            }

            mirageType = null;
            return false;
        }
    }
}
