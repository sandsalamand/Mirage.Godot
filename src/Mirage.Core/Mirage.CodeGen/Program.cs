using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Mirage.CodeGen;

namespace Mirage.Weaver
{
    /// <summary>
    /// Command line entry point.
    /// <para>
    /// Usage: <c>Mirage.CodeGen &lt;assembly.dll&gt; [--pdb &lt;path&gt;] [--references-file &lt;file&gt;] [--reference &lt;path&gt;]... [hint directories...]</c>
    /// </para>
    /// <para>
    /// The assembly is woven in place. The DLL and PDB are written to temporary files next to the originals
    /// and then renamed over them, so a failed or interrupted weave never leaves a half-written file behind.
    /// Nothing is written when the weave logs an error.
    /// </para>
    /// <para>
    /// Diagnostics are printed in the canonical MSBuild format (<c>file(line,col): error MIR1234: text</c>), so
    /// MSBuild's Exec task turns them into real build errors that Rider, the Godot MSBuild panel and the
    /// command line can show with a clickable location.
    /// </para>
    /// <para>
    /// Exit codes: 0 = woven, or already woven by this weaver build. 1 = failed, and at least one canonical error was printed.
    /// Any other code means the process itself failed (eg the .NET runtime could not start it).
    /// </para>
    /// </summary>
    internal class Program
    {
        private static int Main(string[] argsArray)
        {
            // MSBuild's Exec reads our output as UTF-8 (UseUtf8Encoding="Always" in Mirage.Weaver.targets). Without this,
            // Windows would print non-ASCII file paths in the OEM code page and the error locations would not match.
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            try
            {
                return Run(argsArray);
            }
            catch (Exception e)
            {
                // a crash inside the weaver itself, not a problem with user code
                Console.WriteLine(Diagnostics.FormatNoLocation(DiagnosticMessage.Type.Error, DiagnosticCodes.InternalError, $"Mirage weaver crashed: {Diagnostics.OneLine(e.ToString())}"));
                return 1;
            }
        }

        private static int Run(string[] argsArray)
        {
            var options = Options.Parse(argsArray);
            if (options == null)
            {
                Console.WriteLine(Diagnostics.FormatNoLocation(DiagnosticMessage.Type.Error, DiagnosticCodes.BadArguments, "Usage: Mirage.CodeGen <assembly.dll> [--pdb <path>] [--references-file <file>] [--reference <path>]... [hint directories...]"));
                return 1;
            }

            var stopwatch = Stopwatch.StartNew();
            var dllPath = Path.GetFullPath(options.AssemblyPath);
            // MSBuild passes --pdb or --no-pdb explicitly, so a stale pdb from an earlier build with symbols is never picked up.
            // Without either flag, fall back to the pdb next to the dll (old command line).
            string pdbPath = null;
            if (!options.NoPdb)
            {
                pdbPath = !string.IsNullOrEmpty(options.PdbPath) ? Path.GetFullPath(options.PdbPath) : Path.ChangeExtension(dllPath, ".pdb");
                if (!File.Exists(pdbPath))
                    pdbPath = null; // DebugType=None (Godot export without debug symbols) or embedded symbols
            }

            var hints = new List<string> { Path.GetDirectoryName(dllPath) };
            hints.AddRange(options.HintDirectories);

            var compiledAssembly = new CompiledAssembly(dllPath, pdbPath, options.References.ToArray(), new string[0]);
            var weaverLogger = new WeaverLogger(false);
            var weaver = new Weaver(weaverLogger);
            var result = weaver.Process(compiledAssembly, hints.ToArray());

            var hasErrors = PrintDiagnostics(result.Diagnostics);

            if (hasErrors || result.Type == ResultType.Failed)
            {
                // never write a partially woven assembly. The input files are left untouched,
                // so the next build tries again and reports the same errors.
                if (!hasErrors)
                    Console.WriteLine(Diagnostics.FormatNoLocation(DiagnosticMessage.Type.Error, DiagnosticCodes.InternalError, $"Mirage weaver failed on {compiledAssembly.Name} without reporting an error"));
                return 1;
            }

            if (result.Type == ResultType.NoChanges)
            {
                Console.WriteLine($"Mirage weaver: {compiledAssembly.Name} is already woven by this weaver build, nothing to do");
                return 0;
            }

            AssemblyWriter.WriteInPlace(result.InMemoryAssembly, dllPath, pdbPath);
            Console.WriteLine($"Mirage weaver: wove {compiledAssembly.Name} in {stopwatch.ElapsedMilliseconds} ms");
            return 0;
        }

        private static bool PrintDiagnostics(List<DiagnosticMessage> diagnostics)
        {
            var hasErrors = false;
            foreach (var message in diagnostics)
            {
                Console.WriteLine(Diagnostics.Format(message));
                if (message.DiagnosticType == DiagnosticMessage.Type.Error)
                    hasErrors = true;
            }
            return hasErrors;
        }

        private class Options
        {
            public string AssemblyPath;
            public string PdbPath;
            public bool NoPdb;
            public readonly List<string> References = new List<string>();
            public readonly List<string> HintDirectories = new List<string>();

            public static Options Parse(string[] args)
            {
                var options = new Options();
                for (var i = 0; i < args.Length; i++)
                {
                    var arg = args[i];
                    switch (arg)
                    {
                        case "-force":
                        case "--force":
                            // kept for compatibility with old build scripts. The reference check it skipped is gone.
                            break;
                        case "--pdb":
                            options.PdbPath = args[++i];
                            break;
                        case "--no-pdb":
                            options.NoPdb = true;
                            break;
                        case "--reference":
                            options.References.Add(args[++i]);
                            break;
                        case "--references-file":
                            options.References.AddRange(File.ReadAllLines(args[++i]).Select(l => l.Trim()).Where(l => l.Length > 0));
                            break;
                        default:
                            if (arg.StartsWith("-"))
                                return null;
                            if (options.AssemblyPath == null)
                                options.AssemblyPath = arg;
                            else
                                options.HintDirectories.Add(arg);
                            break;
                    }
                }
                return options.AssemblyPath == null ? null : options;
            }
        }
    }

    public class CompiledAssembly
    {
        public CompiledAssembly(string dllPath, string pdbPath, string[] references, string[] defines)
        {
            Name = Path.GetFileName(dllPath);
            PdbPath = pdbPath;
            var peData = File.ReadAllBytes(dllPath);
            var pdbData = pdbPath != null ? File.ReadAllBytes(pdbPath) : null;
            InMemoryAssembly = new InMemoryAssembly(peData, pdbData);
            References = references;
            Defines = defines;
        }

        public readonly InMemoryAssembly InMemoryAssembly;

        public readonly string Name;
        /// <summary>Full path of the sidecar PDB, or null when the assembly was built without one</summary>
        public readonly string PdbPath;
        /// <summary>Full paths (or file names) of the assemblies the compiler referenced</summary>
        public readonly string[] References;
        public readonly string[] Defines;
    }
    public class InMemoryAssembly
    {
        public InMemoryAssembly(byte[] peData, byte[] pdbData)
        {
            PeData = peData;
            PdbData = pdbData;
        }

        public readonly byte[] PeData;
        /// <summary>null when there are no symbols</summary>
        public readonly byte[] PdbData;
    }
}
