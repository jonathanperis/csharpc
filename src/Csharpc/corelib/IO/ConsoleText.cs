// Console.Out/Error/In as TextWriter/TextReader objects backed by the console fast paths. TextReader/TextWriter, StreamReader/StreamWriter
// and StringReader/StringWriter come from the framework's IL (upstream-types/System.IO.txt).
#nullable disable
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CsharpcCoreLib
{
    // ---------------------------------------------------------------------------------------------
    // Console.Out / Console.Error / Console.In
    // ---------------------------------------------------------------------------------------------

    internal sealed class ConsoleOutWriter : TextWriter
    {
        public override Encoding Encoding => Console.OutputEncoding;
        public override void Write(char value) { CoreIntrinsics.csrt_console_write_string_raw(new string(value, 1)); ConsoleKeys.csrt_console_flush(); }
        public override void Write(string value) { if (value != null) CoreIntrinsics.csrt_console_write_string_raw(value); ConsoleKeys.csrt_console_flush(); }
        public override void WriteLine(string value) { if (value != null) CoreIntrinsics.csrt_console_write_string_raw(value); CoreIntrinsics.csrt_console_newline_raw(); }
        public override void WriteLine() => CoreIntrinsics.csrt_console_newline_raw();
        // Each call is one autoflushed write, as .NET's console writer makes it (TextWriter's defaults would
        // write, and flush, one character at a time).
        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
        public override void Write(ReadOnlySpan<char> buffer) => Write(new string(buffer));
        public override void WriteLine(ReadOnlySpan<char> buffer) => WriteLine(new string(buffer));
        public override void WriteLine(char[] buffer, int index, int count) => WriteLine(new string(buffer, index, count));
        public override void Flush() => ConsoleKeys.csrt_console_flush();
    }

    internal sealed class ConsoleErrorWriter : TextWriter
    {
        public override Encoding Encoding => Console.OutputEncoding;
        public override void Write(char value) => CoreIntrinsics.csrt_console_error_write_string_raw(new string(value, 1));
        public override void Write(string value) { if (value != null) CoreIntrinsics.csrt_console_error_write_string_raw(value); }
        public override void WriteLine(string value) => CoreIntrinsics.csrt_console_error_write_string_raw((value ?? "") + Environment.NewLine);
    }

    internal sealed class ConsoleInReader : TextReader
    {
        [DllImport("__Internal")] private static extern IntPtr csrt_console_read_to_end_utf8();
        private int _peeked = -2;

        public override int Read()
        {
            if (_peeked != -2) { int p = _peeked; _peeked = -2; return p; }
            return CoreIntrinsics.csrt_console_read_raw();
        }

        public override int Peek()
        {
            if (_peeked == -2) _peeked = CoreIntrinsics.csrt_console_read_raw();
            return _peeked;
        }

        public override string ReadLine() => _peeked == -2 ? CoreIntrinsics.csrt_console_read_line_raw() : base.ReadLine();

        public override unsafe string ReadToEnd()
        {
            IntPtr p = csrt_console_read_to_end_utf8();
            string s = Utf8.FromNative((byte*)p);
            Libc.free((void*)p);
            return s;
        }
    }

    [ShadowMembers("System.Console")]
    internal static unsafe class ConsoleExtras
    {
        [DllImport("__Internal")] private static extern void csrt_console_set_out_hook(delegate* unmanaged<byte*, nuint, void> hook);
        [DllImport("__Internal")] private static extern void csrt_console_set_err_hook(delegate* unmanaged<byte*, nuint, void> hook);
        [DllImport("__Internal")] private static extern void csrt_console_set_in_hooks(delegate* unmanaged<nint> readLine, delegate* unmanaged<int> readChar);

        private static TextWriter s_out, s_error, s_defaultOut, s_defaultError;
        private static TextReader s_in, s_defaultIn;

        private static void WriteUtf8(TextWriter w, byte* data, nuint length)
        {
            if (w == null || length == 0) return;
            const nuint MaxChunk = 1024 * 1024;
            while (length > 0)
            {
                int chunk = (int)Math.Min(length, MaxChunk);
                // Keep multi-byte UTF-8 sequences whole across chunk boundaries.
                if ((nuint)chunk < length)
                {
                    int safe = chunk;
                    while (safe > 0 && (data[safe] & 0xC0) == 0x80) safe--;
                    if (safe > 0) chunk = safe;
                }
                w.Write(Encoding.UTF8.GetString(data, chunk));
                data += chunk;
                length -= (nuint)chunk;
            }
        }

        [UnmanagedCallersOnly]
        private static void RedirectOut(byte* data, nuint length) => WriteUtf8(s_out, data, length);

        [UnmanagedCallersOnly]
        private static void RedirectErr(byte* data, nuint length) => WriteUtf8(s_error, data, length);

        [UnmanagedCallersOnly]
        private static nint RedirectReadLine()
        {
            TextReader r = s_in;
            string line = r?.ReadLine();
            return line == null ? 0 : CoreIntrinsics.ObjectToPointer(line);
        }

        [UnmanagedCallersOnly]
        private static int RedirectReadChar()
        {
            TextReader r = s_in;
            return r == null ? -1 : r.Read();
        }

        private static TextWriter DefaultOut => s_defaultOut ??= TextWriter.Synchronized((TextWriter)(object)new ConsoleOutWriter());
        private static TextWriter DefaultError => s_defaultError ??= TextWriter.Synchronized((TextWriter)(object)new ConsoleErrorWriter());
        private static TextReader DefaultIn => s_defaultIn ??= TextReader.Synchronized((TextReader)(object)new ConsoleInReader());

        public static TextWriter Out => s_out ??= DefaultOut;
        public static TextWriter Error => s_error ??= DefaultError;
        public static TextReader In => s_in ??= DefaultIn;

        public static void SetOut(TextWriter newOut)
        {
            ArgumentNullException.ThrowIfNull(newOut);
            bool isDefault = newOut is ConsoleOutWriter || (s_defaultOut != null && ReferenceEquals(newOut, s_defaultOut));
            s_out = isDefault ? DefaultOut : TextWriter.Synchronized(newOut);
            csrt_console_set_out_hook(isDefault ? null : &RedirectOut);
        }

        public static void SetError(TextWriter newError)
        {
            ArgumentNullException.ThrowIfNull(newError);
            bool isDefault = newError is ConsoleErrorWriter || (s_defaultError != null && ReferenceEquals(newError, s_defaultError));
            s_error = isDefault ? DefaultError : TextWriter.Synchronized(newError);
            csrt_console_set_err_hook(isDefault ? null : &RedirectErr);
        }

        public static void SetIn(TextReader newIn)
        {
            ArgumentNullException.ThrowIfNull(newIn);
            bool isDefault = newIn is ConsoleInReader || (s_defaultIn != null && ReferenceEquals(newIn, s_defaultIn));
            s_in = isDefault ? DefaultIn : TextReader.Synchronized(newIn);
            if (isDefault) csrt_console_set_in_hooks(null, null);
            else csrt_console_set_in_hooks(&RedirectReadLine, &RedirectReadChar);
        }
        public static Stream OpenStandardOutput() => new FileStream(OpenStandardOutputHandle(), FileAccess.Write);
        public static Stream OpenStandardInput() => new FileStream(OpenStandardInputHandle(), FileAccess.Read);

        // .NET 11's standard handles (ConsolePal.Unix/Windows.OpenStandardHandle): the descriptor (Windows: GetStdHandle's handle), not owned.
        public static Microsoft.Win32.SafeHandles.SafeFileHandle OpenStandardInputHandle() => StandardHandle(0);
        public static Microsoft.Win32.SafeHandles.SafeFileHandle OpenStandardOutputHandle() => StandardHandle(1);
        public static Microsoft.Win32.SafeHandles.SafeFileHandle OpenStandardErrorHandle() => StandardHandle(2);

#if CSHARPC_TARGET_WINDOWS
        [System.Runtime.InteropServices.DllImport("kernel32")] private static extern IntPtr GetStdHandle(int handleType);
        // STD_INPUT_HANDLE -10, STD_OUTPUT_HANDLE -11, STD_ERROR_HANDLE -12.
        private static Microsoft.Win32.SafeHandles.SafeFileHandle StandardHandle(int fd) =>
            new Microsoft.Win32.SafeHandles.SafeFileHandle(GetStdHandle(-10 - fd), ownsHandle: false);
#else
        private static Microsoft.Win32.SafeHandles.SafeFileHandle StandardHandle(int fd) =>
            new Microsoft.Win32.SafeHandles.SafeFileHandle(new IntPtr(fd), ownsHandle: false);
#endif

        // A null buffer writes nothing (new string((char[])null) is "").
        public static void Write(char[] buffer) => Console.Write(new string(buffer));
        public static void WriteLine(char[] buffer) => Console.WriteLine(new string(buffer));

        private static readonly object s_cancelLock = new object();
        private static ConsoleCancelEventHandler s_cancelKeyPress;
#if !CSHARPC_TARGET_WASI
        private static System.Runtime.InteropServices.PosixSignalRegistration s_sigIntReg;
        private static System.Runtime.InteropServices.PosixSignalRegistration s_sigQuitReg;

        private static void OnCancelSignal(System.Runtime.InteropServices.PosixSignalContext context)
        {
            ConsoleCancelEventHandler handlers;
            lock (s_cancelLock) handlers = s_cancelKeyPress;
            if (handlers == null) return;
            var key = context.Signal == System.Runtime.InteropServices.PosixSignal.SIGQUIT
                ? ConsoleSpecialKey.ControlBreak
                : ConsoleSpecialKey.ControlC;
            var args = (ConsoleCancelEventArgs)(object)new ConsoleCancelEventArgsImpl(key);
            handlers(null, args);
            if (args.Cancel) context.Cancel = true;
        }
#endif

        public static void add_CancelKeyPress(ConsoleCancelEventHandler value)
        {
            if (value == null) return;
            lock (s_cancelLock)
            {
                bool wasEmpty = s_cancelKeyPress == null;
                s_cancelKeyPress = (ConsoleCancelEventHandler)Delegate.Combine(s_cancelKeyPress, value);
#if !CSHARPC_TARGET_WASI
                if (wasEmpty && s_cancelKeyPress != null)
                {
                    s_sigIntReg = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                        System.Runtime.InteropServices.PosixSignal.SIGINT, OnCancelSignal);
                    try
                    {
                        s_sigQuitReg = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                            System.Runtime.InteropServices.PosixSignal.SIGQUIT, OnCancelSignal);
                    }
                    catch (PlatformNotSupportedException) { }
                }
#endif
            }
        }

        public static void remove_CancelKeyPress(ConsoleCancelEventHandler value)
        {
            if (value == null) return;
            lock (s_cancelLock)
            {
                s_cancelKeyPress = (ConsoleCancelEventHandler)Delegate.Remove(s_cancelKeyPress, value);
#if !CSHARPC_TARGET_WASI
                if (s_cancelKeyPress == null)
                {
                    s_sigIntReg?.Dispose();
                    s_sigIntReg = null;
                    s_sigQuitReg?.Dispose();
                    s_sigQuitReg = null;
                }
#endif
            }
        }
    }

    [Shadows("System.ConsoleCancelEventArgs")]
    public sealed class ConsoleCancelEventArgsImpl : EventArgs
    {
        private readonly ConsoleSpecialKey _type;
        private bool _cancel;

        internal ConsoleCancelEventArgsImpl(ConsoleSpecialKey type) { _type = type; }
        public bool Cancel { get => _cancel; set => _cancel = value; }
        public ConsoleSpecialKey SpecialKey => _type;
    }
}
