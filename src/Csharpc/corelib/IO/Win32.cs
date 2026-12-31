// Windows: the narrow Posix surface still used by corelib on Windows (cwd, error formatting,
// local time, memory-mapped file views, and main program handle) on top of kernel32 and the UCRT.
// File and directory I/O runs from the framework's IL.
#if CSHARPC_TARGET_WINDOWS
#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    internal static unsafe class Posix
    {
        // UCRT errno values.
        public const int ENOTEMPTY = 41;
        public const int ENOENT = 2, EPERM = 1, EACCES = 13, EEXIST = 17, ENOTDIR = 20, EISDIR = 21, ERANGE = 34;
        /// <summary>Win32 errors without an errno counterpart travel as Win32Base + the error code.</summary>
        private const int Win32Base = 0x10000;
        private const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ACCESS_DENIED = 5, ERROR_INVALID_DRIVE = 15,
            ERROR_SHARING_VIOLATION = 32, ERROR_LOCK_VIOLATION = 33, ERROR_FILE_EXISTS = 80,
            ERROR_INSUFFICIENT_BUFFER = 122, ERROR_DIR_NOT_EMPTY = 145, ERROR_ALREADY_EXISTS = 183,
            ERROR_FILENAME_EXCED_RANGE = 206, ERROR_DIRECTORY = 267;

        [DllImport("libc")] private static extern int _get_errno(int* value);
        [DllImport("libc")] private static extern int _set_errno(int value);
        [DllImport("libc")] private static extern byte* strerror(int error);

        [DllImport("kernel32", SetLastError = true)] internal static extern int CloseHandle(nint handle);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int SetCurrentDirectoryW(string name);
        [DllImport("kernel32", SetLastError = true)] private static extern uint GetCurrentDirectoryW(uint length, char* buffer);
        [DllImport("kernel32")] internal static extern uint FormatMessageW(uint flags, void* source, uint id, uint language, char* buffer, uint size, void* args);
        [DllImport("kernel32")] private static extern void GetSystemTimeAsFileTime(long* time);
        [DllImport("kernel32")] private static extern int FileTimeToSystemTime(long* time, ushort* system);
        [DllImport("kernel32")] private static extern int SystemTimeToFileTime(ushort* system, long* time);
        [DllImport("kernel32")] private static extern uint GetDynamicTimeZoneInformation(byte* info);
        [DllImport("kernel32")] private static extern int GetTimeZoneInformationForYear(ushort year, byte* dynamicInfo, byte* info);
        [DllImport("kernel32")] private static extern int SystemTimeToTzSpecificLocalTimeEx(byte* info, ushort* utc, ushort* local);

        private static string Str(byte* utf8) => Utf8.FromNative(utf8);

        /// <summary>Records a failed Win32 call's error as errno; returns -1.</summary>
        private static int Fail()
        {
            _set_errno(FromWin32(Marshal.GetLastPInvokeError()));
            return -1;
        }

        private static int FromWin32(int error) => error switch
        {
            ERROR_FILE_NOT_FOUND => ENOENT,
            // .NET: ERROR_PATH_NOT_FOUND is a DirectoryNotFoundException (IOError maps ENOTDIR to it).
            ERROR_PATH_NOT_FOUND or ERROR_INVALID_DRIVE or ERROR_DIRECTORY => ENOTDIR,
            ERROR_ACCESS_DENIED => EACCES,
            ERROR_FILE_EXISTS or ERROR_ALREADY_EXISTS => EEXIST,
            ERROR_DIR_NOT_EMPTY => ENOTEMPTY,
            ERROR_INSUFFICIENT_BUFFER => ERANGE,
            _ => Win32Base + error,
        };

        // ---- paths -----------------------------------------------------------------------------

        public static int chdir(byte* path) => SetCurrentDirectoryW(Str(path)) != 0 ? 0 : Fail();

        public static byte* getcwd(byte* buffer, nuint size)
        {
            uint needed = GetCurrentDirectoryW(0, null);
            if (needed == 0 || needed > int.MaxValue) { Fail(); return null; }
            char* stackChars = stackalloc char[260];
            char[] heapChars = needed > 260 ? new char[(int)needed] : null;
            fixed (char* pinned = heapChars)
            {
                char* chars = needed > 260 ? pinned : stackChars;
                uint length = GetCurrentDirectoryW(needed, chars);
                if (length == 0 || length >= needed) { Fail(); return null; }
                string cwd = new string(chars, 0, (int)length);
                if ((nuint)Utf8.GetByteCount(cwd) + 1 > size) { _set_errno(ERANGE); return null; }
                buffer[Utf8.Encode(cwd, buffer)] = 0;
                return buffer;
            }
        }

        // ---- time ------------------------------------------------------------------------------

        private const long FileTimeUnixEpoch = 116444736000000000L;

        public static long time(long* result)
        {
            long now;
            GetSystemTimeAsFileTime(&now);
            long seconds = (now - FileTimeUnixEpoch) / 10000000;
            if (result != null) *result = seconds;
            return seconds;
        }

        /// <summary>
        /// The local zone's offset at a UTC instant, written like glibc's struct tm (tm_isdst @32,
        /// tm_gmtoff @40). Windows' zone (with its yearly rules), not TZ, which .NET ignores there too.
        /// </summary>
        public static byte* localtime_r(long* time, byte* tm)
        {
            byte* zone = stackalloc byte[432];  // DYNAMIC_TIME_ZONE_INFORMATION
            if (GetDynamicTimeZoneInformation(zone) == 0xFFFFFFFF) return null;
            // Bias + StandardBias (minutes) is the zone's standard offset when no yearly rule applies (pre-1601).
            long stdBase = -((long)*(int*)zone + *(int*)(zone + 84)) * 60;
            long fileTime;
            try { fileTime = checked(*time * 10000000L + FileTimeUnixEpoch); }
            catch (OverflowException) { fileTime = -1; }
            ushort* utc = stackalloc ushort[8];
            ushort* local = stackalloc ushort[8];
            byte* tzi = stackalloc byte[172];   // TIME_ZONE_INFORMATION
            long localTime = 0;
            if (fileTime < 0 || FileTimeToSystemTime(&fileTime, utc) == 0
                || GetTimeZoneInformationForYear(utc[0], zone, tzi) == 0
                || SystemTimeToTzSpecificLocalTimeEx(zone, utc, local) == 0
                || SystemTimeToFileTime(local, &localTime) == 0)
            {
                *(int*)(tm + 32) = 0;
                *(long*)(tm + 40) = stdBase;
                return tm;
            }
            long offset = (localTime - fileTime) / 10000000;
            long stdOffset = -((long)*(int*)tzi + *(int*)(tzi + 84)) * 60;  // Bias + StandardBias (minutes) for utc's year
            *(int*)(tm + 32) = offset != stdOffset ? 1 : 0;
            *(long*)(tm + 40) = offset;
            return tm;
        }

        // ---- file views (System.IO.MemoryMappedFiles) ------------------------------------------
        public const bool CanMapFiles = true;
        [DllImport("kernel32", SetLastError = true)] private static extern nint CreateFileMappingW(nint file, void* security, uint protect, uint sizeHigh, uint sizeLow, char* name);
        [DllImport("kernel32", SetLastError = true)] private static extern void* MapViewOfFile(nint mapping, uint access, uint offsetHigh, uint offsetLow, nuint length);
        [DllImport("kernel32", SetLastError = true)] private static extern int UnmapViewOfFile(void* address);

        /// <summary>
        /// A view of [offset, offset + length) of a file (offset aligned to 64 KiB by the caller), writable (PAGE_READWRITE,
        /// FILE_MAP_WRITE) or read-only (PAGE_READONLY, FILE_MAP_READ); null with errno set on failure.
        /// <paramref name="handle"/> is the file's OS handle (SafeFileHandle holds the Win32 HANDLE itself).
        /// </summary>
        public static byte* MapView(nint handle, long offset, long length, bool writable)
        {
            nint mapping = CreateFileMappingW(handle, null, writable ? 0x04u /* PAGE_READWRITE */ : 0x02u /* PAGE_READONLY */, 0, 0, null);
            if (mapping == 0) { _set_errno(Win32Base + Marshal.GetLastPInvokeError()); return null; }
            void* view = MapViewOfFile(mapping, writable ? 0x0002u /* FILE_MAP_WRITE */ : 0x0004u /* FILE_MAP_READ */, (uint)(offset >> 32), (uint)offset, (nuint)length);
            int error = Marshal.GetLastPInvokeError();
            CloseHandle(mapping); // the view keeps the mapping alive
            if (view == null) { _set_errno(Win32Base + error); return null; }
            return (byte*)view;
        }

        public static void UnmapView(byte* view, long length) => UnmapViewOfFile(view);

        public static int Errno { get { int e; _get_errno(&e); return e; } }

        public static string ErrorMessage(int errno)
        {
            if (errno < Win32Base) return Utf8.FromNative(strerror(errno));
            // FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS; .NET trims the trailing newline.
            char* buffer = stackalloc char[512];
            uint n = FormatMessageW(0x1000 | 0x200, null, (uint)(errno - Win32Base), 0, buffer, 512, null);
            while (n > 0 && (buffer[n - 1] == '\n' || buffer[n - 1] == '\r' || buffer[n - 1] == ' ')) n--;
            return n == 0 ? "Unknown error (0x" + (errno - Win32Base).ToString("x") + ")" : new string(buffer, 0, (int)n);
        }

        /// <summary>The exception .NET throws for a Win32 error on a path (Win32Marshal).</summary>
        public static Exception IOError(int errno, string path, bool isDirectory)
        {
            string full = path == null ? null : System.IO.Path.GetFullPath(path);
            switch (errno)
            {
                case ENOENT:
                    if (!isDirectory) return new FileNotFoundException("Could not find file '" + full + "'.", full);
                    return new DirectoryNotFoundException("Could not find a part of the path '" + full + "'.", full);
                case ENOTDIR:
                    return new DirectoryNotFoundException("Could not find a part of the path '" + full + "'.", full);
                case EACCES:
                case EPERM:
                case EISDIR:
                    return new UnauthorizedAccessException("Access to the path '" + full + "' is denied.");
                case EEXIST:
                    return new IOException("The file '" + full + "' already exists.");
                case Win32Base + ERROR_SHARING_VIOLATION:
                case Win32Base + ERROR_LOCK_VIOLATION:
                    return new IOException("The process cannot access the file '" + full + "' because it is being used by another process.");
                case Win32Base + ERROR_FILENAME_EXCED_RANGE:
                    return new PathTooLongException("The path '" + full + "' is too long, or a component of the specified path is too long.");
                default:
                    return new IOException(full == null ? ErrorMessage(errno) : ErrorMessage(errno) + " : '" + full + "'.");
            }
        }

        [DllImport("kernel32", SetLastError = true)] private static extern nint GetModuleHandleW(char* lpModuleName);

        public static IntPtr GetMainProgramHandle()
        {
            nint handle = GetModuleHandleW(null);
            if (handle == 0) throw new NotSupportedException();
            return (IntPtr)handle;
        }
    }
}
#endif
