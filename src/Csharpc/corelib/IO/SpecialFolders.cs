// Environment.GetFolderPath on Unix: port of dotnet/runtime's Environment.GetFolderPathCore.Unix.cs
// (release/11.0, MIT): the XDG base directories and user-dirs.dirs, $HOME (or the password database).
// macOS's NSSearchPath folders come from NSFileManager as .NET's SystemNative_SearchPath; Windows uses SHGetKnownFolderPath.
#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Environment")]
    internal static unsafe class SpecialFolders
    {
        public static string GetFolderPath(Environment.SpecialFolder folder) => GetFolderPath(folder, Environment.SpecialFolderOption.None);

        public static string GetFolderPath(Environment.SpecialFolder folder, Environment.SpecialFolderOption option)
        {
            if (!Enum.IsDefined(option))
                throw new ArgumentOutOfRangeException("option", option, "Illegal enum value: " + option + ".");
#if CSHARPC_TARGET_WINDOWS
            return GetWindowsFolderPath(folder, option);
#else
            string path = GetSpecialFolder(folder) ?? string.Empty;
            if (path.Length == 0 || option == Environment.SpecialFolderOption.DoNotVerify || Readable(path)) return path;
            if (option == Environment.SpecialFolderOption.None) return string.Empty;
            Directory.CreateDirectory(path);
            return path;
#endif
        }

#if CSHARPC_TARGET_WINDOWS
        [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(byte* rfid, uint dwFlags, nint hToken, char** ppszPath);
        [DllImport("ole32.dll")] private static extern void CoTaskMemFree(void* pv);

        private static string GetWindowsFolderPath(Environment.SpecialFolder folder, Environment.SpecialFolderOption option)
        {
            ReadOnlySpan<byte> folderGuid;
            string fallbackEnv = null;
            switch (folder)
            {
                case Environment.SpecialFolder.System:
                    return Environment.SystemDirectory;
                case Environment.SpecialFolder.ApplicationData:
                    folderGuid = [0xDB, 0x85, 0xB6, 0x3E, 0xF9, 0x65, 0xF6, 0x4C, 0xA0, 0x3A, 0xE3, 0xEF, 0x65, 0x72, 0x9F, 0x3D];
                    fallbackEnv = "APPDATA";
                    break;
                case Environment.SpecialFolder.CommonApplicationData:
                    folderGuid = [0x82, 0x5D, 0xAB, 0x62, 0xC1, 0xFD, 0xC3, 0x4D, 0xA9, 0xDD, 0x07, 0x0D, 0x1D, 0x49, 0x5D, 0x97];
                    fallbackEnv = "ProgramData";
                    break;
                case Environment.SpecialFolder.LocalApplicationData:
                    folderGuid = [0x85, 0x27, 0xB3, 0xF1, 0xBA, 0x6F, 0xCF, 0x4F, 0x9D, 0x55, 0x7B, 0x8E, 0x7F, 0x15, 0x70, 0x91];
                    fallbackEnv = "LOCALAPPDATA";
                    break;
                case Environment.SpecialFolder.Cookies:
                    folderGuid = [0x5D, 0x76, 0x0F, 0x2B, 0xE9, 0xC0, 0x71, 0x41, 0x90, 0x8E, 0x08, 0xA6, 0x11, 0xB8, 0x4F, 0xF6];
                    break;
                case Environment.SpecialFolder.Desktop:
                case Environment.SpecialFolder.DesktopDirectory:
                    folderGuid = [0x3A, 0xCC, 0xBF, 0xB4, 0x2C, 0xDB, 0x4C, 0x42, 0xB0, 0x29, 0x7F, 0xE9, 0x9A, 0x87, 0xC6, 0x41];
                    break;
                case Environment.SpecialFolder.Favorites:
                    folderGuid = [0x61, 0xF7, 0x77, 0x17, 0xAD, 0x68, 0x8A, 0x4D, 0x87, 0xBD, 0x30, 0xB7, 0x59, 0xFA, 0x33, 0xDD];
                    break;
                case Environment.SpecialFolder.History:
                    folderGuid = [0x3B, 0x8A, 0xDC, 0xD9, 0x84, 0xB7, 0x2E, 0x43, 0xA7, 0x81, 0x5A, 0x11, 0x30, 0xA7, 0x59, 0x63];
                    break;
                case Environment.SpecialFolder.InternetCache:
                    folderGuid = [0xE8, 0x81, 0x24, 0x35, 0xBE, 0x33, 0x51, 0x42, 0xBA, 0x85, 0x60, 0x07, 0xCA, 0xED, 0xCF, 0x9D];
                    break;
                case Environment.SpecialFolder.Programs:
                    folderGuid = [0x77, 0x5D, 0x7F, 0xA7, 0x2B, 0x2E, 0xC3, 0x44, 0xA6, 0xA2, 0xAB, 0xA6, 0x01, 0x05, 0x4A, 0x51];
                    break;
                case Environment.SpecialFolder.MyComputer:
                    folderGuid = [0x7C, 0x83, 0xC0, 0x0A, 0xF8, 0xBB, 0x2A, 0x45, 0x85, 0x0D, 0x79, 0xD0, 0x8E, 0x66, 0x7C, 0xA7];
                    break;
                case Environment.SpecialFolder.MyMusic:
                    folderGuid = [0x71, 0xD5, 0xD8, 0x4B, 0x19, 0x6D, 0xD3, 0x48, 0xBE, 0x97, 0x42, 0x22, 0x20, 0x08, 0x0E, 0x43];
                    break;
                case Environment.SpecialFolder.MyPictures:
                    folderGuid = [0x30, 0x81, 0xE2, 0x33, 0x1E, 0x4E, 0x76, 0x46, 0x83, 0x5A, 0x98, 0x39, 0x5C, 0x3B, 0xC3, 0xBB];
                    break;
                case Environment.SpecialFolder.MyVideos:
                    folderGuid = [0x1D, 0x9B, 0x98, 0x18, 0xB5, 0x99, 0x5B, 0x45, 0x84, 0x1C, 0xAB, 0x7C, 0x74, 0xE4, 0xDD, 0xFC];
                    break;
                case Environment.SpecialFolder.Recent:
                    folderGuid = [0x81, 0xC0, 0x50, 0xAE, 0xD2, 0xEB, 0x8A, 0x43, 0x86, 0x55, 0x8A, 0x09, 0x2E, 0x34, 0x98, 0x7A];
                    break;
                case Environment.SpecialFolder.SendTo:
                    folderGuid = [0x6C, 0x03, 0x83, 0x89, 0xC0, 0x27, 0x4B, 0x40, 0x8F, 0x08, 0x10, 0x2D, 0x10, 0xDC, 0xFD, 0x74];
                    break;
                case Environment.SpecialFolder.StartMenu:
                    folderGuid = [0xC3, 0x53, 0x5B, 0x62, 0x48, 0xAB, 0xC1, 0x4E, 0xBA, 0x1F, 0xA1, 0xEF, 0x41, 0x46, 0xFC, 0x19];
                    break;
                case Environment.SpecialFolder.Startup:
                    folderGuid = [0xBB, 0x20, 0x7D, 0xB9, 0x6A, 0xF4, 0x97, 0x4C, 0xBA, 0x10, 0x5E, 0x36, 0x08, 0x43, 0x08, 0x54];
                    break;
                case Environment.SpecialFolder.Templates:
                    folderGuid = [0xE8, 0x93, 0x32, 0xA6, 0x4E, 0x66, 0xDB, 0x48, 0xA0, 0x79, 0xDF, 0x75, 0x9E, 0x05, 0x09, 0xF7];
                    break;
                case Environment.SpecialFolder.MyDocuments:
                    folderGuid = [0xD0, 0x9A, 0xD3, 0xFD, 0x8F, 0x23, 0xAF, 0x46, 0xAD, 0xB4, 0x6C, 0x85, 0x48, 0x03, 0x69, 0xC7];
                    break;
                case Environment.SpecialFolder.ProgramFiles:
                    folderGuid = [0xB6, 0x63, 0x5E, 0x90, 0xBF, 0xC1, 0x4E, 0x49, 0xB2, 0x9C, 0x65, 0xB7, 0x32, 0xD3, 0xD2, 0x1A];
                    fallbackEnv = "ProgramFiles";
                    break;
                case Environment.SpecialFolder.CommonProgramFiles:
                    folderGuid = [0x05, 0xED, 0xF1, 0xF7, 0x6D, 0x9F, 0xA2, 0x47, 0xAA, 0xAE, 0x29, 0xD3, 0x17, 0xC6, 0xF0, 0x66];
                    fallbackEnv = "CommonProgramFiles";
                    break;
                case Environment.SpecialFolder.AdminTools:
                    folderGuid = [0x70, 0xF1, 0x4E, 0x72, 0x2D, 0xA4, 0xEF, 0x4F, 0x9F, 0x26, 0xB6, 0x0E, 0x84, 0x6F, 0xBA, 0x4F];
                    break;
                case Environment.SpecialFolder.CDBurning:
                    folderGuid = [0x10, 0xAB, 0x52, 0x9E, 0x0D, 0xF8, 0xDF, 0x49, 0xAC, 0xB8, 0x43, 0x30, 0xF5, 0x68, 0x78, 0x55];
                    break;
                case Environment.SpecialFolder.CommonAdminTools:
                    folderGuid = [0x7D, 0x4E, 0x38, 0xD0, 0xC3, 0xBA, 0x97, 0x47, 0x8F, 0x14, 0xCB, 0xA2, 0x29, 0xB3, 0x92, 0xB5];
                    break;
                case Environment.SpecialFolder.CommonDocuments:
                    folderGuid = [0xAF, 0x24, 0x48, 0xED, 0xE4, 0xDC, 0xA8, 0x45, 0x81, 0xE2, 0xFC, 0x79, 0x65, 0x08, 0x36, 0x34];
                    break;
                case Environment.SpecialFolder.CommonMusic:
                    folderGuid = [0xB5, 0xFA, 0x14, 0x32, 0x57, 0x97, 0x98, 0x42, 0xBB, 0x61, 0x92, 0xA9, 0xDE, 0xAA, 0x44, 0xFF];
                    break;
                case Environment.SpecialFolder.CommonOemLinks:
                    folderGuid = [0xD0, 0xE2, 0xBA, 0xC1, 0xDF, 0x10, 0x34, 0x43, 0xBE, 0xDD, 0x7A, 0xA2, 0x0B, 0x22, 0x7A, 0x9D];
                    break;
                case Environment.SpecialFolder.CommonPictures:
                    folderGuid = [0x86, 0xFB, 0xEB, 0xB6, 0x07, 0x69, 0x3C, 0x41, 0x9A, 0xF7, 0x4F, 0xC2, 0xAB, 0xF0, 0x7C, 0xC5];
                    break;
                case Environment.SpecialFolder.CommonStartMenu:
                    folderGuid = [0x19, 0x57, 0x11, 0xA4, 0x2E, 0xD6, 0x1D, 0x49, 0xAA, 0x7C, 0xE7, 0x4B, 0x8B, 0xE3, 0xB0, 0x67];
                    break;
                case Environment.SpecialFolder.CommonPrograms:
                    folderGuid = [0x4E, 0xD4, 0x39, 0x01, 0xFE, 0x6A, 0xF2, 0x49, 0x86, 0x90, 0x3D, 0xAF, 0xCA, 0xE6, 0xFF, 0xB8];
                    break;
                case Environment.SpecialFolder.CommonStartup:
                    folderGuid = [0x35, 0xEA, 0xA5, 0x82, 0xCD, 0xD9, 0xC5, 0x47, 0x96, 0x29, 0xE1, 0x5D, 0x2F, 0x71, 0x4E, 0x6E];
                    break;
                case Environment.SpecialFolder.CommonDesktopDirectory:
                    folderGuid = [0x0D, 0x34, 0xAA, 0xC4, 0x0F, 0xF2, 0x63, 0x48, 0xAF, 0xEF, 0xF8, 0x7E, 0xF2, 0xE6, 0xBA, 0x25];
                    break;
                case Environment.SpecialFolder.CommonTemplates:
                    folderGuid = [0xE7, 0x37, 0x42, 0xB9, 0xAC, 0x57, 0x47, 0x43, 0x91, 0x51, 0xB0, 0x8C, 0x6C, 0x32, 0xD1, 0xF7];
                    break;
                case Environment.SpecialFolder.CommonVideos:
                    folderGuid = [0x3A, 0x18, 0x00, 0x24, 0x85, 0x61, 0xFB, 0x49, 0xA2, 0xD8, 0x4A, 0x39, 0x2A, 0x60, 0x2B, 0xA3];
                    break;
                case Environment.SpecialFolder.Fonts:
                    folderGuid = [0xB7, 0x8C, 0x22, 0xFD, 0x11, 0xAE, 0xE3, 0x4A, 0x86, 0x4C, 0x16, 0xF3, 0x91, 0x0A, 0xB8, 0xFE];
                    break;
                case Environment.SpecialFolder.NetworkShortcuts:
                    folderGuid = [0x53, 0xBF, 0xAB, 0xC5, 0x7F, 0xE1, 0x21, 0x41, 0x89, 0x00, 0x86, 0x62, 0x6F, 0xC2, 0xC9, 0x73];
                    break;
                case Environment.SpecialFolder.PrinterShortcuts:
                    folderGuid = [0x2D, 0x4E, 0xFC, 0x76, 0xAD, 0xD6, 0x19, 0x45, 0xA6, 0x63, 0x37, 0xBD, 0x56, 0x06, 0x81, 0x85];
                    break;
                case Environment.SpecialFolder.UserProfile:
                    folderGuid = [0x8F, 0x85, 0x6C, 0x5E, 0x22, 0x0E, 0x60, 0x47, 0x9A, 0xFE, 0xEA, 0x33, 0x17, 0xB6, 0x71, 0x73];
                    fallbackEnv = "USERPROFILE";
                    break;
                case Environment.SpecialFolder.CommonProgramFilesX86:
                    folderGuid = [0x24, 0x4D, 0x97, 0xDE, 0xC6, 0xD9, 0x3E, 0x4D, 0xBF, 0x91, 0xF4, 0x45, 0x51, 0x20, 0xB9, 0x17];
                    fallbackEnv = "CommonProgramFiles(x86)";
                    break;
                case Environment.SpecialFolder.ProgramFilesX86:
                    folderGuid = [0xEF, 0x40, 0x5A, 0x7C, 0xFB, 0xA0, 0xFC, 0x4B, 0x87, 0x4A, 0xC0, 0xF2, 0xE0, 0xB9, 0xFA, 0x8E];
                    fallbackEnv = "ProgramFiles(x86)";
                    break;
                case Environment.SpecialFolder.Resources:
                    folderGuid = [0x31, 0x0C, 0xD1, 0x8A, 0xDB, 0x2A, 0x96, 0x42, 0xA8, 0xF7, 0xE4, 0x70, 0x12, 0x32, 0xC9, 0x72];
                    break;
                case Environment.SpecialFolder.LocalizedResources:
                    folderGuid = [0x5E, 0x37, 0x00, 0x2A, 0x4C, 0x22, 0xDE, 0x49, 0xB8, 0xD1, 0x44, 0x0D, 0xF7, 0xEF, 0x3D, 0xDC];
                    break;
                case Environment.SpecialFolder.SystemX86:
                    folderGuid = [0xB0, 0x31, 0x52, 0xD6, 0xF1, 0xB2, 0x57, 0x48, 0xA4, 0xCE, 0xA8, 0xE7, 0xC6, 0xEA, 0x7D, 0x27];
                    break;
                case Environment.SpecialFolder.Windows:
                    folderGuid = [0x04, 0xF4, 0x8B, 0xF3, 0x43, 0x1D, 0xF2, 0x42, 0x93, 0x05, 0x67, 0xDE, 0x0B, 0x28, 0xFC, 0x23];
                    fallbackEnv = "windir";
                    break;
                default:
                    throw new ArgumentOutOfRangeException("folder", folder, "Illegal enum value: " + folder + ".");
            }

            char* pszPath = null;
            int hr;
            try
            {
                fixed (byte* rfid = folderGuid)
                    hr = SHGetKnownFolderPath(rfid, (uint)option, 0, &pszPath);
                if (hr == 0 && pszPath != null)
                    return new string(pszPath);
            }
            finally
            {
                if (pszPath != null) CoTaskMemFree(pszPath);
            }

            return fallbackEnv != null ? Environment.GetEnvironmentVariable(fallbackEnv) ?? string.Empty : string.Empty;
        }
#endif

#if !CSHARPC_TARGET_WINDOWS
#if CSHARPC_TARGET_WASI
        [DllImport("libc")] private static extern int access(byte* path, int mode);
#endif

        private static bool Readable(string path)
        {
            byte* p = Utf8.ToNative(path);
#if CSHARPC_TARGET_WASI
            int rv = access(p, 4 /* R_OK */);
#else
            int rv = SystemNative.access(p, 4 /* R_OK */);
#endif
            Libc.free(p);
            return rv == 0;
        }

        private static string GetSpecialFolder(Environment.SpecialFolder folder)
        {
            switch (folder)
            {
                case Environment.SpecialFolder.CommonApplicationData: return "/usr/share";
                case Environment.SpecialFolder.CommonTemplates: return "/usr/share/templates";
#if CSHARPC_TARGET_MACOS
                case Environment.SpecialFolder.ProgramFiles: return "/Applications";
                case Environment.SpecialFolder.System: return "/System";
#endif
            }
            string home = HomeDirectory();
            if (string.IsNullOrEmpty(home)) home = "/";
            switch (folder)
            {
                case Environment.SpecialFolder.UserProfile: return home;
                case Environment.SpecialFolder.Templates: return ReadXdgDirectory(home, "XDG_TEMPLATES_DIR", "Templates");
#if CSHARPC_TARGET_MACOS
                // NSSearchPathDirectory values (Interop.SearchPath.cs): the user domain's folder, whatever $HOME says (#315).
                case Environment.SpecialFolder.Desktop:
                case Environment.SpecialFolder.DesktopDirectory: return SearchPath(12 /* NSDesktopDirectory */);
                case Environment.SpecialFolder.ApplicationData:
                case Environment.SpecialFolder.LocalApplicationData: return SearchPath(14 /* NSApplicationSupportDirectory */);
                case Environment.SpecialFolder.MyDocuments: return SearchPath(9 /* NSDocumentDirectory */);
                case Environment.SpecialFolder.MyMusic: return SearchPath(18 /* NSMusicDirectory */);
                case Environment.SpecialFolder.MyVideos: return SearchPath(17 /* NSMoviesDirectory */);
                case Environment.SpecialFolder.MyPictures: return SearchPath(19 /* NSPicturesDirectory */);
                case Environment.SpecialFolder.InternetCache: return SearchPath(13 /* NSCachesDirectory */);
                case Environment.SpecialFolder.Fonts: return Path.Combine(home, "Library", "Fonts");
                case Environment.SpecialFolder.Favorites: return Path.Combine(home, "Library", "Favorites");
#else
                case Environment.SpecialFolder.Desktop:
                case Environment.SpecialFolder.DesktopDirectory: return ReadXdgDirectory(home, "XDG_DESKTOP_DIR", "Desktop");
                case Environment.SpecialFolder.ApplicationData: return XdgConfig(home);
                case Environment.SpecialFolder.LocalApplicationData:
                    string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                    if (data == null || !data.StartsWith('/')) data = Path.Combine(home, ".local", "share");
                    return data;
                case Environment.SpecialFolder.MyDocuments: return ReadXdgDirectory(home, "XDG_DOCUMENTS_DIR", "Documents");
                case Environment.SpecialFolder.MyMusic: return ReadXdgDirectory(home, "XDG_MUSIC_DIR", "Music");
                case Environment.SpecialFolder.MyVideos: return ReadXdgDirectory(home, "XDG_VIDEOS_DIR", "Videos");
                case Environment.SpecialFolder.MyPictures: return ReadXdgDirectory(home, "XDG_PICTURES_DIR", "Pictures");
                case Environment.SpecialFolder.Fonts: return Path.Combine(home, ".fonts");
#endif
            }
            if (!Enum.IsDefined(folder))
                throw new ArgumentOutOfRangeException("folder", folder, "Illegal enum value: " + folder + ".");
            return null;
        }

#if CSHARPC_TARGET_WASI
        private static string HomeDirectory() => Environment.GetEnvironmentVariable("HOME");
#else
#if CSHARPC_TARGET_MACOS
        // SystemNative_SearchPath (pal_searchpath.m) through the Objective-C runtime: the last URL NSFileManager gives for the directory in
        // the user domain, as a path, or null. Foundation is loaded on first use (no link-time framework).
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        [DllImport(ObjC)] private static extern nint objc_getClass(byte* name);
        [DllImport(ObjC)] private static extern nint sel_registerName(byte* name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nuint directory, nuint domains);
        [DllImport(ObjC)] private static extern nint objc_autoreleasePoolPush();
        [DllImport(ObjC)] private static extern void objc_autoreleasePoolPop(nint pool);
        private static volatile bool s_foundation;
        private static readonly object s_foundationLock = new object();

        private static nint Class(string name)
        {
            if (name.Length <= 120)
            {
                byte* buf = stackalloc byte[128];
                if (name.Length == 0) { buf[0] = 0; return objc_getClass(buf); }
                bool ascii = true;
                for (int i = 0; i < name.Length; i++)
                {
                    char c = name[i];
                    if (c >= 0x80) { ascii = false; break; }
                    buf[i] = (byte)c;
                }
                if (ascii) { buf[name.Length] = 0; return objc_getClass(buf); }
            }
            byte* text = Utf8.ToNative(name);
            nint result = objc_getClass(text);
            Libc.free(text);
            return result;
        }

        private static nint Sel(string name)
        {
            if (name.Length <= 120)
            {
                byte* buf = stackalloc byte[128];
                if (name.Length == 0) { buf[0] = 0; return sel_registerName(buf); }
                bool ascii = true;
                for (int i = 0; i < name.Length; i++)
                {
                    char c = name[i];
                    if (c >= 0x80) { ascii = false; break; }
                    buf[i] = (byte)c;
                }
                if (ascii) { buf[name.Length] = 0; return sel_registerName(buf); }
            }
            byte* text = Utf8.ToNative(name);
            nint result = sel_registerName(text);
            Libc.free(text);
            return result;
        }

        private static string SearchPath(int directory)
        {
            if (!s_foundation)
            {
                lock (s_foundationLock)
                {
                    if (!s_foundation)
                    {
                        nint loaded;
                        fixed (byte* framework = "/System/Library/Frameworks/Foundation.framework/Foundation\0"u8)
                            loaded = Posix.dlopen(framework, 1 /* RTLD_LAZY */);
                        if (loaded == 0) return null;
                        s_foundation = true;
                    }
                }
            }
            nint pool = objc_autoreleasePoolPush();
            try
            {
                nint fileManager = Send(Class("NSFileManager"), Sel("defaultManager"));
                if (fileManager == 0) return null;
                nint urls = Send(fileManager, Sel("URLsForDirectory:inDomains:"), (nuint)directory, 1 /* NSUserDomainMask */);
                nint url = urls == 0 ? 0 : Send(urls, Sel("lastObject"));
                nint path = url == 0 ? 0 : Send(url, Sel("path"));
                nint utf8 = path == 0 ? 0 : Send(path, Sel("UTF8String"));
                return utf8 == 0 ? null : Utf8.FromNative((byte*)utf8);
            }
            finally { objc_autoreleasePoolPop(pool); }
        }
#endif

        /// <summary>PersistedFiles.GetHomeDirectory: $HOME, else the password database's directory.</summary>
        private static string HomeDirectory()
        {
            string home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home)) return home;
            byte* passwd = stackalloc byte[48]; // Interop.Sys.Passwd: HomeDirectory at offset 32
            for (int size = 256; ; size *= 2)
            {
                byte[] buffer = new byte[size];
                fixed (byte* buf = buffer)
                {
                    int error = SystemNative.GetPwUidR(SystemNative.GetEUid(), passwd, buf, size);
                    if (error == 0) return Utf8.FromNative(*(byte**)(passwd + 32));
                    if (error != Posix.ERANGE) return null;
                }
                if (size > int.MaxValue / 2) return null;
            }
        }
