using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mirage.CodeGen
{
    /// <summary>
    /// Stable codes for weaver diagnostics. MIR0xxx = weaver/pipeline problems, MIR1xxx = errors in user code, MIR2xxx = warnings.
    /// </summary>
    public static class DiagnosticCodes
    {
        public const string InternalError = "MIR0001";
        public const string AlreadyWovenByOtherWeaver = "MIR0002";
        public const string SymbolsDoNotMatch = "MIR0003";
        public const string BadArguments = "MIR0004";

        public const string UserError = "MIR1000";
        public const string SerializeFunction = "MIR1001";
        public const string NetworkBehaviour = "MIR1002";
        public const string SyncVar = "MIR1003";
        public const string Rpc = "MIR1004";
        public const string ValueSerializer = "MIR1005";

        public const string Warning = "MIR2000";
        public const string RuntimeContract = "MIR2001";

        public static string ForException(Exception exception)
        {
            // walk up the hierarchy so subclasses (eg HookMethodException : SyncVarException) get their family code
            for (var type = exception.GetType(); type != null; type = type.BaseType)
            {
                switch (type.Name)
                {
                    case "SerializeFunctionException": return SerializeFunction;
                    case "NetworkBehaviourException": return NetworkBehaviour;
                    case "SyncVarException": return SyncVar;
                    case "RpcException": return Rpc;
                    case "ValueSerializerException": return ValueSerializer;
                }
            }
            return UserError;
        }
    }

    /// <summary>
    /// Formats diagnostics in the canonical MSBuild format so the Exec task logs them as real errors and warnings
    /// with file, line and column. See https://learn.microsoft.com/visualstudio/msbuild/msbuild-diagnostic-format-for-tasks
    /// </summary>
    public static class Diagnostics
    {
        public const string Origin = "Mirage.CodeGen";

        public static string Format(DiagnosticMessage message)
        {
            var text = OneLine(message.MessageData);
            if (!string.IsNullOrEmpty(message.Member) && !text.Contains(message.Member))
                text += $" [at {message.Member}]";

            var category = message.DiagnosticType == DiagnosticMessage.Type.Error ? "error" : "warning";
            var code = message.Code ?? (message.DiagnosticType == DiagnosticMessage.Type.Error ? DiagnosticCodes.UserError : DiagnosticCodes.Warning);

            var sp = message.SequencePoint;
            if (sp != null && !sp.IsHidden && sp.Document != null && !string.IsNullOrEmpty(sp.Document.Url))
            {
                var location = sp.EndLine > 0
                    ? $"({sp.StartLine},{sp.StartColumn},{sp.EndLine},{sp.EndColumn})"
                    : $"({sp.StartLine},{sp.StartColumn})";
                return $"{sp.Document.Url}{location}: {category} {code}: {text}";
            }

            return $"{Origin} : {category} {code}: {text}";
        }

        public static string FormatNoLocation(DiagnosticMessage.Type type, string code, string text)
        {
            return Format(new DiagnosticMessage { DiagnosticType = type, Code = code, MessageData = text });
        }

        /// <summary>
        /// MSBuild only parses the first line of a canonical message, so multi-line text (eg stack traces) is folded into one line
        /// </summary>
        public static string OneLine(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            return string.Join(" | ", text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
        }
    }

    /// <summary>
    /// Finds a source location for a member when the caller didn't supply a sequence point.
    /// Uses only the portable PDB (sequence points), so it returns null for assemblies without symbols.
    /// </summary>
    public static class SourceLocator
    {
        public static SequencePoint Find(MemberReference member)
        {
            try
            {
                switch (member)
                {
                    case MethodReference method:
                        return FirstVisible(method as MethodDefinition ?? method.Resolve());
                    case FieldReference field:
                        return ForField(field as FieldDefinition ?? field.Resolve());
                    case PropertyDefinition property:
                        return FirstVisible(property.GetMethod) ?? FirstVisible(property.SetMethod) ?? ForType(property.DeclaringType);
                    case EventDefinition evt:
                        return FirstVisible(evt.AddMethod) ?? ForType(evt.DeclaringType);
                    case TypeReference type:
                        return ForType(type as TypeDefinition ?? type.Resolve());
                }
            }
            catch (Exception)
            {
                // resolving can fail for broken references, location is best effort
            }
            return null;
        }

        private static SequencePoint FirstVisible(MethodDefinition method)
        {
            if (method == null || !method.HasBody || !method.DebugInformation.HasSequencePoints)
                return null;
            return method.DebugInformation.SequencePoints.FirstOrDefault(x => !x.IsHidden);
        }

        /// <summary>
        /// Fields have no sequence points. In order of preference:
        /// the declaration, found by scanning the type's source files for the field name;
        /// the first line of user code that uses the field (constructors first, so an initializer wins);
        /// the type.
        /// </summary>
        private static SequencePoint ForField(FieldDefinition field)
        {
            if (field == null)
                return null;

            var type = field.DeclaringType;
            var declaration = FindDeclaration(type, field.Name);
            if (declaration != null)
                return declaration;

            SequencePoint generatedFallback = null;
            var methods = type.Methods.OrderBy(m => m.IsConstructor ? 0 : 1);
            foreach (var method in methods)
            {
                if (!method.HasBody || !method.DebugInformation.HasSequencePoints)
                    continue;

                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.Operand is FieldReference fr && fr.Name == field.Name && fr.DeclaringType.FullName == type.FullName)
                    {
                        var sp = ClosestBefore(method, instruction);
                        if (sp == null)
                            continue;
                        // Godot's source generators touch every exported field; point at user code if there is any
                        if (!IsGenerated(sp.Document))
                            return sp;
                        generatedFallback ??= sp;
                    }
                }
            }
            return ForType(type) ?? generatedFallback;
        }

        /// <summary>
        /// Types have no sequence points either. Use the earliest line of user code in the type, which at least gives the right file.
        /// </summary>
        private static SequencePoint ForType(TypeDefinition type)
        {
            if (type == null)
                return null;

            return VisibleSequencePoints(type)
                .OrderBy(sp => IsGenerated(sp.Document) ? 1 : 0)
                .ThenBy(sp => sp.StartLine)
                .FirstOrDefault();
        }

        private static IEnumerable<SequencePoint> VisibleSequencePoints(TypeDefinition type)
        {
            return type.Methods
                .Where(m => m.HasBody && m.DebugInformation.HasSequencePoints)
                .SelectMany(m => m.DebugInformation.SequencePoints)
                .Where(sp => !sp.IsHidden && sp.Document != null);
        }

        /// <summary>
        /// Scans the source files that contain the type's code for a line that declares <paramref name="memberName"/>.
        /// Best effort: the pdb has no locations for fields, but it does know which files the type lives in.
        /// </summary>
        private static SequencePoint FindDeclaration(TypeDefinition type, string memberName)
        {
            var documents = VisibleSequencePoints(type)
                .Select(sp => sp.Document)
                .Where(d => !IsGenerated(d))
                .GroupBy(d => d.Url)
                .Select(g => g.First());

            var pattern = new Regex($@"\b{Regex.Escape(memberName)}\b\s*(;|=|,|\{{)");
            foreach (var document in documents)
            {
                if (!File.Exists(document.Url))
                    continue;

                var lines = File.ReadAllLines(document.Url);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    var trimmed = line.TrimStart();
                    if (trimmed.StartsWith("//") || trimmed.StartsWith("*"))
                        continue;

                    var match = pattern.Match(line);
                    if (!match.Success)
                        continue;

                    var sp = new SequencePoint(Instruction.Create(OpCodes.Nop), document)
                    {
                        StartLine = i + 1,
                        StartColumn = match.Index + 1,
                        EndLine = i + 1,
                        EndColumn = match.Index + 1 + memberName.Length,
                    };
                    return sp;
                }
            }
            return null;
        }

        private static bool IsGenerated(Document document)
        {
            var url = document?.Url;
            if (string.IsNullOrEmpty(url))
                return true;
            var normalized = url.Replace('\\', '/');
            return normalized.EndsWith(".g.cs") || normalized.EndsWith(".generated.cs") || normalized.Contains("/obj/") || normalized.Contains("/.godot/");
        }

        private static SequencePoint ClosestBefore(MethodDefinition method, Instruction instruction)
        {
            for (var i = instruction; i != null; i = i.Previous)
            {
                var sp = method.DebugInformation.GetSequencePoint(i);
                if (sp != null && !sp.IsHidden)
                    return sp;
            }
            return null;
        }
    }
}
