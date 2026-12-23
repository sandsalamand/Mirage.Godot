using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mirage.CodeGen
{
    public class DiagnosticMessage
    {
        public Type DiagnosticType;
        public string MessageData;

        /// <summary>MIRxxxx code, see <see cref="DiagnosticCodes"/></summary>
        public string Code;
        /// <summary>Source location, null when none could be found (eg no symbols)</summary>
        public SequencePoint SequencePoint;
        /// <summary>Member the message is about, for the "[at ...]" suffix</summary>
        public string Member;

        public enum Type
        {
            Error,
            Warning
        }
    }

    public class WeaverLogger : IWeaverLogger
    {
        private readonly List<DiagnosticMessage> _diagnostics = new List<DiagnosticMessage>();

        // Create Copy so private list can't be altered
        public List<DiagnosticMessage> GetDiagnostics() => _diagnostics.ToList();

        public bool EnableTrace { get; }

        public WeaverLogger(bool enableTrace)
        {
            EnableTrace = enableTrace;
        }

        public void Error(string message) => Report(DiagnosticMessage.Type.Error, DiagnosticCodes.UserError, message, null, null);
        public void Error(string message, MemberReference mr) => Report(DiagnosticMessage.Type.Error, DiagnosticCodes.UserError, message, mr, null);
        public void Error(string message, MemberReference mr, SequencePoint sequencePoint) => Report(DiagnosticMessage.Type.Error, DiagnosticCodes.UserError, message, mr, sequencePoint);
        public void Error(string message, MethodDefinition md) => Report(DiagnosticMessage.Type.Error, DiagnosticCodes.UserError, message, md, null);

        public void Warning(string message) => Report(DiagnosticMessage.Type.Warning, DiagnosticCodes.Warning, message, null, null);
        public void Warning(string message, MemberReference mr) => Report(DiagnosticMessage.Type.Warning, DiagnosticCodes.Warning, message, mr, null);
        public void Warning(string message, MemberReference mr, SequencePoint sequencePoint) => Report(DiagnosticMessage.Type.Warning, DiagnosticCodes.Warning, message, mr, sequencePoint);
        public void Warning(string message, MethodDefinition md) => Report(DiagnosticMessage.Type.Warning, DiagnosticCodes.Warning, message, md, null);

        public void Report(DiagnosticMessage.Type type, string code, string message, MemberReference mr, SequencePoint sequencePoint)
        {
            // previously the sequence point was dropped here, so errors had no file or line
            if (sequencePoint == null || sequencePoint.IsHidden)
                sequencePoint = SourceLocator.Find(mr);

            _diagnostics.Add(new DiagnosticMessage
            {
                DiagnosticType = type,
                Code = code,
                MessageData = message,
                SequencePoint = sequencePoint,
                Member = mr?.ToString(),
            });
        }
    }
}