#endif

        private static string XdgConfig(string home)
        {
            string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (config == null || !config.StartsWith('/')) config = Path.Combine(home, ".config");
            return config;
        }

        private static string ReadXdgDirectory(string homeDir, string key, string fallback)
        {
            string envPath = Environment.GetEnvironmentVariable(key);
            if (envPath != null && envPath.StartsWith('/')) return envPath;
            string userDirsPath = Path.Combine(XdgConfig(homeDir), "user-dirs.dirs");
            if (Readable(userDirsPath))
            {
                try
                {
                    using (var reader = new StreamReader(userDirsPath))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            int pos = 0;
                            SkipWhitespace(line, ref pos);
                            if (pos >= line.Length) continue;
                            if (!line.AsSpan(pos).StartsWith(key, StringComparison.Ordinal)) continue;
                            pos += key.Length;
                            SkipWhitespace(line, ref pos);
                            if (pos >= line.Length - 4 || line[pos] != '=') continue;
                            pos++;
                            SkipWhitespace(line, ref pos);
                            if (pos >= line.Length - 3 || line[pos] != '"') continue;
                            pos++;
                            bool relativeToHome = false;
                            const string RelativeToHomePrefix = "$HOME/";
                            if (line.AsSpan(pos).StartsWith(RelativeToHomePrefix, StringComparison.Ordinal))
                            {
                                relativeToHome = true;
                                pos += RelativeToHomePrefix.Length;
                            }
                            else if (line[pos] != '/') continue;
                            int endPos = line.IndexOf('"', pos);
                            if (endPos <= pos) continue;
                            return relativeToHome ? Path.Join(homeDir, line.Substring(pos, endPos - pos)) : line.Substring(pos, endPos - pos);
                        }
                    }
                }
                catch (Exception) { }
            }
            return Path.Combine(homeDir, fallback);
        }

        private static void SkipWhitespace(string line, ref int pos)
        {
            while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
        }
#endif
    }
}
