using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MetadataReaderProvider = System.Reflection.Metadata.MetadataReaderProvider;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Mirage.Weaver;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mirage.CodeGen
{
    /// <summary>
    /// Writes the woven assembly and its portable PDB so that debuggers treat them exactly like compiler output:
    /// <list type="bullet">
    /// <item>The CodeView entry records the full path of the PDB (Cecil records a bare file name when writing to a MemoryStream).
    /// Godot loads assemblies from a stream, so a debugger that looks symbols up by that path can't find them otherwise.</item>
    /// <item>A PdbChecksum entry (SHA256 over the PDB with its ID zeroed) is added, as Roslyn does. Cecil 0.11.4 drops it.</item>
    /// <item>The MVID, and with it the PDB ID, is derived from the woven content, so two different weaves of the same
    /// compiler output never share a PDB ID (symbol caches key on it).</item>
    /// </list>
    /// </summary>
    public static class SymbolWriting
    {
        private const ImageDebugType PdbChecksumType = (ImageDebugType)19;
        private const string ChecksumAlgorithm = "SHA256";
        private const int ChecksumSize = 32;

        public static InMemoryAssembly Write(AssemblyDefinition assembly, string pdbPath, bool writeSymbols)
        {
            var pe = new MemoryStream();
            if (!writeSymbols)
            {
                assembly.Write(pe, new WriterParameters { DeterministicMvid = true });
                return new InMemoryAssembly(pe.ToArray(), null);
            }

            var pdb = new MemoryStream();
            var writerParameters = new WriterParameters
            {
                SymbolWriterProvider = new PathFixingPortablePdbWriterProvider(pdbPath),
                SymbolStream = pdb,
                WriteSymbols = true,
                DeterministicMvid = true,
            };
            assembly.Write(pe, writerParameters);

            var peBytes = pe.ToArray();
            var pdbBytes = pdb.ToArray();
            PatchPdbChecksum(peBytes, pdbBytes);
            return new InMemoryAssembly(peBytes, pdbBytes);
        }

        /// <summary>
        /// Fills in the PdbChecksum placeholder now that the PDB is complete. The entry has a fixed size, so this only overwrites 32 bytes.
        /// </summary>
        private static void PatchPdbChecksum(byte[] peBytes, byte[] pdbBytes)
        {
            int idOffset;
            using (var provider = MetadataReaderProvider.FromPortablePdbImage(System.Collections.Immutable.ImmutableArray.Create(pdbBytes)))
            {
                idOffset = provider.GetMetadataReader().DebugMetadataHeader.IdStartOffset;
            }

            var copy = (byte[])pdbBytes.Clone();
            Array.Clear(copy, idOffset, 20);
            byte[] checksum;
            using (var sha = SHA256.Create())
                checksum = sha.ComputeHash(copy);

            using (var peReader = new PEReader(new MemoryStream(peBytes)))
            {
                foreach (var entry in peReader.ReadDebugDirectory())
                {
                    if (entry.Type != DebugDirectoryEntryType.PdbChecksum)
                        continue;

                    var offset = entry.DataPointer + ChecksumAlgorithm.Length + 1;
                    if (entry.DataSize != ChecksumAlgorithm.Length + 1 + ChecksumSize)
                        throw new InvalidOperationException($"Unexpected PdbChecksum entry size {entry.DataSize}");
                    Buffer.BlockCopy(checksum, 0, peBytes, offset, ChecksumSize);
                    return;
                }
            }
            throw new InvalidOperationException("PdbChecksum debug directory entry was not written");
        }

        private sealed class PathFixingPortablePdbWriterProvider : ISymbolWriterProvider
        {
            private readonly string _pdbPath;
            private readonly PortablePdbWriterProvider _inner = new PortablePdbWriterProvider();

            public PathFixingPortablePdbWriterProvider(string pdbPath) => _pdbPath = pdbPath;

            public ISymbolWriter GetSymbolWriter(ModuleDefinition module, string fileName) => new PathFixingSymbolWriter(_inner.GetSymbolWriter(module, fileName), _pdbPath);
            public ISymbolWriter GetSymbolWriter(ModuleDefinition module, Stream symbolStream) => new PathFixingSymbolWriter(_inner.GetSymbolWriter(module, symbolStream), _pdbPath);
        }

        private sealed class PathFixingSymbolWriter : ISymbolWriter
        {
            private readonly ISymbolWriter _inner;
            private readonly string _pdbPath;

            public PathFixingSymbolWriter(ISymbolWriter inner, string pdbPath)
            {
                _inner = inner;
                _pdbPath = pdbPath;
            }

            public ISymbolReaderProvider GetReaderProvider() => _inner.GetReaderProvider();
            public void Write(MethodDebugInformation info) => _inner.Write(info);
            public void Write(ICustomDebugInformationProvider provider) => _inner.Write(provider);
            public void Write() => _inner.Write();
            public void Dispose() => _inner.Dispose();

            public ImageDebugHeader GetDebugHeader()
            {
                var header = _inner.GetDebugHeader();
                var entries = new List<ImageDebugHeaderEntry>();
                foreach (var entry in header.Entries)
                {
                    if (entry.Directory.Type == ImageDebugType.CodeView && !string.IsNullOrEmpty(_pdbPath))
                        entries.Add(WithPath(entry, _pdbPath));
                    else if (entry.Directory.Type != PdbChecksumType)
                        entries.Add(entry);
                }

                // placeholder, filled in by PatchPdbChecksum once the pdb has been written
                var data = new byte[ChecksumAlgorithm.Length + 1 + ChecksumSize];
                Encoding.ASCII.GetBytes(ChecksumAlgorithm, 0, ChecksumAlgorithm.Length, data, 0);
                var directory = new ImageDebugDirectory
                {
                    Type = PdbChecksumType,
                    MajorVersion = 1,
                    MinorVersion = 0,
                    TimeDateStamp = 0,
                    SizeOfData = data.Length,
                };
                entries.Add(new ImageDebugHeaderEntry(directory, data));
                return new ImageDebugHeader(entries.ToArray());
            }

            /// <summary>
            /// CodeView (RSDS) data: signature (4) + guid (16) + age (4) + utf8 path + null
            /// </summary>
            private static ImageDebugHeaderEntry WithPath(ImageDebugHeaderEntry entry, string path)
            {
                var pathBytes = Encoding.UTF8.GetBytes(path);
                var data = new byte[24 + pathBytes.Length + 1];
                Buffer.BlockCopy(entry.Data, 0, data, 0, 24);
                Buffer.BlockCopy(pathBytes, 0, data, 24, pathBytes.Length);
                var directory = entry.Directory;
                directory.SizeOfData = data.Length;
                return new ImageDebugHeaderEntry(directory, data);
            }
        }
    }

    public static class AssemblyWriter
    {
        /// <summary>
        /// Replaces the dll (and pdb) with the woven bytes. Each file is written to a temp file in the same folder and then
        /// renamed over the original, which is atomic on the same file system. The pdb goes first and the dll last,
        /// so the dll is the commit point: an interrupted write leaves an unwoven dll, which the next build weaves again.
        /// </summary>
        public static void WriteInPlace(InMemoryAssembly woven, string dllPath, string pdbPath)
        {
            if (pdbPath != null && woven.PdbData != null)
                Replace(pdbPath, woven.PdbData);
            Replace(dllPath, woven.PeData);
        }

        private static void Replace(string path, byte[] bytes)
        {
            var temp = path + ".mirage-tmp";
            File.WriteAllBytes(temp, bytes);
            // On Windows the rename fails while another process has the file open without FILE_SHARE_DELETE
            // (eg a debugger or virus scanner holding the pdb). Retry briefly before giving up, like the compiler would have to.
            IORetry.Retry(() => File.Move(temp, path, overwrite: true),
                (e, left) => Console.WriteLine($"Mirage weaver: {Path.GetFileName(path)} is in use ({e.Message}), retrying {left} more times"),
                retryCount: 5, waitMs: 500);
        }
    }
}
