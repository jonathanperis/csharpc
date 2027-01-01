using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Csharpc.Driver;

/// <summary>How a hosted output links (docs/04-runtime.md, "Native hosting"): a shared library or not, the export symbols, the exports file.</summary>
public sealed record NativeLinkOptions(bool Shared, IReadOnlyList<string> Exports, string? ExportsFile, IReadOnlyList<string>? WasmExports = null);

/// <summary>
/// Linking. Like rustc and gollvm, csharpc delegates the final link to the system C toolchain
/// (clang as a linker driver), which knows the platform's crt objects, libc and linker flags.
/// </summary>
public sealed class Toolchain(CompilerOptions options, Csharpc.Llvm.TargetMachine target)
{
    /// <summary>-fexceptions: C# exceptions unwind through runtime frames (and, with runtime LTO,
    /// keeps clang from marking csrt functions nounwind, which would delete landing pads).
    /// -ffp-contract=off: clang's default fuses a*b+c into one FMA wherever the target has it
    /// (always on AArch64), which rounds differently from .NET's separate multiply and add.</summary>
    private static readonly string[] BaseRuntimeCFlags = ["-O2", "-std=c11", "-fPIC", "-ffp-contract=off"];
    private static readonly string[] UnwindRuntimeCFlags = ["-funwind-tables", "-fexceptions"];
    private static readonly string[] LeafRuntimeCFlags = ["-fno-exceptions"];
    private static readonly string[] ElfNoUnwindCFlags = ["-fno-unwind-tables", "-fno-asynchronous-unwind-tables"];

    /// <summary>
    /// Runtime C files that never throw a C# exception, never allocate on the GC heap (cannot throw OOM),
    /// and never call back into managed code (pal_calendarData.c invokes EnumCalendarInfoCallback and stays unwinding).
    /// Compiling them without -fexceptions lets LTO mark their calls nounwind and drops unused .eh_frame on ELF.
    /// </summary>
    private static bool IsPureLeafRuntimeFile(string source)
    {
        var fileName = Path.GetFileName(source);
        if (Path.GetFileName(Path.GetDirectoryName(source)) == "globalization")
            return !string.Equals(fileName, "pal_calendarData.c", StringComparison.Ordinal);
        return fileName is "signals.c" or "events.c";
    }

    private string[] ExceptionFlagsFor(string source)
    {
        if (target.IsWasm) return [];
        if (!IsPureLeafRuntimeFile(source)) return UnwindRuntimeCFlags;
        return !target.IsDarwin && !target.IsWindows && options.Sanitize is null
            ? [.. LeafRuntimeCFlags, .. ElfNoUnwindCFlags]
            : LeafRuntimeCFlags;
    }

    private static readonly string[] PortedCFlags = ["-DNDEBUG"];
    private string[] RuntimeCFlags => target.IsWasm
        ? [.. WasmRuntimeCFlags, .. SysrootFlags, .. Hardening.RuntimeCFlags(options.Hardening, target, lld: false), .. NurseryRuntimeCFlags, .. ExtraRuntimeCFlags]
        : [.. BaseRuntimeCFlags, .. SysrootFlags, .. (target.IsWindows ? WindowsRuntimeCFlags : []), .. Hardening.RuntimeCFlags(options.Hardening, target, SegmentMarkersLinked), .. SanitizerFlags, .. NurseryRuntimeCFlags, .. SharedLibraryRuntimeCFlags, .. ExtraRuntimeCFlags];

