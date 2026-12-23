// System.OperatingSystem's platform checks. The compiled program targets one OS (the corelib is parsed
// with CSHARPC_TARGET_*), so the answers are constants, as they are at run time under .NET. The
// version checks read the running OS's version on Windows and macOS and are false for the OSes csharpc
// never targets.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.OperatingSystem")]
    internal static class OperatingSystemImpl
    {
#if CSHARPC_TARGET_WINDOWS
        private const string Platform = "WINDOWS";
#elif CSHARPC_TARGET_MACOS
        private const string Platform = "MACOS";
#elif CSHARPC_TARGET_WASI
        private const string Platform = "WASI";
#elif CSHARPC_TARGET_ANDROID
        private const string Platform = "ANDROID";
#else
        private const string Platform = "LINUX";
#endif
        public static bool IsWindows() => Platform == "WINDOWS";
        public static bool IsLinux() => Platform == "LINUX";
        public static bool IsMacOS() => Platform == "MACOS";
        public static bool IsWasi() => Platform == "WASI";
        public static bool IsBrowser() => false;
        public static bool IsFreeBSD() => false;
        public static bool IsAndroid() => Platform == "ANDROID";
        public static bool IsIOS() => false;
        public static bool IsMacCatalyst() => false;
        public static bool IsTvOS() => false;
        public static bool IsWatchOS() => false;

        // The version checks of the OSes csharpc never targets are false, as under .NET on every other OS (the framework's macOS
        // crypto asks IsIOSVersionAtLeast/IsTvOSVersionAtLeast next to IsMacOSVersionAtLeast before using CryptoKit).
        public static bool IsIOSVersionAtLeast(int major, int minor = 0, int build = 0) => false;
        public static bool IsMacCatalystVersionAtLeast(int major, int minor = 0, int build = 0) => false;
        public static bool IsTvOSVersionAtLeast(int major, int minor = 0, int build = 0) => false;
        public static bool IsWatchOSVersionAtLeast(int major, int minor = 0, int build = 0) => false;
        public static bool IsAndroidVersionAtLeast(int major, int minor = 0, int build = 0, int revision = 0)
        {
#if CSHARPC_TARGET_ANDROID
            int api = AndroidApiLevel();
            if (api != major) return api > major;
            if (0 != minor) return 0 > minor;
            if (0 != build) return 0 > build;
            return 0 >= revision;
#else
            return false;
#endif
        }
        public static bool IsFreeBSDVersionAtLeast(int major, int minor = 0, int build = 0, int revision = 0) => false;

        /// <summary>
        /// OperatingSystem.IsWindowsVersionAtLeast: false off Windows, else the running version (RtlGetVersion, as .NET reads it)
        /// compared field by field. The framework's own Windows code (CNG, SSPI) gates features on it.
        /// </summary>
        public static bool IsWindowsVersionAtLeast(int major, int minor = 0, int build = 0, int revision = 0)
        {
#if CSHARPC_TARGET_WINDOWS
            var v = OSVersionMembers.WindowsVersion();
            if (v.Major != major) return v.Major > major;
            if (v.Minor != minor) return v.Minor > minor;
            if (v.Build != build) return v.Build > build;
            return true; // the revision (UBR) is not part of RtlGetVersion's answer; .NET reads it from the registry
#else
            return false;
#endif
        }

        /// <summary>
        /// OperatingSystem.IsMacOSVersionAtLeast (#99): false off macOS, else the running product version (kern.osproductversion,
        /// what NSProcessInfo reports and .NET compares) field by field.
        /// </summary>
        public static bool IsMacOSVersionAtLeast(int major, int minor = 0, int build = 0)
        {
#if CSHARPC_TARGET_MACOS
            var (m, n, p) = MacProductVersion();
            if (m != major) return m > major;
            if (n != minor) return n > minor;
            return p >= build;
#else
            return false;
#endif
        }

#if CSHARPC_TARGET_MACOS
        [System.Runtime.InteropServices.DllImport("libc")]
        private static extern unsafe int sysctlbyname(byte* name, byte* value, nuint* length, byte* newValue, nuint newLength);

        private static volatile int[] s_macProductVersion;

        private static (int, int, int) MacProductVersion() =>
            TryGetMacProductVersion(out int major, out int minor, out int patch) ? (major, minor, patch) : (0, 0, 0);

        internal static unsafe bool TryGetMacProductVersion(out int major, out int minor, out int patch)
        {
            int[] cached = s_macProductVersion;
            if (cached != null)
            {
                major = cached[0];
                minor = cached[1];
                patch = cached[2];
                return true;
            }
            byte* value = stackalloc byte[64];
            nuint length = 64;
            fixed (byte* name = "kern.osproductversion\0"u8)
                if (sysctlbyname(name, value, &length, null, 0) != 0 || length == 0)
                {
                    major = minor = patch = 0;
                    return false;
                }
            int len = length < 64 ? (int)length : 63;
            while (len > 0 && value[len - 1] == 0) len--;
            int p0 = 0, p1 = 0, p2 = 0, part = 0, cur = 0;
            bool any = false, valid = true;
            for (int i = 0; i <= len; i++)
            {
                if (i < len && value[i] != (byte)'.')
                {
                    byte b = value[i];
                    if (b >= (byte)'0' && b <= (byte)'9') { cur = cur * 10 + (b - '0'); any = true; }
                    else valid = false;
                }
                else
                {
                    int val = any && valid ? cur : 0;
                    if (part == 0) p0 = val;
                    else if (part == 1) p1 = val;
                    else if (part == 2) p2 = val;
                    part++;
                    cur = 0; any = false; valid = true;
                    if (part == 3) break;
                }
            }
            // Publish all three components behind one volatile reference write so readers never observe a partial tuple.
            s_macProductVersion = new[] { p0, p1, p2 };
            major = p0;
            minor = p1;
            patch = p2;
            return true;
        }
#endif

#if CSHARPC_TARGET_ANDROID
        [System.Runtime.InteropServices.DllImport("libc")]
        private static extern unsafe int __system_property_get(byte* name, byte* value);

        private static int s_androidApiLevel = -1;

        private static unsafe int AndroidApiLevel()
        {
            int cached = s_androidApiLevel;
            if (cached >= 0) return cached;
            byte* buf = stackalloc byte[92]; // PROP_VALUE_MAX
            int len;
            fixed (byte* name = "ro.build.version.sdk\0"u8)
                len = __system_property_get(name, buf);
            int level = 0;
            for (int i = 0; i < len; i++)
            {
                byte c = buf[i];
                if (c < (byte)'0' || c > (byte)'9') break;
                level = level * 10 + (c - (byte)'0');
            }
            return s_androidApiLevel = level;
        }
#endif

        /// <summary>.NET compares the name case-insensitively; macOS answers to "OSX" too.</summary>
        public static bool IsOSPlatform(string platform)
        {
            if (platform == null) throw new ArgumentNullException("platform");
            return string.Equals(platform, Platform, StringComparison.OrdinalIgnoreCase)
                || (Platform == "MACOS" && string.Equals(platform, "OSX", StringComparison.OrdinalIgnoreCase));
        }
    }
}
