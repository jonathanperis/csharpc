// System.Diagnostics.StackFrame backed by runtime live stack capture (src/runtime/eh.c) and
// StackTraceInfo metadata (CodeGen/StackTraces.cs), supporting both metadata and stripped modes.
#nullable disable
using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [Shadows("System.Diagnostics.StackFrame")]
    public unsafe class StackFrameImpl
    {
        public const int OFFSET_UNKNOWN = -1;

        internal const uint TraceHidden = 2;
        internal const uint TraceBoundaryAfter = 0x100;

        [StructLayout(LayoutKind.Sequential)]
        internal struct TraceFrameData
        {
            public int MethodIndex;
            public int FileIndex;
            public int Line;
            public int NativeOffset;
            public uint Flags;
            public uint Reserved;
            public nuint Rva;
        }

        private int _methodIndex;
        private nuint _rva;
        private int _nativeOffset;
        private string _fileName;
        private int _lineNumber;
        private int _columnNumber;
        private uint _flags;

        [DllImport("__Internal", EntryPoint = "csrt_trace_has_metadata")]
        private static extern int TraceHasMetadata();

        [DllImport("__Internal", EntryPoint = "csrt_trace_capture")]
        internal static extern int CaptureStack(int skip, int needFileInfo, int skipSelf, int maxFrames, out nint frames);

        [DllImport("__Internal", EntryPoint = "csrt_trace_free_captured")]
        internal static extern void FreeCaptured(nint frames);

        [DllImport("__Internal", EntryPoint = "csrt_trace_frame_file")]
        private static extern nint TraceFrameFilePtr(int fileIdx);

        [DllImport("__Internal", EntryPoint = "csrt_trace_frame_name")]
        private static extern nint TraceFrameNamePtr(int methodIdx);

        [DllImport("__Internal", EntryPoint = "csrt_trace_module_name")]
        private static extern nint TraceModuleNamePtr();

        internal static bool HasTraceMetadata() => TraceHasMetadata() != 0;

        internal static string TraceFrameFile(int fileIdx) =>
            fileIdx < 0 ? null : Marshal.PtrToStringUTF8(TraceFrameFilePtr(fileIdx));

        internal static string TraceFrameName(int methodIdx) =>
            methodIdx < 0 ? null : Marshal.PtrToStringUTF8(TraceFrameNamePtr(methodIdx));

        internal static string TraceModuleName() =>
            Marshal.PtrToStringUTF8(TraceModuleNamePtr()) ?? "app";

        internal static string FormatFrame(int methodIdx, nuint rva, int style)
        {
            if (methodIdx < 0 || !HasTraceMetadata())
            {
                if (rva == 0) return style == 1 ? "" : null;
                return TraceModuleName() + "!<BaseAddress>+0x" + ((ulong)rva).ToString("x", CultureInfo.InvariantCulture);
            }
            string full = TraceFrameName(methodIdx);
            if (full == null)
            {
                if (rva == 0) return style == 1 ? "" : null;
                return TraceModuleName() + "!<BaseAddress>+0x" + ((ulong)rva).ToString("x", CultureInfo.InvariantCulture);
            }
            if (style == 0) return full;

            string dmiName = DiagnosticMethodInfoImpl.TraceFrameDmi(methodIdx, 0);
            if (dmiName == null) return full;
            if (full.Length > 0 && full[full.Length - 1] == ')')
            {
                int depth = 0;
                int paren = -1;
                for (int i = full.Length - 1; i >= 0; i--)
                {
                    char c = full[i];
                    if (c == ')') depth++;
                    else if (c == '(' && --depth == 0) { paren = i; break; }
                }
                if (paren > 0 && full[paren - 1] == ']')
                {
                    int bdepth = 0;
                    for (int q = paren - 1; q >= 0; q--)
                    {
                        if (full[q] == ']') bdepth++;
                        else if (full[q] == '[' && --bdepth == 0)
                            return dmiName + "<" + full.Substring(q + 1, paren - 2 - q) + ">";
                    }
                }
            }
            return dmiName;
        }

        internal int MethodIndex => _methodIndex;
        internal nuint Rva => _rva;
        internal bool IsHidden => (_flags & TraceHidden) != 0;
        internal bool HasBoundaryAfter => (_flags & TraceBoundaryAfter) != 0;

        internal StackFrameImpl(int methodIndex, nuint rva, int nativeOffset, string fileName, int lineNumber, int columnNumber, uint flags)
        {
            _methodIndex = methodIndex;
            _rva = rva;
            _nativeOffset = nativeOffset;
            _fileName = fileName;
            _lineNumber = lineNumber;
            _columnNumber = columnNumber;
            _flags = flags;
        }

        // Keep each public constructor independent (NoInlining + direct CaptureStack call) so -O0 and -O2
        // always see exactly one StackFrame constructor frame above CaptureStack.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackFrameImpl()
        {
            int count = CaptureStack(0, 0, 1, 1, out nint raw);
            PopulateFromCapture(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackFrameImpl(bool needFileInfo)
        {
            int count = CaptureStack(0, needFileInfo ? 1 : 0, 1, 1, out nint raw);
            PopulateFromCapture(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackFrameImpl(int skipFrames)
        {
            int count = CaptureStack(skipFrames < 0 ? 0 : skipFrames, 0, 1, 1, out nint raw);
            PopulateFromCapture(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackFrameImpl(int skipFrames, bool needFileInfo)
        {
            int count = CaptureStack(skipFrames < 0 ? 0 : skipFrames, needFileInfo ? 1 : 0, 1, 1, out nint raw);
            PopulateFromCapture(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackFrameImpl(string fileName, int lineNumber)
        {
            int count = CaptureStack(0, 0, 1, 1, out nint raw);
            PopulateFromCapture(raw, count, fileName, lineNumber, 0, hasOverride: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackFrameImpl(string fileName, int lineNumber, int columnNumber)
        {
            int count = CaptureStack(0, 0, 1, 1, out nint raw);
            PopulateFromCapture(raw, count, fileName, lineNumber, columnNumber, hasOverride: true);
        }

        private void PopulateFromCapture(nint raw, int count, string overrideFile = null, int overrideLine = 0, int overrideColumn = 0, bool hasOverride = false)
        {
            try
            {
                if (count < 0)
                    throw new NotSupportedException("System.Diagnostics.StackFrame is not supported by csharpc yet on this platform.");
                if (count > 0 && raw != 0)
                {
                    TraceFrameData d = *(TraceFrameData*)raw;
                    _methodIndex = d.MethodIndex;
                    _rva = d.Rva;
                    _nativeOffset = d.NativeOffset;
                    _flags = d.Flags;
                    if (hasOverride)
                    {
                        _fileName = overrideFile;
                        _lineNumber = overrideLine;
                        _columnNumber = overrideColumn;
                    }
                    else
                    {
                        _fileName = TraceFrameFile(d.FileIndex);
                        _lineNumber = d.Line;
                        _columnNumber = 0;
                    }
                    return;
                }
            }
            finally
            {
                if (raw != 0) FreeCaptured(raw);
            }
            _methodIndex = -1;
            _rva = 0;
            _nativeOffset = OFFSET_UNKNOWN;
            _flags = 0;
            _fileName = hasOverride ? overrideFile : null;
            _lineNumber = hasOverride ? overrideLine : 0;
            _columnNumber = hasOverride ? overrideColumn : 0;
        }

        public virtual MethodBase GetMethod()
        {
            if (!StackTraceImpl.IsSupported || !HasTraceMetadata() || _methodIndex < 0)
                return null;
            throw new NotSupportedException("StackFrame.GetMethod is not supported by csharpc yet (use DiagnosticMethodInfo.Create).");
        }

        public virtual string GetFileName() => _fileName;
        public virtual int GetFileLineNumber() => _lineNumber;
        public virtual int GetFileColumnNumber() => _columnNumber;
        public virtual int GetILOffset() => OFFSET_UNKNOWN;
        public virtual int GetNativeOffset() => _nativeOffset;

        public override string ToString()
        {
            string prefix = FormatFrame(_methodIndex, _rva, 1) ?? "";
            string offset = _nativeOffset < 0
                ? "<offset unknown>"
                : _nativeOffset.ToString(CultureInfo.InvariantCulture);
            string file = string.IsNullOrEmpty(_fileName) ? "<filename unknown>" : _fileName;
            return prefix
                + " at offset " + offset
                + " in file:line:column " + file
                + ":" + _lineNumber.ToString(CultureInfo.InvariantCulture)
                + ":" + _columnNumber.ToString(CultureInfo.InvariantCulture)
                + Environment.NewLine;
        }
    }
}
