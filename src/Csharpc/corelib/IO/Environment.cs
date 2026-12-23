// System.Environment members backed by libc (the rest are intrinsics: NewLine, Exit, TickCount...).
#nullable disable
using System;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Environment")]
    internal static unsafe class EnvironmentExtras
    {
        [DllImport("__Internal")] private static extern int csrt_get_exit_code();
        [DllImport("__Internal")] private static extern void csrt_set_exit_code(int code);

#if CSHARPC_TARGET_WINDOWS
        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern uint GetEnvironmentVariableW(string name, char* buffer, uint size);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int SetEnvironmentVariableW(string name, string value);
        [DllImport("kernel32")] private static extern int GetComputerNameW(char* buffer, uint* size);
        [DllImport("kernel32")] private static extern uint GetSystemDirectoryW(char* buffer, uint size);
        [DllImport("kernel32")] private static extern uint GetCurrentProcessId();
        [DllImport("kernel32")] private static extern char* GetCommandLineW();
        [DllImport("advapi32")] private static extern int GetUserNameW(char* buffer, uint* size);
        [DllImport("secur32")] private static extern int GetUserNameExW(int nameFormat, char* buffer, uint* size);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern uint ExpandEnvironmentStringsW(string src, char* dst, uint size);

        // .NET on Windows: Win32's ExpandEnvironmentStrings, retried with the size it asks for.
        public static string ExpandEnvironmentVariables(string name)
        {
            if (name == null) throw new ArgumentNullException("name");
            if (name.Length == 0) return name;
            uint size = (uint)name.Length + 100;
            while (true)
            {
                char[] buffer = new char[size];
                uint n;
                fixed (char* p = buffer) n = ExpandEnvironmentStringsW(name, p, size);
                if (n == 0) throw new System.ComponentModel.Win32Exception();
                if (n <= size) return new string(buffer, 0, (int)n - 1);
                size = n;
            }
        }

        public static string GetEnvironmentVariable(string variable)
        {
            if (variable == null) throw new ArgumentNullException("variable");
            uint size = 256;
            while (true)
            {
                char[] buffer = new char[size];
                uint n;
                fixed (char* p = buffer) n = GetEnvironmentVariableW(variable, p, size);
                if (n == 0) return null;  // not set (an empty value reads as unset too, as in .NET)
                if (n < size) return new string(buffer, 0, (int)n);
                size = n;
            }
        }

        [DllImport("kernel32")] private static extern void GetSystemInfo(byte* systemInfo);

        public static void SetEnvironmentVariable(string variable, string value)
        {
            ArgumentException.ThrowIfNullOrEmpty(variable);
            if (variable.Contains('='))
                throw new ArgumentException("Environment variable name cannot contain equal character.", "variable");
            bool deleting = string.IsNullOrEmpty(value);
            if (SetEnvironmentVariableW(variable, deleting ? null : value) == 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (!deleting || error != 203 /* ERROR_ENVVAR_NOT_FOUND */)
                    throw new System.ComponentModel.Win32Exception(error);
            }
        }

        [DllImport("kernel32")] private static extern char* GetEnvironmentStringsW();
        [DllImport("kernel32")] private static extern int FreeEnvironmentStringsW(char* block);

        /// <summary>Every variable of the environment block ("NAME=value" strings, then an empty one).</summary>
        public static System.Collections.IDictionary GetEnvironmentVariables()
        {
            var result = new System.Collections.Hashtable(StringComparer.OrdinalIgnoreCase);
            char* block = GetEnvironmentStringsW();
            if (block == null) return result;
            try
            {
                for (char* p = block; *p != 0;)
                {
                    int length = 0;
                    while (p[length] != 0) length++;
                    // Hidden entries ("=C:=C:\dir", the per-drive directories) start with '=' and are skipped, as in .NET.
                    int equals = -1;
                    for (int i = 0; i < length; i++) if (p[i] == '=') { equals = i; break; }
                    if (equals > 0)
                    {
                        string name = new string(p, 0, equals);
                        if (!result.ContainsKey(name)) result[name] = new string(p, equals + 1, length - equals - 1);
                    }
                    p += length + 1;
                }
            }
            finally
            {
                FreeEnvironmentStringsW(block);
            }
            return result;
        }

        public static string MachineName
        {
            get
            {
                char* buffer = stackalloc char[64];
                uint size = 64;
                return GetComputerNameW(buffer, &size) != 0 ? new string(buffer, 0, (int)size) : "localhost";
            }
        }

        public static string UserName
        {
            get
            {
                char* buffer = stackalloc char[257];
                uint size = 257;
                return GetUserNameW(buffer, &size) != 0 && size > 0 ? new string(buffer, 0, (int)size - 1) : "Windows User";
            }
        }

        /// <summary>
        /// Environment.UserDomainName (#102), as .NET's on Windows: the domain part of the account's SAM-compatible name ("DOMAIN\user",
        /// GetUserNameEx(NameSamCompatible)); the USERDOMAIN variable, then the machine name, when that is not available.
        /// </summary>
        public static string UserDomainName
        {
            get
            {
                char* buffer = stackalloc char[512];
                uint size = 512;
                if (GetUserNameExW(2 /* NameSamCompatible */, buffer, &size) != 0)
                {
                    var account = new string(buffer, 0, (int)size);
                    int slash = account.IndexOf('\\');
                    if (slash > 0) return account.Substring(0, slash);
                }
                return GetEnvironmentVariable("USERDOMAIN") ?? MachineName;
            }
        }

        public static int ProcessId => (int)GetCurrentProcessId();
        public static string CommandLine => Utf16.FromNative(GetCommandLineW());

        public static string SystemDirectory
        {
            get
            {
                char* buffer = stackalloc char[260];
                uint n = GetSystemDirectoryW(buffer, 260);
                return n > 0 && n < 260 ? new string(buffer, 0, (int)n) : "";
            }
        }
#else
        // .NET's Unix ExpandEnvironmentVariablesCore: %NAME% becomes the variable's value when it is set;
        // anything else (unset names, a lone %) is copied as written.
        public static string ExpandEnvironmentVariables(string name)
        {
            if (name == null) throw new ArgumentNullException("name");
            if (name.Length == 0 || name.IndexOf('%') < 0) return name;
            var result = new System.Text.StringBuilder(name.Length);
            int lastPos = 0, pos;
            while (lastPos < name.Length && (pos = name.IndexOf('%', lastPos + 1)) >= 0)
            {
                if (name[lastPos] == '%')
                {
                    string value = GetEnvironmentVariable(name.AsSpan(lastPos + 1, pos - lastPos - 1));
                    if (value != null)
                    {
                        result.Append(value);
                        lastPos = pos + 1;
                        continue;
                    }
                }
                result.Append(name, lastPos, pos - lastPos);
                lastPos = pos;
            }
            result.Append(name, lastPos, name.Length - lastPos);
            return result.ToString();
        }

        private static string GetEnvironmentVariable(ReadOnlySpan<char> variable)
        {
            if (variable.Length <= 80)
            {
                byte* buf = stackalloc byte[256];
                bool ascii = true;
                for (int i = 0; i < variable.Length; i++)
                {
                    char c = variable[i];
                    if (c >= 0x80) { ascii = false; break; }
                    buf[i] = (byte)c;
                }
                if (ascii)
                {
                    buf[variable.Length] = 0;
                    return Utf8.FromNative(Posix.getenv(buf));
                }
            }
            byte* name = Utf8.ToNative(new string(variable));
            byte* value = Posix.getenv(name);
            Libc.free(name);
            return Utf8.FromNative(value);
        }

        public static string GetEnvironmentVariable(string variable)
        {
            if (variable == null) throw new ArgumentNullException("variable");
            return GetEnvironmentVariable(variable.AsSpan());
        }

        public static void SetEnvironmentVariable(string variable, string value)
        {
            ArgumentException.ThrowIfNullOrEmpty(variable);
            if (variable.Contains('='))
                throw new ArgumentException("Environment variable name cannot contain equal character.", "variable");
            byte* name = Utf8.ToNative(variable);
            int r, errno;
            try
            {
                if (string.IsNullOrEmpty(value))
                {
                    r = Posix.unsetenv(name);
                    errno = Posix.Errno;
                }
                else
                {
                    byte* v = Utf8.ToNative(value);
                    try
                    {
                        r = Posix.setenv(name, v, 1);
                        errno = Posix.Errno;
                    }
                    finally { Libc.free(v); }
                }
            }
            finally { Libc.free(name); }
            if (r != 0)
            {
                if (errno == Posix.ENOMEM) throw new OutOfMemoryException();
                throw new ArgumentException(Posix.ErrorMessage(errno), "variable");
            }
        }

        [DllImport("__Internal")] private static extern byte** csrt_environ();

        /// <summary>
        /// Every variable of the environment. .NET reads the block once into its own copy at start-up; csharpc
        /// reads libc's, which SetEnvironmentVariable also changes, so the two agree. The first of duplicate
        /// names wins and entries without '=' are skipped, as in .NET.
        /// </summary>
        public static System.Collections.IDictionary GetEnvironmentVariables()
        {
            var result = new System.Collections.Hashtable();
            nint* block = (nint*)csrt_environ();
            if (block == null) return result;
            for (int i = 0; block[i] != 0; i++)
            {
                string entry = Utf8.FromNative((byte*)block[i]);
                int equals = entry.IndexOf('=');
                if (equals <= 0) continue;
                string name = entry.Substring(0, equals);
                if (!result.ContainsKey(name)) result[name] = entry.Substring(equals + 1);
            }
            return result;
        }

#if CSHARPC_TARGET_WASI
        // WASI has no user database: the USER variable, when the host passes one.
        public static string UserName => GetEnvironmentVariable("USER") ?? "";
#else
        /// <summary>
        /// Environment.UserName as .NET's on Unix (Interop.Sys.GetUserNameFromPasswd): the password database's name for the effective
        /// user, whatever $USER says (a program can't be made to report another account by its environment); empty when the user has
        /// no entry (a container's arbitrary uid). The buffer starts at Passwd.InitialBufferSize and doubles while getpwuid_r reports
        /// ERANGE; any other error is an IOException, as in .NET.
        /// </summary>
        public static string UserName
        {
            get
            {
                byte* passwd = stackalloc byte[48]; // Interop.Sys.Passwd, Name first
                for (int size = 256; ; size *= 2)
                {
                    byte[] buffer = new byte[size];
                    fixed (byte* buf = buffer)
                    {
                        // The entry's strings live in buf, so the name is read before it is unpinned.
                        int error = SystemNative.GetPwUidR(SystemNative.GetEUid(), passwd, buf, size);
                        if (error == 0) return Utf8.FromNative(*(byte**)passwd) ?? "";
                        if (error == -1) return "";
                        if (error != Posix.ERANGE) throw new System.IO.IOException(Posix.ErrorMessage(error), error);
                    }
                    if (size > int.MaxValue / 2) throw new OutOfMemoryException();
                }
            }
        }
#endif
        /// <summary>Environment.UserDomainName (#102): the machine name on Unix, as .NET's.</summary>
        public static string UserDomainName => Environment.MachineName;
#if CSHARPC_TARGET_WASI
        // WASI has no process ids or host names: the id is the one wasi-libc's getpid emulation reports.
        public static int ProcessId => 42;
        public static string MachineName => "localhost";
#else
        public static int ProcessId => Posix.getpid();
#endif
        public static string CommandLine => string.Join(" ", Environment.GetCommandLineArgs());
        public static string SystemDirectory => "";

#if !CSHARPC_TARGET_WASI
        public static string MachineName
        {
            get
            {
                byte* buffer = stackalloc byte[256];
                if (Posix.gethostname(buffer, 256) != 0) return "localhost";
                buffer[255] = 0;
                string name = Utf8.FromNative(buffer);
                int dot = name.IndexOf('.');
                return dot > 0 ? name.Substring(0, dot) : name;
            }
        }
#endif
#endif

        private static string s_processPath;

        /// <summary>The executable's full path, as .NET reads it: /proc/self/exe on Linux, _NSGetExecutablePath on
        /// macOS (with symbolic links resolved), GetModuleFileNameW on Windows; null where there is none (WASI).</summary>
        public static string ProcessPath => s_processPath ??= ReadProcessPath();

#if CSHARPC_TARGET_WINDOWS
        [DllImport("kernel32")] private static extern uint GetModuleFileNameW(IntPtr module, char* buffer, uint size);

        private static string ReadProcessPath()
        {
            for (uint size = 260; ; size *= 2)
            {
                char[] buffer = new char[size];
                uint n;
                fixed (char* p = buffer) n = GetModuleFileNameW(IntPtr.Zero, p, size);
                if (n == 0) return null;
                if (n < size) return new string(buffer, 0, (int)n);
            }
        }
#elif CSHARPC_TARGET_WASI
        private static string ReadProcessPath() => null;
#elif CSHARPC_TARGET_MACOS
        [DllImport("libc")] private static extern int _NSGetExecutablePath(byte* buffer, uint* size);
        [DllImport("libc")] private static extern byte* realpath(byte* path, byte* resolved);

        private static string ResolveProcessPath(byte* raw)
        {
            byte* resolved = realpath(raw, null);
            if (resolved == null) return Utf8.FromNative(raw);
            string path = Utf8.FromNative(resolved);
            Libc.free(resolved);
            return path;
        }

        private static string ReadProcessPath()
        {
            uint size = 1024;
            byte* buffer = stackalloc byte[1024];
            if (_NSGetExecutablePath(buffer, &size) == 0) return ResolveProcessPath(buffer);
            if (size == 0 || size > int.MaxValue) return null;
            byte[] heap = new byte[size];
            fixed (byte* p = heap)
                return _NSGetExecutablePath(p, &size) == 0 ? ResolveProcessPath(p) : null;
        }
#else
        [DllImport("libc")] private static extern nint readlink(byte* path, byte* buffer, nuint size);

        private static string ReadProcessPath()
        {
            byte* link = Utf8.ToNative("/proc/self/exe");
            try
            {
                for (int size = 256; size <= 65536; size *= 2)
                {
                    byte[] buffer = new byte[size];
                    nint n;
                    fixed (byte* p = buffer) n = readlink(link, p, (nuint)size);
                    if (n < 0) return null;
                    if (n < size) return System.Text.Encoding.UTF8.GetString(buffer, 0, (int)n);
                }
                return null;
            }
            finally { Libc.free(link); }
        }
#endif

        // Environment.CurrentDirectory is where the current directory lives (the framework's Directory.Get/SetCurrentDirectory call it):
        // getcwd with a buffer grown on ERANGE (Interop.Sys.GetCwd), chdir with the directory error mapping (CurrentDirectoryCore).
        public static string CurrentDirectory
        {
            get
            {
                nuint size = 256;
                while (true)
                {
                    byte* buffer = (byte*)Libc.malloc(size);
                    if (buffer == null) throw new OutOfMemoryException();
                    byte* r = Posix.getcwd(buffer, size);
                    int errno = Posix.Errno;
                    if (r != null)
                    {
                        string s = Utf8.FromNative(buffer);
                        Libc.free(buffer);
                        return s;
                    }
                    Libc.free(buffer);
                    if (errno != Posix.ERANGE) throw Posix.IOError(errno, null, false);
                    if (size > nuint.MaxValue / 2) throw new OutOfMemoryException();
                    size *= 2;
                }
            }
            set
            {
                ArgumentException.ThrowIfNullOrEmpty(value);
                byte* p = Utf8.ToNative(value);
                int r = Posix.chdir(p);
                int errno = Posix.Errno;
                Libc.free(p);
                if (r != 0) throw Posix.IOError(errno, value, true);
            }
        }

        public static bool Is64BitProcess => IntPtr.Size == 8;
        public static bool Is64BitOperatingSystem => IntPtr.Size == 8;
        private static int s_systemPageSize;

        public static int SystemPageSize
        {
            get
            {
                int cached = s_systemPageSize;
                if (cached != 0) return cached;
#if CSHARPC_TARGET_WINDOWS
                byte* info = stackalloc byte[64];
                GetSystemInfo(info);
                uint page = *(uint*)(info + 4);
                cached = page > 0 && page <= int.MaxValue ? (int)page : 4096;
#elif CSHARPC_TARGET_WASI
                cached = 4096;
#else
                long page = SystemNative.SysConf(2);
                cached = page > 0 && page <= int.MaxValue ? (int)page : 4096;
#endif
                s_systemPageSize = cached;
                return cached;
            }
        }

        public static int ExitCode
        {
            get => csrt_get_exit_code();
            set => csrt_set_exit_code(value);
        }
    }
}
