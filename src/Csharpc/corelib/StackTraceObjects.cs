// System.Diagnostics.StackTrace: live stack walks and Exception frame snapshots, matching
// NativeAOT / .NET behavior across metadata and stripped modes.
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace CsharpcCoreLib
{
    [Shadows("System.Diagnostics.StackTrace")]
    public unsafe class StackTraceImpl
    {
        public const int METHODS_TO_SKIP = 0;

        [FeatureSwitchDefinition("System.Diagnostics.StackTrace.IsSupported")]
        internal static bool IsSupported => true;

        private readonly StackFrame[] _frames;

        [DllImport("__Internal", EntryPoint = "csrt_trace_capture")]
        private static extern int CaptureStack(int skip, int needFileInfo, int skipSelf, int maxFrames, out nint frames);

        [DllImport("__Internal", EntryPoint = "csrt_trace_from_exception")]
        private static extern int CaptureFromException(nint exception, int skip, int needFileInfo, out nint frames);

        // Keep each live constructor independent (NoInlining + direct CaptureStack call) so -O0 and -O2
        // always see exactly one StackTrace constructor frame above CaptureStack.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackTraceImpl()
        {
            int count = CaptureStack(0, 0, 1, 0, out nint raw);
            _frames = MaterializeFrames(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackTraceImpl(bool fNeedFileInfo)
        {
            int count = CaptureStack(0, fNeedFileInfo ? 1 : 0, 1, 0, out nint raw);
            _frames = MaterializeFrames(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackTraceImpl(int skipFrames)
        {
            if (skipFrames < 0) throw new ArgumentOutOfRangeException(nameof(skipFrames), "Non-negative number required.");
            int count = CaptureStack(skipFrames, 0, 1, 0, out nint raw);
            _frames = MaterializeFrames(raw, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public StackTraceImpl(int skipFrames, bool fNeedFileInfo)
        {
            if (skipFrames < 0) throw new ArgumentOutOfRangeException(nameof(skipFrames), "Non-negative number required.");
            int count = CaptureStack(skipFrames, fNeedFileInfo ? 1 : 0, 1, 0, out nint raw);
            _frames = MaterializeFrames(raw, count);
        }

        public StackTraceImpl(Exception e) : this(e, 0, false) { }
        public StackTraceImpl(Exception e, bool fNeedFileInfo) : this(e, 0, fNeedFileInfo) { }
        public StackTraceImpl(Exception e, int skipFrames) : this(e, skipFrames, false) { }

        public StackTraceImpl(Exception e, int skipFrames, bool fNeedFileInfo)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            if (skipFrames < 0) throw new ArgumentOutOfRangeException(nameof(skipFrames), "Non-negative number required.");
            if (!IsSupported || !StackFrameImpl.HasTraceMetadata())
            {
                _frames = Array.Empty<StackFrame>();
                return;
            }
            int count = CaptureFromException(CoreIntrinsics.ObjectToPointer(e), skipFrames, fNeedFileInfo ? 1 : 0, out nint raw);
            _frames = MaterializeFrames(raw, count);
        }

        public StackTraceImpl(StackFrame frame)
        {
            _frames = new StackFrame[] { frame };
        }

        public StackTraceImpl(IEnumerable<StackFrame> frames)
        {
            if (frames == null) throw new ArgumentNullException(nameof(frames));
            var list = new List<StackFrame>(frames);
            _frames = list.ToArray();
        }

        private static StackFrame[] MaterializeFrames(nint raw, int count)
        {
            try
            {
                if (count < 0)
                    throw new NotSupportedException("System.Diagnostics.StackTrace is not supported by csharpc yet on this platform.");
                if (count == 0 || raw == 0)
                    return Array.Empty<StackFrame>();
                var frames = new StackFrame[count];
                var ptr = (StackFrameImpl.TraceFrameData*)raw;
                for (int i = 0; i < count; i++)
                {
                    StackFrameImpl.TraceFrameData d = ptr[i];
                    string file = StackFrameImpl.TraceFrameFile(d.FileIndex);
                    var impl = new StackFrameImpl(d.MethodIndex, d.Rva, d.NativeOffset, file, d.Line, 0, d.Flags);
                    frames[i] = (StackFrame)(object)impl;
                }
                return frames;
            }
            finally
            {
                if (raw != 0) StackFrameImpl.FreeCaptured(raw);
            }
        }

        public virtual int FrameCount => _frames.Length;

        public virtual StackFrame GetFrame(int index) =>
            (uint)index < (uint)_frames.Length ? _frames[index] : null;

        public virtual StackFrame[] GetFrames() =>
            _frames.Length == 0 ? Array.Empty<StackFrame>() : (StackFrame[])_frames.Clone();

        public override string ToString() => FormatFrames(_frames, trailingNewLine: true);

        internal static string FormatEnvironmentStackTrace(nint raw, int count)
        {
            StackFrame[] frames = MaterializeFrames(raw, count);
            return FormatFrames(frames, trailingNewLine: false);
        }

        private static string FormatFrames(StackFrame[] frames, bool trailingNewLine)
        {
            int last = frames.Length - 1;
            while (last >= 0 && frames[last] == null) last--;
            if (last < 0) return trailingNewLine ? Environment.NewLine : "";
            var sb = new StringBuilder();
            bool first = true;
            for (int i = 0; i <= last; i++)
            {
                StackFrame frame = frames[i];
                if (frame == null) continue;
                var sf = (StackFrameImpl)(object)frame;
                if (sf.IsHidden && i != last) continue;
                string methodText = StackFrameImpl.FormatFrame(sf.MethodIndex, sf.Rva, 0);
                if (methodText == null) continue;
                if (!first) sb.Append(Environment.NewLine);
                first = false;
                sb.Append("   at ");
                sb.Append(methodText);
                string file = frame.GetFileName();
                if (!string.IsNullOrEmpty(file))
                {
                    sb.Append(" in ");
                    sb.Append(file);
                    sb.Append(":line ");
                    sb.Append(frame.GetFileLineNumber().ToString(CultureInfo.InvariantCulture));
                }
                if (sf.HasBoundaryAfter)
                    sb.Append(Environment.NewLine).Append("--- End of stack trace from previous location ---");
            }
            if (trailingNewLine) sb.Append(Environment.NewLine);
            return sb.ToString();
        }
    }
}