    /// <summary>$CSHARPC_RUNTIME_CFLAGS: extra flags for the runtime, e.g. -DCSRT_ALLOC_PROFILE (gc.c) when profiling.</summary>
    private static string[] ExtraRuntimeCFlags =>
        Environment.GetEnvironmentVariable("CSHARPC_RUNTIME_CFLAGS")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>EventSourceSupport=true: the runtime's events for in-process listeners (runtime/events.c, ADR 0024's addendum).</summary>
    private string[] EventsRuntimeCFlags => options.RuntimeEvents ? ["-DCSRT_RUNTIME_EVENTS"] : [];

    /// <summary>
    /// The runtime's page-aligned segment markers (Hardening.AlignsSegments: Linux AArch64 with lld) need csharpc's own lld link and
    /// its symbol-ordering file. A static archive (NativeLib=Static) is linked by the host's linker instead, where an empty 4 KiB-aligned
    /// .tdata section breaks the executable's local-exec TLS layout (GNU ld writes the TLS segment with 16-byte alignment while the
    /// offsets assumed 4 KiB): its runtime is built without them.
    /// </summary>
    private bool SegmentMarkersLinked => HasLld && options.Emit == EmitKind.Exe && options.NativeLib != NativeLibKind.Static;

    /// <summary>A shared library's runtime: thread-locals that work in a dlopen'ed image (csrt.h, CSRT_TLS_MODEL).</summary>
    private string[] SharedLibraryRuntimeCFlags => options.NativeLib == NativeLibKind.Shared ? ["-DCSRT_TLS_MODEL=\"global-dynamic\""] : [];

    /// <summary>--gc-nursery / CSHARPC_GC_NURSERY=1: runtime defaults the nursery on (still overridable with CSRT_GC_NURSERY=0).</summary>
    private string[] NurseryRuntimeCFlags => options.GcNursery ? ["-DCSRT_GC_NURSERY_DEFAULT"]
        : options.GcConcurrent && !target.IsWasm ? ["-DCSRT_GC_CONCURRENT"] : [];

    /// <summary>
    /// Windows: the UCRT's own printf family. _GNU_SOURCE/_POSIX_C_SOURCE would otherwise select
    /// MinGW's C99 replacement (__mingw_vfprintf: ~20 KB of pformat and gdtoa in every executable);
    /// the runtime only formats strings and integers, which the UCRT does the same way.
    /// </summary>
    private static readonly string[] WindowsRuntimeCFlags = ["-D__USE_MINGW_ANSI_STDIO=0"];

    /// <summary>wasm32: static executables (no -fPIC); LLVM 20+ uses finalized exnref EH (CSRT_WASM_EXNREF); +simd128 enables Wasm SIMD128 kernels.</summary>
    private string[] WasmRuntimeCFlags =>
    [
        "-O2", "-std=c11", "-ffp-contract=off",
        .. Csharpc.Wasm.ExnRefLowering.IsEnabled ? ["-DCSRT_WASM_EXNREF"] : Array.Empty<string>(),
        .. target.HasWasmFeature("simd128") ? ["-msimd128"] : Array.Empty<string>(),
    ];

    /// <summary>
    /// The WASI SDK (clang, wasm-ld, wasi-libc, compiler-rt): $WASI_SDK_PATH, else /opt/wasi-sdk. Its
    /// clang must be LLVM 20, like csharpc's (wasi-sdk 26-27), because the runtime's bitcode is linked
    /// into the program.
    /// </summary>
    private static string WasiSdk => Environment.GetEnvironmentVariable("WASI_SDK_PATH") is { Length: > 0 } sdk ? sdk : "/opt/wasi-sdk";

    private string? _resolvedCc;

    /// <summary>The C compiler and linker driver: --cc / $CSHARPC_CC, else clang (the WASI SDK's for wasm32, Android NDK's for Android).</summary>
    internal string CC => _resolvedCc ??= options.CC != "clang" || Environment.GetEnvironmentVariable("CSHARPC_CC") is not null ? options.CC
        : target.IsWasm ? Path.Combine(WasiSdk, "bin", OperatingSystem.IsWindows() ? "clang.exe" : "clang")
        : target.IsAndroid ? FindAndroidNdkClang(target.Triple)
        : SiblingClang() ?? HomebrewClang() ?? LinuxLlvmClang() ?? options.CC;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_ccVersions = new(StringComparer.Ordinal);

    /// <summary>
    /// First line of <c>CC --version</c>, included in the runtime cache key so changing PATH or upgrading clang
    /// behind the same <c>CC</c> path never reuses incompatible bitcode/objects (#968).
    /// </summary>
    private string CcVersion => s_ccVersions.GetOrAdd(CC, static cc => ProbeCcVersion(cc));

    /// <summary>LLVM major version of <see cref="CC"/> parsed from <c>--version</c>, or null if unknown or Apple clang.</summary>
    public int? CcLlvmMajorVersion => ParseClangLlvmMajor(CcVersion);

    /// <summary>Resolved C compiler / linker driver path for diagnostics.</summary>
    public string Cc => CC;

    /// <summary>Whether <see cref="CC"/> is Apple's clang wrapper (whose version numbering does not match upstream LLVM).</summary>
    public bool IsAppleClang => CcVersion.Contains("Apple clang", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether runtime LTO bitcode written by <see cref="CC"/> is readable by the loaded libLLVM.
    /// Newer compilers (e.g. NDK clang 19+ with libLLVM 18) and Apple clang emit bitcode attributes
    /// older libLLVM cannot parse.
    /// </summary>
    public bool SupportsRuntimeLto => !IsAppleClang && (CcLlvmMajorVersion is not { } major || major <= Csharpc.Llvm.Native.LlvmVersion.Major);

    /// <summary>
    /// Whether the target's linker supports relocatable partial linking (<c>clang -r -nostdlib</c>) to combine
    /// a program object and the cached runtime objects into a single <c>.o</c> file when runtime bitcode LTO is
    /// unavailable (e.g. Android NDK clang newer than libLLVM, Apple clang, or <c>--no-runtime-lto</c>).
    /// ELF (Linux, Android) and Mach-O (macOS) support <c>-r</c>; Windows COFF does not.
    /// </summary>
    public bool SupportsRelocatableLink => !target.IsWindows && !target.IsWasm;

    private static string ProbeCcVersion(string cc)
    {
        try
        {
            var psi = new ProcessStartInfo(cc) { RedirectStandardError = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi);
            if (p is null) return "";
            var err = p.StandardError.ReadToEndAsync();
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            _ = err.Result;
            if (p.ExitCode != 0) return "";
            var nl = stdout.IndexOfAny(['\r', '\n']);
            return (nl < 0 ? stdout : stdout[..nl]).Trim();
        }
        catch (System.ComponentModel.Win32Exception) { return ""; }
    }

    private static int? ParseClangLlvmMajor(string versionLine)
    {
        if (string.IsNullOrEmpty(versionLine) || versionLine.Contains("Apple clang", StringComparison.OrdinalIgnoreCase))
            return null;
        const string marker = "clang version ";
        var at = versionLine.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var start = at + marker.Length;
        var end = start;
        while (end < versionLine.Length && char.IsAsciiDigit(versionLine[end])) end++;
        return end > start && int.TryParse(versionLine[start..end], System.Globalization.CultureInfo.InvariantCulture, out var major) ? major : null;
    }

    /// <summary>
    /// Locates the Android NDK's clang for <paramref name="triple"/>: probes <c>ANDROID_NDK_HOME</c>,
    /// <c>ANDROID_NDK_ROOT</c>, <c>ANDROID_NDK_LATEST_HOME</c>, and the highest versioned directory under
    /// <c>ANDROID_HOME/ndk</c>, <c>ANDROID_SDK_ROOT/ndk</c>, or <c>/usr/local/lib/android/sdk/ndk</c>.
    /// </summary>
    private static string FindAndroidNdkClang(string triple)
    {
        List<string> candidates = [];
        foreach (var envVar in (ReadOnlySpan<string>)["ANDROID_NDK_HOME", "ANDROID_NDK_ROOT", "ANDROID_NDK_LATEST_HOME"])
            if (Environment.GetEnvironmentVariable(envVar) is { Length: > 0 } dir)
                candidates.Add(dir);
        foreach (var sdkEnv in (ReadOnlySpan<string>)["ANDROID_HOME", "ANDROID_SDK_ROOT"])
            if (Environment.GetEnvironmentVariable(sdkEnv) is { Length: > 0 } sdk)
                AddHighestNdkVersion(candidates, Path.Combine(sdk, "ndk"));
        AddHighestNdkVersion(candidates, "/usr/local/lib/android/sdk/ndk");

        string[] hostTags = OperatingSystem.IsMacOS() ? ["darwin-x86_64", "darwin-arm64"]
            : OperatingSystem.IsWindows() ? ["windows-x86_64"]
            : ["linux-x86_64", "linux-aarch64"];
        var wrapperSuffix = OperatingSystem.IsWindows() ? "-clang.cmd" : "-clang";
        var plainClang = OperatingSystem.IsWindows() ? "clang.exe" : "clang";

        foreach (var ndk in candidates.Distinct(StringComparer.Ordinal))
        {
            var prebuiltRoot = Path.Combine(ndk, "toolchains", "llvm", "prebuilt");
            if (!Directory.Exists(prebuiltRoot)) continue;
            IEnumerable<string> prebuilts = hostTags.Select(t => Path.Combine(prebuiltRoot, t)).Where(Directory.Exists);
            if (!prebuilts.Any())
                prebuilts = Directory.GetDirectories(prebuiltRoot).Order(StringComparer.Ordinal);
            foreach (var prebuilt in prebuilts)
            {
                var bin = Path.Combine(prebuilt, "bin");
                var wrapper = Path.Combine(bin, triple + wrapperSuffix);
                if (File.Exists(wrapper)) return wrapper;
                var clang = Path.Combine(bin, plainClang);
                if (File.Exists(clang)) return clang;
            }
        }
        throw new InvalidOperationException($"targeting '{triple}' needs the Android NDK: set ANDROID_NDK_HOME (or ANDROID_HOME/ndk) or pass --cc / CSHARPC_CC pointing to the NDK's clang");
    }

    private static void AddHighestNdkVersion(List<string> candidates, string ndkContainer)
    {
        if (!Directory.Exists(ndkContainer)) return;
        var dirs = Directory.GetDirectories(ndkContainer);
        if (dirs.Length == 0) return;
        Array.Sort(dirs, static (a, b) => CompareVersionDirs(Path.GetFileName(b), Path.GetFileName(a)));
        candidates.AddRange(dirs);
    }

    private static int CompareVersionDirs(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        var n = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < n; i++)
        {
            var sa = i < pa.Length ? pa[i] : "0";
            var sb = i < pb.Length ? pb[i] : "0";
            if (int.TryParse(sa, out var ia) && int.TryParse(sb, out var ib))
            {
                if (ia != ib) return ia.CompareTo(ib);
            }
            else
            {
                var c = StringComparer.Ordinal.Compare(sa, sb);
                if (c != 0) return c;
            }
        }
        return 0;
    }

    /// <summary>
    /// The clang of the LLVM install csharpc loaded libLLVM from (Homebrew's llvm@20/bin, /usr/lib/llvm-20/bin,
    /// or LLVM-MinGW's bin/ next to libLLVM-20.dll): the runtime's bitcode is read by that libLLVM, so a clang
    /// of the same install always matches, where clang on PATH (Apple clang, or another LLVM) may write bitcode
    /// it cannot read. Follows symlinks so Debian/Ubuntu's /usr/lib/&lt;triple&gt;/libLLVM-20.so.1 resolves to
    /// /usr/lib/llvm-20/lib/libLLVM.so.1 (#977).
    /// </summary>
    private static string? SiblingClang()
    {
        if (Csharpc.Llvm.Native.LoadedLibraryPath is not { } library || !Path.IsPathRooted(library)) return null;
        var clangName = OperatingSystem.IsWindows() ? "clang.exe" : "clang";
        string? resolved = null;
        try { resolved = File.ResolveLinkTarget(library, returnFinalTarget: true)?.FullName; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var candidate in (ReadOnlySpan<string?>)[library, resolved])
        {
            if (candidate is null || !Path.IsPathRooted(candidate)) continue;
            var dir = Path.GetDirectoryName(Path.GetFullPath(candidate));
            if (dir is null) continue;
            var sameDir = Path.Combine(dir, clangName);
            if (File.Exists(sameDir)) return sameDir;
            var parentBin = Path.GetFullPath(Path.Combine(dir, "..", "bin", clangName));
            if (File.Exists(parentBin)) return parentBin;
        }
        return null;
    }

    /// <summary>
    /// On macOS, when libLLVM was loaded from a bundle without a sibling clang (for example the standalone
    /// NativeAOT archive), prefer Homebrew's matching llvm@&lt;major&gt; clang over Apple clang on PATH (#988).
    /// </summary>
    private string? HomebrewClang()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var major = Csharpc.Llvm.Native.LlvmVersion.Major;
        foreach (var prefix in (ReadOnlySpan<string>)["/opt/homebrew/opt", "/usr/local/opt"])
        {
            var clang = Path.Combine(prefix, $"llvm@{major}", "bin", "clang");
            if (File.Exists(clang)) return clang;
        }
        return null;
    }

    /// <summary>
    /// On Linux, when libLLVM was loaded from a multiarch path whose real file lives outside
    /// <c>/usr/lib/llvm-&lt;major&gt;/lib</c> (Debian/Ubuntu's <c>libllvm20</c> puts the real library in
    /// <c>/usr/lib/&lt;multiarch&gt;/libLLVM.so.20.1</c>) or from a standalone bundle, prefer the matching
    /// <c>/usr/lib/llvm-&lt;major&gt;/bin/clang</c> over an unrelated <c>clang</c> on PATH.
    /// </summary>
    private static string? LinuxLlvmClang()
    {
        if (!OperatingSystem.IsLinux()) return null;
        var major = Csharpc.Llvm.Native.LlvmVersion.Major;
        var clang = $"/usr/lib/llvm-{major}/bin/clang";
        return File.Exists(clang) ? clang : null;
    }

    /// <summary>Validates --sysroot / $CSHARPC_SYSROOT eagerly so missing paths fail before front-end work (#980).</summary>
    public static string? ValidateSysroot(string? sysroot)
    {
        if (sysroot is null) return null;
        var full = Path.GetFullPath(sysroot);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"sysroot directory not found: '{full}'");
        return full;
    }

    private string? ResolvedSysroot => ValidateSysroot(options.Sysroot);

    /// <summary>Darwin SDK path: explicit --sysroot / $CSHARPC_SYSROOT, else $SDKROOT / xcrun.</summary>
    private string? DarwinSdk => ResolvedSysroot ?? MacSdk;

    /// <summary>Target sysroot flags forwarded to clang (Darwin uses -isysroot; other targets use --sysroot=).</summary>
    private string[] SysrootFlags => target.IsDarwin
        ? (DarwinSdk is { } sdk ? ["-isysroot", sdk] : [])
        : ResolvedSysroot is { } sysroot ? [$"--sysroot={sysroot}"] : [];

    private static string? s_macSdk;

    /// <summary>$SDKROOT, else `xcrun --sdk macosx --show-sdk-path` (macOS hosts with the Command Line Tools).</summary>
    private string? MacSdk => s_macSdk ??= Environment.GetEnvironmentVariable("SDKROOT") is { Length: > 0 } root ? root
        : OperatingSystem.IsMacOS() ? Capture("xcrun", ["--sdk", "macosx", "--show-sdk-path"]).Trim()
        : throw new InvalidOperationException($"targeting '{target.Triple}' needs the macOS SDK: set SDKROOT to its path");

    /// <summary>--sanitize: instrument the runtime (generated code is bounds/null-checked by construction).</summary>
    private string[] SanitizerFlags => options.Sanitize is { } list
        ? [$"-fsanitize={list}", "-fno-omit-frame-pointer", "-g", "-fno-sanitize-recover=undefined"]
        : [];

    private static string RuntimeDir => Path.Combine(AppContext.BaseDirectory, "runtime");

    /// <summary>
    /// Fingerprints the resolved C toolchain, link/runtime flags, target options, and shipped runtime C/header sources
    /// so <see cref="BuildCache"/> invalidates deterministically when any runtime source, flag, or linker changes.
    /// </summary>
    internal byte[] ComputeBuildFingerprint(string triple, IReadOnlyList<string>? nativeLinkArguments)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashPart(hasher, triple);
        AppendHashPart(hasher, CC);
        AppendHashPart(hasher, CcVersion);
        AppendHashPart(hasher, HasLld ? "1" : "0");
        AppendHashPart(hasher, ResolveLldForCc(CC, triple) ?? "");
        AppendHashPart(hasher, options.Sysroot ?? "");
        AppendHashPart(hasher, target.IsDarwin ? (DarwinSdk ?? "") : "");
        AppendHashPart(hasher, target.IsWasm ? WasiSdk : "");
        AppendHashPart(hasher, SegmentMarkersLinked ? "1" : "0");
        AppendHashPart(hasher, SupportsRuntimeLto ? "1" : "0");
        AppendHashPart(hasher, SupportsRelr(nativeLinkArguments) ? "1" : "0");
        AppendHashPart(hasher, SupportsRelocatableLink ? "1" : "0");
        AppendHashPart(hasher, "--runtime-cflags--");
        foreach (var flag in RuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--events-cflags--");
        foreach (var flag in EventsRuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--unwind-cflags--");
        foreach (var flag in UnwindRuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--leaf-cflags--");
        foreach (var flag in LeafRuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--ported-cflags--");
        foreach (var flag in PortedCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--sanitize-cflags--");
        foreach (var flag in SanitizerFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, options.Emit.ToString());
        AppendHashPart(hasher, options.NativeLib.ToString());
        AppendHashPart(hasher, options.Strip?.ToString() ?? "default");
        AppendHashPart(hasher, options.Static ? "1" : "0");
        AppendHashPart(hasher, options.Debug ? "1" : "0");
        AppendHashPart(hasher, options.Hardening.ToString());
        if (Directory.Exists(RuntimeDir))
        {
            var files = Directory.GetFiles(RuntimeDir, "*", SearchOption.AllDirectories)
                .Where(f => (f.EndsWith(".c", StringComparison.Ordinal) || f.EndsWith(".h", StringComparison.Ordinal))
                    && !(target.IsWasm && Path.GetFileName(Path.GetDirectoryName(f)) == "globalization")
                    && (target.IsWindows || Path.GetFileName(Path.GetDirectoryName(f)) != WindowsShimsDirectory))
                .Order(StringComparer.Ordinal);
            Span<byte> lengthPrefix = stackalloc byte[4];
            foreach (var f in files)
            {
                AppendHashPart(hasher, Path.GetRelativePath(RuntimeDir, f).Replace('\\', '/'));
                var bytes = File.ReadAllBytes(f);
                BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, bytes.Length);
                hasher.AppendData(lengthPrefix);
                hasher.AppendData(bytes);
            }
        }
        return hasher.GetHashAndReset();
    }

    /// <summary>Compiles every src/runtime/*.c once per (sources, target, cc) and caches the objects.</summary>
    public string[] RuntimeObjects(string triple) => CompileRuntime(triple, bitcode: false).Outputs;

    /// <summary>
    /// The runtime as LLVM bitcode, for whole-program LTO: linked into the program module before
    /// optimization so allocation and other hot helpers inline into user code (see RuntimeLto).
    /// </summary>
    public string[] RuntimeBitcode(string triple)
    {
        // The per-file bitcode is merged once into a single cached module, so each compile parses
        // and links one file instead of ~20 (link-runtime time roughly halves).
        var (parts, mergedHash) = CompileRuntime(triple, bitcode: true);
        var merged = Path.Combine(Path.GetDirectoryName(parts[0])!, "runtime-merged-" + mergedHash + ".bc");
        if (!File.Exists(merged))
        {
            var tmp = merged + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            RuntimeLto.Merge(parts, tmp);
            PublishCached(tmp, merged);
        }
        return [merged];
    }

    private (string[] Outputs, string MergedHash) CompileRuntime(string triple, bool bitcode)
    {
        if (!Directory.Exists(RuntimeDir)) throw new FileNotFoundException($"csharpc runtime not found at '{RuntimeDir}'");
        // Subdirectories hold ported native code (globalization/: .NET's System.Globalization.Native).
        // windows-shims/ is compiled separately by WindowsShimSupport; WASI has no dynamic loading, so no
        // ICU (programs run in invariant globalization mode there and the corelib's Interop.Globalization has stubs).
        var files = Directory.GetFiles(RuntimeDir, "*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".c") || f.EndsWith(".h"))
                && Path.GetFileName(Path.GetDirectoryName(f)) != WindowsShimsDirectory
                && !(target.IsWasm && Path.GetFileName(Path.GetDirectoryName(f)) == "globalization"))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var contents = files.ToDictionary(f => f, File.ReadAllText, StringComparer.Ordinal);
        // Key the cache on everything that affects the output, including the flags below. Files that don't include events.h
        // share their cached bitcode/objects across EventSourceSupport=false and true, avoiding recompiling all 17 C files.
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in files)
        {
            AppendHashPart(hasher, Path.GetRelativePath(RuntimeDir, f).Replace('\\', '/'));
            AppendHashPart(hasher, contents[f]);
        }
        AppendHashPart(hasher, triple);
        AppendHashPart(hasher, CC);
        AppendHashPart(hasher, CcVersion);
        foreach (var flag in RuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--unwind--");
        foreach (var flag in UnwindRuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--leaf--");
        foreach (var flag in LeafRuntimeCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--elf-no-unwind--");
        if (!target.IsWasm && !target.IsDarwin && !target.IsWindows && options.Sanitize is null)
            foreach (var flag in ElfNoUnwindCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, "--ported--");
        foreach (var flag in PortedCFlags) AppendHashPart(hasher, flag);
        AppendHashPart(hasher, bitcode ? "bc" : "o");
        var baseDigest = hasher.GetHashAndReset();
        var baseHash = Convert.ToHexString(baseDigest)[..16].ToLowerInvariant();
        var eventsFlags = EventsRuntimeCFlags;
        string eventsHash;
        if (eventsFlags.Length == 0)
        {
            eventsHash = baseHash;
        }
        else
        {
            hasher.AppendData(baseDigest);
            foreach (var flag in eventsFlags) AppendHashPart(hasher, flag);
            eventsHash = Convert.ToHexString(hasher.GetHashAndReset())[..16].ToLowerInvariant();
        }
        var cacheDir = CacheDir;

        List<string> outputs = [];
        List<(string Source, string Output, string[] ExtraFlags)> missing = [];
        foreach (var source in files.Where(f => f.EndsWith(".c")))
        {
            var usesEvents = eventsFlags.Length > 0 && contents[source].Contains("\"events.h\"", StringComparison.Ordinal);
            var hash = usesEvents ? eventsHash : baseHash;
            var output = Path.Combine(cacheDir, $"{Path.GetFileNameWithoutExtension(source)}-{hash}{(bitcode ? ".bc" : ".o")}");
            outputs.Add(output);
            if (!File.Exists(output)) missing.Add((source, output, usesEvents ? eventsFlags : []));
        }
        // A cache miss (first compile, or the runtime changed) compiles every missing file: one clang per thread.
        try { Parallel.ForEach(missing, Parallelism.Options, file => CompileRuntimeFile(file.Source, file.Output, bitcode, triple, file.ExtraFlags)); }
        catch (AggregateException e) { throw MaybeAddLinuxCrossSysrootHint(e.InnerExceptions[0], triple, nativeInputs: null); }
        return ([.. outputs], eventsHash);
    }

    /// <summary>src/runtime/windows-shims: code that only goes into a program that links .NET's Windows shims.</summary>
    private const string WindowsShimsDirectory = "windows-shims";

    /// <summary>
    /// The object with the MSVC runtime symbols .NET's Windows shim archives reference (msvc_compat.c), compiled
    /// once per (source, target, cc) and cached like the runtime. Separate from the runtime so that a program
    /// that links no shim doesn't carry it.
    /// </summary>
    private string WindowsShimSupport(string triple)
    {
        var source = Path.Combine(RuntimeDir, WindowsShimsDirectory, "msvc_compat.c");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(source) + triple + CC + "\n" + CcVersion)))[..16].ToLowerInvariant();
        var output = Path.Combine(CacheDir, $"msvc_compat-{hash}.o");
        if (File.Exists(output)) return output;
        var tmp = output + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        Run(CC, ["-c", "-O2", "-ffreestanding", "-fno-stack-protector", $"--target={triple}", source, "-o", tmp]);
        PublishCached(tmp, output);
        return output;
    }

    private void CompileRuntimeFile(string source, string output, bool bitcode, string triple, string[] extraFlags)
    {
        var tmp = output + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        string[] mode = bitcode ? ["-emit-llvm", "-c"] : ["-c"];
        // Ported .NET native code is built as .NET ships it: release, asserts off (they flag conditions
        // the code then handles, such as ICU failing to open a string search).
        string[] ported = Path.GetDirectoryName(source) != RuntimeDir.TrimEnd(Path.DirectorySeparatorChar) ? PortedCFlags : [];
        Run(CC, [.. mode, .. RuntimeCFlags, .. ExceptionFlagsFor(source), .. extraFlags, .. ported, $"--target={triple}", source, "-o", tmp]);
        PublishCached(tmp, output);
    }

    /// <summary>
    /// Moves a freshly compiled cache entry into place. Concurrent compilations (parallel test samples) may build the same
    /// entry at once; on Windows the move then fails while another process has the destination open for linking. The name
    /// is a hash of everything that affects the content, so an entry another process already wrote is the same: keep it.
    /// </summary>
    private static void PublishCached(string tmp, string output)
    {
        try { File.Move(tmp, output, overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(output))
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void AppendHashPart(IncrementalHash hasher, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        Span<byte> lengthPrefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, utf8.Length);
        hasher.AppendData(lengthPrefix);
        hasher.AppendData(utf8);
    }

    /// <summary>~/.cache/csharpc (or $XDG_CACHE_HOME/csharpc) without creating it.</summary>
    internal static string CacheDirectoryPath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"),
        "csharpc");

    /// <summary>~/.cache/csharpc (or $XDG_CACHE_HOME/csharpc): the runtime objects and the corelib assembly.</summary>
    internal static string CacheDirectory => CacheDir;

    private static string CacheDir
    {
        get
        {
            var dir = CacheDirectoryPath;
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static readonly string SegmentOrderFileName =
        $"segment-order-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Hardening.SegmentOrder)))[..16].ToLowerInvariant()}.txt";

    /// <summary>lld's --symbol-ordering-file for 4 KiB-granular separate code (Hardening.AlignsSegments), else null.</summary>
    private string? SegmentOrderFile()
    {
        if (!Hardening.AlignsSegments(options.Hardening, target, HasLld)) return null;
        var path = Path.Combine(CacheDir, SegmentOrderFileName);
        if (!File.Exists(path))
        {
            var tmp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, Hardening.SegmentOrder);
            PublishCached(tmp, path);
        }
        return path;
    }

    internal static void ValidateExportSymbol(string name)
    {
        if (string.IsNullOrEmpty(name))
            throw new InvalidOperationException("export symbol name cannot be empty");
        if (name[0] == '-')
            throw new InvalidOperationException($"export symbol '{name}' cannot start with '-'");
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)
                || ch is ';' or '{' or '}' or '*' or '?' or '[' or ']' or '"' or '\'' or '=' or '#' or ',' or ':')
                throw new InvalidOperationException($"export symbol '{name}' contains disallowed character U+{(int)ch:X4}");
        }
    }

    internal static void ValidateWasmExportSymbol(string name)
    {
        if (string.IsNullOrEmpty(name))
            throw new InvalidOperationException("export symbol name cannot be empty");
        if (name[0] == '-')
            throw new InvalidOperationException($"export symbol '{name}' cannot start with '-'");
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '=' or ';' or ',')
                throw new InvalidOperationException($"export symbol '{name}' contains disallowed character U+{(int)ch:X4}");
        }
    }

    /// <summary>
    /// The exports file as ILC writes it (--exportsfile): a newline-separated symbol list on WebAssembly, an ELF version script,
    /// an Apple exported-symbols list or a Windows .def, listing <paramref name="symbols"/> (docs/04-runtime.md, "Native hosting").
    /// </summary>
    public void WriteExportsFile(string path, IEnumerable<string> symbols, IReadOnlySet<string>? dataSymbols = null)
    {
        var list = symbols.ToList();
        if (target.IsWasm)
            foreach (var name in list) ValidateWasmExportSymbol(name);
        else
            foreach (var name in list) ValidateExportSymbol(name);
        var text = new StringBuilder();
        if (target.IsWasm)
            foreach (var name in list) text.Append(name).Append('\n');
        else if (target.IsDarwin) foreach (var name in list) text.Append('_').Append(name).Append('\n');
        else if (target.IsWindows)
        {
            text.Append("EXPORTS\n");
            foreach (var name in list)
            {
                text.Append("   ").Append(name);
                if (dataSymbols?.Contains(name) == true) text.Append(" DATA");
                text.Append('\n');
            }
        }
        else
        {
            text.Append("V1.0 {\n");
            if (list.Count > 0)
            {
                text.Append("    global:\n");
                foreach (var name in list) text.Append("        ").Append(name).Append(";\n");
            }
            text.Append("    local: *;\n};\n");
        }
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } directory) Directory.CreateDirectory(directory);
        File.WriteAllText(path, text.ToString());
    }

    /// <summary>
    /// NativeLib=Static: an archive of the program's objects and, unless they are linked into the module, the runtime's
    /// (NativeAOT's archive holds only its own object and leaves the runtime libraries to the host's link line; csharpc's
    /// is complete but for the system libraries: libm, pthreads, libdl).
    /// </summary>
    public void Archive(string triple, IReadOnlyList<string> programObjects, string output, bool runtimeLinkedIn, IReadOnlyList<string> otherInputs, Action<string>? onNote = null)
    {
        if (File.Exists(output)) File.Delete(output); // `ar r` would add to an old archive
        string[] runtime = runtimeLinkedIn ? [] : RuntimeObjects(triple);
        var arName = OperatingSystem.IsWindows() ? "llvm-ar.exe" : "llvm-ar";
        var ar = FindTool(arName) ?? (OperatingSystem.IsWindows() ? arName : "ar");
        Run(ar, ["rcs", output, .. programObjects, .. runtime]);
        if (otherInputs.Count > 0)
        {
            var note = $"csharpc: note: the host's link must also include: {string.Join(' ', otherInputs)}";
            if (onNote is not null) onNote(note);
            else Console.Error.WriteLine(note);
        }
    }

    /// <summary>
    /// Relocatable partial link (<c>ld -r</c> via <see cref="CC"/>): merges the program object(s) and the cached
    /// runtime objects into a single relocatable <c>.o</c> when runtime bitcode LTO is unavailable or disabled.
    /// </summary>
    public void CombineObjects(string triple, IReadOnlyList<string> programObjects, string output)
    {
        string[] runtime = RuntimeObjects(triple);
        string[] ldFlags = target.IsDarwin
            ? (Environment.GetEnvironmentVariable("CSHARPC_LD") == "lld" ? ["-fuse-ld=lld"] : [])
            : (HasLld ? ["-fuse-ld=lld"] : []);
        try
        {
            Run(CC, [$"--target={triple}", .. SysrootFlags, "-r", "-nostdlib", .. ldFlags, .. programObjects, .. runtime, "-o", output]);
        }
        catch (InvalidOperationException e)
        {
            throw MaybeAddLinuxCrossSysrootHint(e, triple, nativeInputs: null);
        }
    }

    private string? FindTool(string toolName) => FindToolNextToOrOnPath(CC, toolName);

    internal static string? FindToolNextToOrOnPath(string cc, string toolName)
    {
        if (Path.GetDirectoryName(cc) is { Length: > 0 } dir)
        {
            var sibling = Path.Combine(dir, toolName);
            if (File.Exists(sibling)) return sibling;
        }
        foreach (var dirEntry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (dirEntry.Length > 0 && File.Exists(Path.Combine(dirEntry, toolName)))
                return Path.Combine(dirEntry, toolName);
        return null;
    }

    /// <param name="programObjects">The program's objects (several when code generation ran in parallel).</param>
    /// <param name="runtimeLinkedIn">The runtime was already linked into the program as bitcode (LTO).</param>
    /// <param name="weakImports">Undefined extern_weak symbols (P/Invoke targets that may be missing).</param>
    /// <param name="archives">Static libraries after the runtime: .NET's native shims (NativeAotPack).</param>
    /// <param name="nativeInputs">The program's own link inputs after those (NativeAOT's NativeLibrary, NativeSystemLibrary and LinkerArg items).</param>
    /// <param name="hosting">A shared library, or an executable with exports (docs/04-runtime.md, "Native hosting").</param>
    public void Link(string triple, IReadOnlyList<string> programObjects, string output, bool runtimeLinkedIn = false, IReadOnlyList<string>? weakImports = null,
        IReadOnlyList<string>? archives = null, IReadOnlyList<string>? nativeInputs = null, NativeLinkOptions? hosting = null, IReadOnlyList<string>? orderedSymbols = null,
        string? tempDir = null, bool pgoGenerate = false, bool emitRelocs = false)
    {
        string[] runtime = [.. runtimeLinkedIn ? [] : RuntimeObjects(triple), .. archives ?? [], .. nativeInputs ?? []];
        string[] sanitize = options.Sanitize is { } list ? [$"-fsanitize={list}"] : [];
        string[] pgoLink = pgoGenerate ? ["-fprofile-generate"] : [];
        string[] relocFlags = emitRelocs ? ["-Wl,--emit-relocs"] : [];
        if (target.IsWasm)
        {
            if (Path.GetExtension(output).Length == 0) output += ".wasm";
            string[] reactorFlags = hosting?.Shared == true ? ["-mexec-model=reactor"] : [];
            var wasmExports = hosting?.WasmExports ?? [];
            foreach (var name in wasmExports) ValidateWasmExportSymbol(name);
            string[] exportFlags = [.. wasmExports.SelectMany(name => new[] { "-Xlinker", "--export=" + name })];
            Run(CC, [$"--target={triple}", .. SysrootFlags, .. reactorFlags, .. programObjects, .. runtime, .. WasmLinkFlags(), .. exportFlags, "-o", output]);
            return;
        }
        // MinGW's linker writes exactly the name it is given; gcc and .NET name executables *.exe.
        // Exports stay through --gc-sections / -dead_strip, also in an executable and with hidden visibility (as roots: -u);
        // a shared library, and an executable with an exports file, export what that file lists (NativeAOT's link).
        // Pass file paths and symbol names via -Xlinker (not -Wl,) so commas cannot split into extra linker flags.
        var exportNames = hosting?.Exports ?? [];
        foreach (var name in exportNames) ValidateExportSymbol(name);
        string[] exports = [.. exportNames.SelectMany(name => target.IsDarwin
            ? new[] { "-Xlinker", "-u", "-Xlinker", "_" + name }
            : ["-Xlinker", "--undefined=" + name])];
        string[] exportsFile = hosting?.ExportsFile is not { } file ? []
            : target.IsDarwin ? ["-Xlinker", "-exported_symbols_list", "-Xlinker", file]
            : target.IsWindows ? ["-Xlinker", "--exclude-all-symbols", "-Xlinker", $"--Xlink=/DEF:{file}"]
            : ["-Xlinker", "--version-script=" + file, .. hosting.Shared ? Array.Empty<string>() : ["-Wl,--export-dynamic"]];
        string[] shared = hosting?.Shared != true ? [] : target.IsDarwin ? ["-dynamiclib"] : ["-shared"];
        if (target.IsWindows && Path.GetExtension(output).Length == 0 && hosting?.Shared != true) output += ".exe";
        if (target.IsDarwin)
        {
            // Apple's linker rejects undefined symbols even when weak; -U lets each bind to null at
            // run time (EntryPointNotFoundException at the call, as on Linux).
            var weak = (weakImports ?? []).SelectMany(name => new[] { "-Xlinker", "-U", "-Xlinker", "_" + name });
            string[] installName = hosting?.Shared == true
                ? ["-Xlinker", "-install_name", "-Xlinker", "@rpath/" + Path.GetFileName(output)]
                : [];
            string? darwinOrderFile = null;
            try
            {
                string[] orderFlags = [];
                if (orderedSymbols is { Count: > 0 })
                {
                    darwinOrderFile = WriteTempOrderFile(orderedSymbols.Select(s => "_" + s), tempDir);
                    orderFlags = ["-Xlinker", "-order_file", "-Xlinker", darwinOrderFile];
                }
                Run(CC, [$"--target={triple}", .. SysrootFlags, .. shared, .. installName, .. programObjects, .. runtime, .. DarwinLinkFlags(), .. AppleShimLinkFlags(archives), .. weak, .. exports, .. exportsFile, .. orderFlags, .. pgoLink, .. sanitize, "-o", output]);
            }
            finally
            {
                if (darwinOrderFile is not null) try { File.Delete(darwinOrderFile); } catch (IOException) { }
            }
            // DWARF stays in the object files on macOS (the executable only records where): collect it
            // into output.dSYM before the temporary program object is deleted.
            if (options.Debug) Run(Environment.GetEnvironmentVariable("CSHARPC_DSYMUTIL") ?? "dsymutil", [output]);
            return;
        }
        if (target.IsWindows)
        {
            // .NET's shims are MSVC libraries: they name vcruntime symbols msvc_compat.c defines, and their
            // /DEFAULTLIB directives (LIBCMT, OLDNAMES, uuid) make MinGW's lld look for libraries that
            // don't exist there; the UCRT and kernel32 the shims also call are linked anyway.
            string[] shimSupport = archives is { Count: > 0 }
                ? [WindowsShimSupport(triple), "-Wl,--Xlink=-nodefaultlib:LIBCMT", "-Wl,--Xlink=-nodefaultlib:OLDNAMES", "-Wl,--Xlink=-nodefaultlib:uuid"]
                : [];
            string[] implib = hosting?.Shared == true
                ? ["-Xlinker", "--out-implib=" + (output.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? output[..^4] + ".lib" : output + ".lib")]
                : [];
            string[] excludeUnlisted = hosting?.Shared == true && hosting.ExportsFile is null
                ? ["-Xlinker", "--exclude-all-symbols"]
                : [];
            Run(CC, [$"--target={triple}", .. SysrootFlags, .. shared, .. programObjects, .. runtime, .. shimSupport, .. WindowsLinkFlags(), .. Hardening.WindowsLinkFlags(options.Hardening), .. exports, .. excludeUnlisted, .. exportsFile, .. implib, .. pgoLink, .. sanitize, "-o", output]);
            return;
        }
        var pie = !options.Static && hosting?.Shared != true;
        // ELF --as-needed ignores weak undefined symbols (STB_WEAK), so [DllImport("libm.so.6")] extern_weak
        // P/Invokes would fail to pull DT_NEEDED: libm.so.6 unless -lm is linked unconditionally when weakImports exist.
        string[] libm = weakImports is { Count: > 0 } ? ["-lm"] : ["-Wl,--push-state,--as-needed", "-lm", "-Wl,--pop-state"];
        var segmentOrder = SegmentOrderFile();
        string? tempOrderFile = null;
        try
        {
            string[] extraOrderFlags = [];
            if (orderedSymbols is { Count: > 0 })
            {
                if (!HasLld)
                    throw new InvalidOperationException("--order on Linux without lld is not supported by csharpc yet");
                if (segmentOrder is not null)
                {
                    tempOrderFile = WriteTempOrderFile(["csrt_code_start", .. orderedSymbols, "csrt_data_start"], tempDir);
                    segmentOrder = tempOrderFile;
                }
                else
                {
                    tempOrderFile = WriteTempOrderFile(orderedSymbols, tempDir);
                    extraOrderFlags = ["-Xlinker", "--symbol-ordering-file=" + tempOrderFile, "-Wl,--no-warn-symbol-ordering"];
                }
            }
            try
            {
                Run(CC, [$"--target={triple}", .. SysrootFlags, .. shared, .. programObjects, .. runtime, .. libm, "-pthread", .. LinkFlags(triple, nativeInputs), .. Hardening.LinkFlags(options.Hardening, segmentOrder, pie), .. extraOrderFlags, .. relocFlags, .. exports, .. exportsFile, .. pgoLink, .. sanitize, "-o", output]);
            }
            catch (InvalidOperationException e)
            {
                throw MaybeAddLinuxCrossSysrootHint(e, triple, nativeInputs);
            }
        }
        finally
        {
            if (tempOrderFile is not null) try { File.Delete(tempOrderFile); } catch (IOException) { }
        }
    }

    private static string WriteTempOrderFile(IEnumerable<string> symbols, string? tempDir)
    {
        var dir = tempDir is { Length: > 0 } ? tempDir : Path.GetTempPath();
        var path = Path.Combine(dir, $"csharpc-order-{Environment.ProcessId}-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(path, symbols);
        return path;
    }

    /// <summary>
    /// wasm-ld through the WASI SDK's clang (crt1-command.o, wasi-libc, compiler-rt builtins). The stack
    /// (8 MiB, the default main-thread stack of .NET on Linux) comes first in linear memory, so an
    /// overflow traps at address 0 instead of overwriting static data; the GC scans it (gc.c).
    /// </summary>
    private IEnumerable<string> WasmLinkFlags()
    {
        yield return "-Wl,--gc-sections";
        yield return "-Wl,--stack-first";
        yield return "-Wl,-z,stack-size=8388608";
        if (options.Strip ?? !options.Debug) yield return "-Wl,--strip-all";
    }

    /// <summary>
    /// PE/COFF counterparts of <see cref="LinkFlags"/>, for the MinGW-w64 toolchain (LLVM-MinGW: clang,
    /// lld, compiler-rt, libunwind, the UCRT). Everything but system DLLs is linked statically
    /// (-static: libunwind), so the executable runs without LLVM-MinGW's DLLs; the UCRT ships with
    /// Windows 10 and later. The runtime and libraries are named explicitly so a plain clang (not
    /// LLVM-MinGW's target wrapper) links the same way. No -pthread: the runtime implements the
    /// pthread subset it uses over Win32 (src/runtime/csrt_pthread.h), so winpthreads (~40 KB) is
    /// not linked, and a new use of a pthread function fails to link instead of pulling it back in.
    /// </summary>
    private IEnumerable<string> WindowsLinkFlags()
    {
        yield return "-fuse-ld=lld";
        yield return "-rtlib=compiler-rt";
        yield return "-unwindlib=libunwind";
        yield return "-static";
        yield return "-Wl,--gc-sections";
        yield return "-Wl,--icf=safe";
        yield return "-Wl,--no-insert-timestamp";
        // CoTaskMemAlloc/CoTaskMemFree: P/Invoke string returns and Marshal.*CoTaskMem*, as in .NET.
        yield return "-lole32";
        yield return "-lws2_32";  // System.Net.Sockets over Winsock
        yield return "-lntdll";   // RtlNtStatusToDosError: an I/O completion's NTSTATUS as the Win32 error (runtime/iocp.c)
        yield return "-lbcrypt";  // CNG, for the corelib's and CoreLib's direct imports (referenced imports only, so programs without them carry nothing)
        if (options.Strip ?? !options.Debug) yield return "-s";
    }

    /// <summary>
    /// Mach-O counterparts of <see cref="LinkFlags"/>: dead-stripping instead of section GC and local-
    /// and debug-symbol stripping (ld64 has no full -s). Apple's ld by default; CSHARPC_LD=lld selects
    /// ld64.lld (e.g. to cross-link from Linux). Hardening needs no linker flags: Mach-O executables are
    /// always PIE with a non-executable stack, and __DATA_CONST is read-only after binding.
    /// </summary>
    private IEnumerable<string> DarwinLinkFlags()
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_LD") == "lld") yield return "-fuse-ld=lld";
        yield return "-Wl,-dead_strip";
        if (options.Strip ?? !options.Debug) yield return "-Wl,-S,-x";
    }

    /// <summary>
    /// Additional linker inputs and flags that a standalone native object (<c>--emit obj</c> / <c>ilc -o:app.o</c>)
    /// needs when linked downstream outside csharpc (the runtime is already embedded via bitcode LTO or relocatable
    /// link; .NET native shims are not).
    /// </summary>
    public IReadOnlyList<string> ObjectLinkRequirements(string triple, IReadOnlyList<string> shimArchives, IReadOnlyList<string> nativeLinkArguments, bool runtimeEmbedded = false) =>
    [
        .. shimArchives,
        .. (target.IsDarwin ? AppleShimLinkFlags(shimArchives) : Array.Empty<string>()),
        .. (target.IsWindows && shimArchives.Count > 0
            ? [WindowsShimSupport(triple), "-Wl,--Xlink=-nodefaultlib:LIBCMT", "-Wl,--Xlink=-nodefaultlib:OLDNAMES", "-Wl,--Xlink=-nodefaultlib:uuid"]
            : Array.Empty<string>()),
        .. (runtimeEmbedded && options.Sanitize is { } sanitize ? [$"-fsanitize={sanitize}"] : Array.Empty<string>()),
        .. nativeLinkArguments,
    ];

    /// <summary>
    /// What the NativeAOT pack's Apple crypto shim (libSystem.Security.Cryptography.Native.Apple.a, macOS native TLS mode) needs at
    /// link time besides the archive: it holds Swift (CryptoKit) and Objective-C (Network.framework) objects, so the Swift runtime
    /// the OS ships in /usr/lib/swift (the SDK has only its stubs, under usr/lib/swift) and the system frameworks it calls. The
    /// objects carry autolink entries for most of them; the explicit flags keep the link working for lld and for a plain clang.
    /// libSystem.Net.Security.Native.a (GSS-API: Negotiate) adds GSS.framework.
    /// </summary>
    private IEnumerable<string> AppleShimLinkFlags(IReadOnlyList<string>? archives)
    {
        if (archives is null) yield break;
        if (archives.Any(a => Path.GetFileName(a).StartsWith("libSystem.Security.Cryptography.Native.Apple", StringComparison.Ordinal)))
        {
            if (DarwinSdk is { } sdk) yield return $"-L{sdk}/usr/lib/swift";
            yield return "-L/usr/lib/swift";
            yield return "-Wl,-rpath,/usr/lib/swift";
            yield return "-lobjc";
            yield return "-lswiftCore";
            yield return "-lswiftFoundation";
            foreach (var framework in new[] { "Security", "CoreFoundation", "Foundation", "CryptoKit", "Network" })
            {
                yield return "-framework";
                yield return framework;
            }
        }
        if (archives.Any(a => Path.GetFileName(a).StartsWith("libSystem.Net.Security.Native", StringComparison.Ordinal)))
        {
            yield return "-framework";
            yield return "GSS";
        }
    }

    /// <summary>
    /// Size-oriented link flags (see benchmarks/RESULTS.md, "Size and startup"): lld when available
    /// (it doesn't pad segments to page boundaries in the file), section GC, safe identical-code folding
    /// (`safe` keeps functions whose address is taken distinct, which delegate equality relies on),
    /// packed RELR relocations for PIE when the host glibc understands them, and stripping.
    /// </summary>
    private IEnumerable<string> LinkFlags(string triple, IReadOnlyList<string>? nativeInputs)
    {
        var lld = HasLld;
        if (lld) yield return "-fuse-ld=lld";
        yield return "-Wl,--gc-sections";
        if (lld) yield return "-Wl,--icf=safe";
        if (options.Static) yield return StaticFlag;
        else if (lld && SupportsRelr(nativeInputs)) yield return "-Wl,-z,pack-relative-relocs";
        if (target.IsAndroid && target.IsAArch64) yield return "-Wl,-z,max-page-size=16384";
        if ((options.Strip ?? !options.Debug) && options.BoltProfile is null) yield return "-s";
        else if (lld && options.Debug && LldSupportsZstdDebug(triple)) yield return "-Wl,--compress-debug-sections=zstd";
    }

    private bool SupportsRelr(IReadOnlyList<string>? nativeInputs)
    {
        // Only emit DT_RELR when linking against the host's own glibc >= 2.36 (Linux host, matching target
        // architecture, GNU ABI, no custom sysroot/dynamic-linker override). Covers both default native links
        // and explicit same-host --target links (e.g. `dotnet publish -r linux-x64`) without risking DT_RELR
        // on cross-targets or older target sysroots (< glibc 2.36 / < musl 1.2.4).
        if (!OperatingSystem.IsLinux() || !target.Triple.Contains("-linux-", StringComparison.Ordinal)) return false;
        if (target.IsAndroid || target.Triple.Contains("musl", StringComparison.Ordinal)) return false;
        if (!TargetMatchesHostArch() || options.Sysroot is { Length: > 0 } || HasCustomSysroot(nativeInputs)) return false;
        return HostGlibcAtLeast(2, 36);
    }

    private bool TargetMatchesHostArch() => System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => target.IsX86_64,
        System.Runtime.InteropServices.Architecture.Arm64 => target.IsAArch64,
        _ => false,
    };

    private static bool HasCustomSysroot(IReadOnlyList<string>? nativeInputs)
    {
        if (nativeInputs is null) return false;
        static bool IsCustomLinkerOption(string tok) =>
            tok == "--sysroot" || tok.StartsWith("--sysroot=", StringComparison.Ordinal)
            || tok == "--dynamic-linker" || tok.StartsWith("--dynamic-linker=", StringComparison.Ordinal)
            || tok == "-dynamic-linker" || tok.StartsWith("-dynamic-linker=", StringComparison.Ordinal)
            || tok.StartsWith("-I", StringComparison.Ordinal);

        for (var i = 0; i < nativeInputs.Count; i++)
        {
            var arg = nativeInputs[i];
            if (arg.StartsWith("--sysroot", StringComparison.Ordinal) || arg == "-isysroot")
                return true;
            if (arg.StartsWith("-Wl,", StringComparison.Ordinal))
            {
                foreach (var tok in arg[4..].Split(','))
                    if (IsCustomLinkerOption(tok)) return true;
            }
            else if (arg == "-Xlinker" && i + 1 < nativeInputs.Count)
            {
                if (IsCustomLinkerOption(nativeInputs[i + 1])) return true;
            }
        }
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Cc, string Triple), bool> s_lldZstdByCc = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Cc, string Triple), string?> s_lldPathByCc = new();

    private bool LldSupportsZstdDebug(string triple) =>
        s_lldZstdByCc.GetOrAdd((CC, triple), static key => ProbeLldZstd(key.Cc, key.Triple));

    private static bool ProbeLldZstd(string cc, string triple)
    {
        var lldPath = ResolveLldForCc(cc, triple);
        if (lldPath is null) return false;
        try
        {
            var psi = new ProcessStartInfo(lldPath) { RedirectStandardError = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("--compress-debug-sections=zstd");
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi);
            if (p is null) return false;
            var err = p.StandardError.ReadToEndAsync();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            _ = err.Result;
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static string? ResolveLldForCc(string cc, string triple) =>
        s_lldPathByCc.GetOrAdd((cc, triple), static key => ResolveLldForCcUncached(key.Cc, key.Triple));

    private static string? ResolveLldForCcUncached(string cc, string triple)
    {
        try
        {
            var psi = new ProcessStartInfo(cc) { RedirectStandardError = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add($"--target={triple}");
            psi.ArgumentList.Add("--print-prog-name=ld.lld");
            using var p = Process.Start(psi);
            if (p is not null)
            {
                var err = p.StandardError.ReadToEndAsync();
                var resolved = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                _ = err.Result;
                if (p.ExitCode == 0 && resolved.Length > 0 && (!Path.IsPathRooted(resolved) || File.Exists(resolved)))
                    return resolved;
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        if (Path.IsPathRooted(cc) && Path.GetDirectoryName(cc) is { Length: > 0 } dir)
        {
            var sibling = Path.Combine(dir, "ld.lld");
            if (File.Exists(sibling)) return sibling;
        }
        return null;
    }

    public bool SupportsSymbolOrdering => target.IsDarwin || (!target.IsWindows && !target.IsWasm && HasLld);

    private bool? _hasLld;

    private bool HasLld => _hasLld ??= Environment.GetEnvironmentVariable("CSHARPC_LD") switch
    {
        "lld" => true,
        { Length: > 0 } => false,
        _ => (ResolveLldForCc(CC, target.Triple) is { } lld && Path.IsPathRooted(lld) && File.Exists(lld))
            || (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(dir => dir.Length > 0 && File.Exists(Path.Combine(dir, "ld.lld"))),
    };

    /// <summary>static-pie keeps ASLR for static executables (glibc supports it via rcrt1.o).</summary>
    private const string StaticFlag = "-static-pie";

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "gnu_get_libc_version")]
    private static extern nint GnuGetLibcVersion();

    private static bool HostGlibcAtLeast(int major, int minor)
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return false;
            var text = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(GnuGetLibcVersion()) ?? "";
            return Version.TryParse(text, out var v) && (v.Major > major || (v.Major == major && v.Minor >= minor));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; } // musl etc.
    }

    private string Capture(string tool, string[] args)
    {
        var psi = new ProcessStartInfo(tool) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(psi)!;
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            _ = stderr.Result;
            if (process.ExitCode == 0) return stdout;
        }
        catch (System.ComponentModel.Win32Exception) { }
        throw new InvalidOperationException($"could not find the macOS SDK ('{tool} {string.Join(' ', args)}' failed); install the Xcode Command Line Tools or set SDKROOT");
    }

    private void Run(string tool, string[] args)
    {
        if (options.Verbose) Console.Error.WriteLine($"  $ {tool} {string.Join(' ', args)}");
        var psi = new ProcessStartInfo(tool) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"could not run '{tool}' ({e.Message}); install clang or pass --cc", e);
        }
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"'{tool}' failed with exit code {process.ExitCode}:\n{stdout}{stderr.Result}");
    }

    private Exception MaybeAddLinuxCrossSysrootHint(Exception e, string triple, IReadOnlyList<string>? nativeInputs)
    {
        if (e is not InvalidOperationException || e.InnerException is System.ComponentModel.Win32Exception)
            return e;
        if (!target.Triple.Contains("-linux-", StringComparison.Ordinal) || target.IsAndroid)
            return e;
        var targetMusl = target.Triple.Contains("musl", StringComparison.Ordinal);
        var hostIsGlibc = HostGlibcAtLeast(0, 0);
        if (OperatingSystem.IsLinux() && TargetMatchesHostArch() && targetMusl != hostIsGlibc)
            return e;
        if (options.Sysroot is not null || HasCustomSysroot(nativeInputs) || HasCustomSysroot(ExtraRuntimeCFlags))
            return e;
        return new InvalidOperationException(
            $"{e.Message}\nhint: cross-compiling for Linux target '{triple}' requires a target sysroot (libc headers and libraries). Pass --sysroot <dir> (or set CSHARPC_SYSROOT=<dir>).",
            e);
    }
}
