using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

class Program
{
    static void Main()
    {
        // Exactly one of the supported target OSes is true; unsupported ones are always false.
        int targetCount = (OperatingSystem.IsWindows() ? 1 : 0)
            + (OperatingSystem.IsLinux() ? 1 : 0)
            + (OperatingSystem.IsMacOS() ? 1 : 0)
            + (OperatingSystem.IsWasi() ? 1 : 0);
        Console.WriteLine($"targetCount={targetCount}");

        bool unsupported = OperatingSystem.IsBrowser()
            || OperatingSystem.IsFreeBSD()
            || OperatingSystem.IsAndroid()
            || OperatingSystem.IsIOS()
            || OperatingSystem.IsMacCatalyst()
            || OperatingSystem.IsTvOS()
            || OperatingSystem.IsWatchOS();
        Console.WriteLine($"unsupported={unsupported}");

        // OperatingSystem.IsOSPlatform string overloads and RuntimeInformation.IsOSPlatform agree.
        Console.WriteLine($"winMatch={OperatingSystem.IsWindows() == OperatingSystem.IsOSPlatform("windows") && OperatingSystem.IsWindows() == RuntimeInformation.IsOSPlatform(OSPlatform.Windows)}");
        Console.WriteLine($"linMatch={OperatingSystem.IsLinux() == OperatingSystem.IsOSPlatform("Linux") && OperatingSystem.IsLinux() == RuntimeInformation.IsOSPlatform(OSPlatform.Linux)}");
        Console.WriteLine($"macMatch={OperatingSystem.IsMacOS() == OperatingSystem.IsOSPlatform("OSX") && OperatingSystem.IsMacOS() == OperatingSystem.IsOSPlatform("macos") && OperatingSystem.IsMacOS() == RuntimeInformation.IsOSPlatform(OSPlatform.OSX)}");
        Console.WriteLine($"freebsd={RuntimeInformation.IsOSPlatform(OSPlatform.FreeBSD) || OperatingSystem.IsOSPlatform("FREEBSD")}");
        Console.WriteLine($"browser={OperatingSystem.IsOSPlatform("BROWSER")}");

        // Non-target OS version checks with constant non-negative arguments fold to false.
        bool versionUnsupported = OperatingSystem.IsIOSVersionAtLeast(15, 0)
            || OperatingSystem.IsMacCatalystVersionAtLeast(15, 0)
            || OperatingSystem.IsTvOSVersionAtLeast(15, 0)
            || OperatingSystem.IsWatchOSVersionAtLeast(8, 0)
            || OperatingSystem.IsAndroidVersionAtLeast(30, 0)
            || OperatingSystem.IsFreeBSDVersionAtLeast(13, 0);
        Console.WriteLine($"versionUnsupported={versionUnsupported}");

        // Pointer size, 64-bitness, endianness, and architecture are self-consistent across all targets.
        bool is64 = Environment.Is64BitProcess;
        Console.WriteLine($"ptrSizeMatch={IntPtr.Size == (is64 ? 8 : 4) && UIntPtr.Size == IntPtr.Size && Environment.Is64BitOperatingSystem == is64}");
        Console.WriteLine($"littleEndian={BitConverter.IsLittleEndian}");
        var arch = RuntimeInformation.ProcessArchitecture;
        bool archValid = is64
            ? (arch == Architecture.X64 || arch == Architecture.Arm64)
            : (arch == Architecture.Wasm || arch == Architecture.X86 || arch == Architecture.Arm);
        Console.WriteLine($"archValid={archValid}");

        // Single-write constant local reused across multiple branches (mirrors HostingHostBuilderExtensions).
        Console.WriteLine($"reused={ReuseSwitchAcrossBranches()}");
        Console.WriteLine($"forwarded={ForwardingWrapper()}");

        // Constant propagation must NOT miscompile merges, loops with back-edges, or Not/Neg.
        Console.WriteLine($"merge0={RuntimeMerge(false)} merge1={RuntimeMerge(true)}");
        Console.WriteLine($"loop={BackEdgeLoop(3)}");
        Console.WriteLine($"bitnot={BitNotAndNeg()}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string ReuseSwitchAcrossBranches()
    {
        bool isFreeBsd = OperatingSystem.IsFreeBSD();
        string tag = "a";
        if (isFreeBsd) tag += "-dead1";
        tag += "b";
        if (!isFreeBsd) tag += "c";
        if (isFreeBsd) tag += "-dead2";
        bool isLittle = BitConverter.IsLittleEndian;
        if (isLittle) tag += "d";
        if (!isLittle) tag += "-dead3";
        return tag;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsAlwaysFalseWrapper() => RuntimeInformation.IsOSPlatform(OSPlatform.FreeBSD);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsNegatedWrapper() => !OperatingSystem.IsBrowser();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string ForwardingWrapper()
    {
        string s = "";
        if (IsAlwaysFalseWrapper()) s += "bad";
        if (IsNegatedWrapper()) s += "ok";
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RuntimeMerge(bool flag)
    {
        int v = flag ? 1 : 0;
        if (v == 1) return 10;
        return 20;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int BackEdgeLoop(int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == 0) sum += 1;
            else sum += i * 10;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string BitNotAndNeg()
    {
        int z = 0;
        int nz = ~z;
        int one = 1;
        int neg = -one;
        string r = "";
        if (nz != 0) r += "not";
        if (neg < 0) r += "+neg";
        return r;
    }
}
