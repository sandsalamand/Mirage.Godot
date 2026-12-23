using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mirage.Weaver;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mirage.CodeGen
{
    public enum ResultType
    {
        Success,
        NoChanges,
        Failed,
    }

    public struct Result
    {
        public ResultType Type;
        public AssemblyDefinition AssemblyDefinition;
        public InMemoryAssembly InMemoryAssembly;
        public List<DiagnosticMessage> Diagnostics;
    }

    /// <summary>
    /// Use as a base class for custom IL weaver. This class will read and write the AssemblyDefinition and return the results.
    /// </summary>
    public abstract class WeaverBase
    {
        public virtual string Name => GetType().FullName;

        public readonly IWeaverLogger logger;
        public readonly WeaverDiagnosticsTimer timer;

        private AssemblyDefinition _assemblyDefinition;

        public WeaverBase(IWeaverLogger logger = null)
        {
            this.logger = logger ?? new WeaverLogger(false);
            timer = new WeaverDiagnosticsTimer(GetType().Name)
            {
                writeToFile = true,
            };
        }

        protected abstract ResultType Process(AssemblyDefinition assembly, CompiledAssembly compiledAssembly);

        public Result Process(CompiledAssembly compiledAssembly, string[] hintDirectories)
        {
            try
            {
                timer.Start(compiledAssembly.Name);

                using (timer.Sample("AssemblyDefinitionFor"))
                {
                    try
                    {
                        _assemblyDefinition = ReadAssembly(compiledAssembly, hintDirectories);
                    }
                    catch (SymbolsNotMatchingException e)
                    {
                        // can happen if a previous weave was interrupted between writing the pdb and the dll
                        return Failed(DiagnosticCodes.SymbolsDoNotMatch, $"{compiledAssembly.PdbPath} does not match {compiledAssembly.Name} ({e.Message}). Rebuild the project.");
                    }
                }

                var result = Process(_assemblyDefinition, compiledAssembly);
                var diagnostics = logger.GetDiagnostics();
                var hasErrors = diagnostics.Any(x => x.DiagnosticType == DiagnosticMessage.Type.Error);

                return new Result
                {
                    Type = hasErrors ? ResultType.Failed : result,
                    AssemblyDefinition = _assemblyDefinition,
                    Diagnostics = diagnostics,
                    // only write the assembly when the whole weave succeeded, a partially woven dll must never be used
                    InMemoryAssembly = result == ResultType.Success && !hasErrors ? Success(compiledAssembly) : null,
                };
            }
            catch (Exception e)
            {
                // this means that Weaver had problems
                // we should never get here unless there is a bug in the implementation
                // for problems with user code, use logger instead of throwing so that multiple errors can be reported to the user.
                return Failed(DiagnosticCodes.InternalError, $"Weaver {Name} failed on {_assemblyDefinition?.Name} because of Exception: {e}");
            }
            finally
            {
                // end in finally incase it return early
                timer?.End();
            }
        }

        private Result Failed(string code, string message)
        {
            var diagnostics = logger.GetDiagnostics();
            diagnostics.Add(new DiagnosticMessage { DiagnosticType = DiagnosticMessage.Type.Error, Code = code, MessageData = message });
            return new Result { Type = ResultType.Failed, Diagnostics = diagnostics };
        }

        private InMemoryAssembly Success(CompiledAssembly compiledAssembly)
        {
            return SymbolWriting.Write(_assemblyDefinition, compiledAssembly.PdbPath, writeSymbols: compiledAssembly.InMemoryAssembly.PdbData != null);
        }

        private static AssemblyDefinition ReadAssembly(CompiledAssembly compiledAssembly, string[] hintDirectories)
        {
            var assemblyResolver = new PostProcessorAssemblyResolver(compiledAssembly, hintDirectories);
            var readerParameters = new ReaderParameters
            {
                AssemblyResolver = assemblyResolver,
                ReflectionImporterProvider = new PostProcessorReflectionImporterProvider(),
                ReadingMode = ReadingMode.Immediate
            };

            var pdbData = compiledAssembly.InMemoryAssembly.PdbData;
            if (pdbData != null)
            {
                readerParameters.ReadSymbols = true;
                readerParameters.SymbolStream = new MemoryStream(pdbData);
                readerParameters.SymbolReaderProvider = new PortablePdbReaderProvider();
            }

            var assemblyDefinition = AssemblyDefinition.ReadAssembly(new MemoryStream(compiledAssembly.InMemoryAssembly.PeData), readerParameters);

            // apparently, it will happen that when we ask to resolve a type that lives inside the MyRuntime.asmdef, and we
            // are also postprocessing MyRuntime.asmdef, type resolving will fail, because we do not actually try to resolve
            // inside the assembly we are processing. Let's make sure we do that, so that we can use postprocessor features inside
            // MyRuntime.asmdef itself as well.
            assemblyResolver.AddAssemblyDefinitionBeingOperatedOn(assemblyDefinition);

            return assemblyDefinition;
        }
    }
}
