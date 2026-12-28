// ExceptionDispatchInfo: compiled `await` inside catch/finally (IL async state machines) rethrows the
// pending exception through it. Capture() keeps the exception and a copy of the stack-trace frames
// recorded so far; Throw() rethrows the same object with those frames, .NET's "--- End of stack trace
// from previous location ---" line, and the frames from the Throw() call on (docs/adr/0012-stack-traces.md).
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.ExceptionServices.ExceptionDispatchInfo")]
    public sealed class ExceptionDispatchInfoImpl
    {
        private readonly Exception _source;
        private readonly object _frames;

        private ExceptionDispatchInfoImpl(Exception source)
        {
            _source = source;
            _frames = CoreIntrinsics.CaptureStackTrace(source);
        }

        public static ExceptionDispatchInfoImpl Capture(Exception source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return new ExceptionDispatchInfoImpl(source);
        }

        public static void Throw(Exception source)
        {
            if (source == null) throw new ArgumentNullException("source");
            CoreIntrinsics.ThrowWithStackTrace(source, CoreIntrinsics.CaptureStackTrace(source));
        }

        /// <summary>
        /// .NET (5+): the exception's stack trace becomes the current stack, without throwing it (System.Net.Http
        /// builds exceptions this way on its error paths).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Exception SetCurrentStackTrace(Exception source)
        {
            if (source == null) throw new ArgumentNullException("source");
            int count = StackFrameImpl.CaptureStack(0, 1, 1, 0, out nint raw);
            string text;
            if (count > 0)
            {
                text = StackTraceImpl.FormatEnvironmentStackTrace(raw, count)
                    + Environment.NewLine + "--- End of stack trace from previous location ---" + Environment.NewLine;
            }
            else
            {
                if (raw != 0) StackFrameImpl.FreeCaptured(raw);
                text = "";
            }
            if (SetRemoteTrace(CoreIntrinsics.ObjectToPointer(source), CoreIntrinsics.ObjectToPointer(text)) == 0)
                throw new InvalidOperationException();
            return source;
        }

        [DllImport("__Internal", EntryPoint = "csrt_exception_set_remote_trace")]
        private static extern int SetRemoteTrace(IntPtr exception, IntPtr text);

        /// <summary>
        /// .NET (6+): <paramref name="stackTrace"/> becomes the start of the exception's StackTrace (and so of its ToString()), followed by
        /// the "--- End of stack trace from previous location ---" line; only on an exception never thrown and never given one before
        /// (InvalidOperationException otherwise). The Windows CoreLib's cancellable synchronous I/O builds its OperationCanceledException so.
        /// </summary>
        public static Exception SetRemoteStackTrace(Exception source, string stackTrace)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (stackTrace == null) throw new ArgumentNullException("stackTrace");
            string text = stackTrace + Environment.NewLine + "--- End of stack trace from previous location ---" + Environment.NewLine;
            if (SetRemoteTrace(CoreIntrinsics.ObjectToPointer(source), CoreIntrinsics.ObjectToPointer(text)) == 0) throw new InvalidOperationException();
            return source;
        }

        public Exception SourceException => _source;

        public void Throw() { CoreIntrinsics.ThrowWithStackTrace(_source, _frames); }
    }
}
