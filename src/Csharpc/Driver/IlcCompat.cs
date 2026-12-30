using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Csharpc.Frontend;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.Driver;

/// <summary>
/// Response-file expansion (@file.rsp) and NativeAOT <c>ilc</c> CLI compatibility
/// (<c>--ilc</c>, <c>CSHARPC_ILC_MODE=1</c>, or executable named <c>ilc</c> / <c>ilc-*</c>).
/// Translates the <c>.ilc.rsp</c> arguments emitted by .NET 11's <c>Microsoft.NETCore.Native.targets</c>
/// into <see cref="CompilerOptions"/> while routing NativeAOT/SDK framework assemblies through
/// csharpc's own corelib, <c>CsharpcUpstream</c>, and <c>FrameworkIl</c> pipeline.
/// </summary>
public static class IlcCompat
{
    public const string Usage = """
        csharpc --ilc — NativeAOT ilc-compatible CLI front-end for LLVM

        Usage: ilc <input.dll> [options] [@response-file.rsp...]
               csharpc --ilc <input.dll> [options] [@response-file.rsp...]

        Supported ilc options:
          -o, --out <path>                       Output file (.o/.obj emits a native object; otherwise exe/nativelib)
          -r, --reference <dll>                  Assembly reference (framework assemblies route via csharpc corelib/FrameworkIl)
          -O, --optimize | --Os | --Ot           Optimize (-O2 / -Os / -O2)
          -g, --debug | --gdwarf-5               Emit debug info
          --targetos <os>                        Target OS (linux, osx, win, wasi, android)
          --targetarch <arch>                    Target architecture (x64, arm64, wasm)
          --sysroot <dir>                        Target sysroot directory for cross-compilation (also $CSHARPC_SYSROOT)
          --instruction-set <list>               Target CPU / instruction sets (native, x86-64-v3, avx2, -avx2, ...)
          --parallelism <n>                      Maximum compilation threads
          --stacktracedata[:frames|lines|none]   Include or suppress stack-trace metadata
          --nostacktracedata                     Suppress stack-trace metadata
          --nativelib | --splitinit              Build native library / __managed__Main host entry
          --exportsfile <file>                   Write linker exports file
          --export-dynamic-symbol:<sym>          Retain and dynamically export a symbol
          --order <file>                         Order functions according to a symbol-order file (<IlcOrderFile>)
          --pgo-gen[=<path>]                     Instrument with LLVM IR PGO counters
          --pgo-use <profdata>                   Optimize using an LLVM IR profile (.profdata or text :ir)
          --sample-profile <file>                Optimize using an LLVM SamplePGO profile
          --bolt <profile>                       Run post-link llvm-bolt layout optimization (ELF targets)
          --export-unmanaged-entrypoints         Export [UnmanagedCallersOnly] methods in exports file
          --generateunmanagedentrypoints:<asm>[,HIDDEN]
          --directpinvoke:<name> | --directpinvokelist:<file>
          --feature:<k>=<v> | --runtimeopt:<k>=<v> | --runtimeknob:<k>=<v>
          --framework-native-path <dir>          Directory of .NET native shim archives
          --openssl-path <dir>                   Directory of bundled OpenSSL 3 libraries (Linux/Android)
          --cache-dir:<dir>                      Content-addressed build and object cache (also $CSHARPC_CACHE_DIR)
          --no-cache                             Disable both build and object caching (also $CSHARPC_NO_CACHE=1)
          --verbose                              Print compiler steps and diagnostics
          -v, --version | -?, -h, --help         Print version or help
        """;

    private static readonly HashSet<string> NativeAotRuntimeAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Private.CoreLib",
        "System.Private.StackTraceMetadata",
        "System.Private.TypeLoader",
        "System.Private.Reflection.Execution",
        "System.Private.DisabledReflection",
        "mscorlib",
        "netstandard",
    };

    private static readonly HashSet<string> NativeAotRuntimeExportSymbols = new(StringComparer.Ordinal)
    {
        // Emitted unconditionally by upstream Microsoft.NETCore.Native.targets for NativeAOT's debugger contract;
        // csharpc's C runtime does not define them, so passing them to the linker as --undefined would fail linking.
        "DotNetRuntimeContractDescriptor",
        "DotNetRuntimeDebugHeader",
    };

    private static readonly HashSet<string> FrameworkDirectPInvokeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Native",
        "System.Globalization.Native",
        "System.IO.Compression.Native",
        "System.Net.Security.Native",
        "System.Security.Cryptography.Native.OpenSsl",
        "System.Security.Cryptography.Native.Apple",
    };

    private static bool IsFrameworkDirectPInvoke(string entry)
    {
        var bang = entry.IndexOf('!');
        var module = bang < 0 ? entry : entry[..bang];
        return FrameworkDirectPInvokeModules.Contains(module);
    }

    private static bool IsIlCompilerWindowsApiList(string fullPath) =>
        Path.GetFileName(fullPath).Equals("WindowsAPIs.txt", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(fullPath) is { } dir
        && File.Exists(Path.Combine(dir, "Microsoft.NETCore.Native.Windows.targets"));

    /// <summary>True when invoked as <c>ilc</c> / <c>ilc-*</c>, with <c>CSHARPC_ILC_MODE=1</c>, or with <c>--ilc</c>.</summary>
    public static bool IsIlcInvocation(IReadOnlyList<string> args)
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_ILC_MODE") == "1") return true;
        if (IsIlcExecutableName(Environment.ProcessPath)) return true;
        if (Environment.GetCommandLineArgs() is [var arg0, ..] && IsIlcExecutableName(arg0)) return true;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--") break;
            if (args[i] == "--ilc") return true;
        }
        return false;
    }

    private static bool IsIlcExecutableName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Equals("ilc", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ilc-", StringComparison.OrdinalIgnoreCase);
    }

    private static Exception Error(string message, bool ilcMode) =>
        ilcMode ? new InvalidOperationException(message) : new ArgumentException(message);

    /// <summary>
    /// Expands <c>@path/to/file.rsp</c> arguments (recursively) for both general CLI and <c>ilc</c> mode.
    /// </summary>
    public static string[] ExpandResponseFiles(string[] args, ref bool ilcMode)
    {
        var result = new List<string>(args.Length);
        var active = new HashSet<string>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var stopOptions = false;
        foreach (var arg in args)
        {
            if (!stopOptions && arg == "--")
            {
                stopOptions = true;
                result.Add(arg);
                continue;
            }
            if (!stopOptions && arg.StartsWith('@'))
            {
                if (arg.Length == 1) throw Error("missing response file path after '@'", ilcMode);
                ExpandFile(arg[1..], parentDir: null, active, result, ref ilcMode);
                continue;
            }
            if (!stopOptions && !ilcMode && arg == "--ilc")
                ilcMode = true;
            result.Add(arg);
        }
        return [.. result];
    }

    private const int MaxResponseFileDepth = 32;
    private const int MaxSymlinkHops = 40;

    private static string ResolveCanonicalPath(string fullPath, string rawPath, IEqualityComparer<string> comparer, bool ilcMode)
    {
        var seen = new HashSet<string>(comparer);
        var current = fullPath;
        for (var hops = 0; ; hops++)
        {
            if (!seen.Add(current))
                throw Error($"circular response file symlink: '{rawPath}'", ilcMode);
            if (hops >= MaxSymlinkHops)
                throw Error($"too many levels of symbolic links for response file '{rawPath}'", ilcMode);
            string? target;
            try { target = new FileInfo(current).LinkTarget; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PathTooLongException or NotSupportedException)
            {
                throw Error($"cannot resolve response file '{rawPath}': {e.Message}", ilcMode);
            }
            if (string.IsNullOrEmpty(target))
                return current;
            var baseDir = Path.GetDirectoryName(current) ?? Path.GetPathRoot(current) ?? "";
            try
            {
                current = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(baseDir, target));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                throw Error($"invalid response file symlink target '{target}' for '{rawPath}': {e.Message}", ilcMode);
            }
        }
    }

    private static void ExpandFile(string rawPath, string? parentDir, HashSet<string> active, List<string> output, ref bool ilcMode)
    {
        if (active.Count >= MaxResponseFileDepth)
            throw Error($"response file nesting exceeds limit ({MaxResponseFileDepth}): '{rawPath}'", ilcMode);
        var candidate = rawPath;
        if (!Path.IsPathRooted(candidate) && !File.Exists(candidate) && parentDir is not null)
        {
            var relativeToParent = Path.Combine(parentDir, candidate);
            if (File.Exists(relativeToParent)) candidate = relativeToParent;
        }
        string fullPath;
        try { fullPath = Path.GetFullPath(candidate); }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw Error($"invalid response file path '{rawPath}': {e.Message}", ilcMode);
        }
        if (!File.Exists(fullPath)) throw Error($"response file '{rawPath}' not found", ilcMode);
        var canonical = ResolveCanonicalPath(fullPath, rawPath, active.Comparer, ilcMode);
        if (!active.Add(canonical)) throw Error($"circular response file reference: '{rawPath}'", ilcMode);
        try
        {
            var dir = Path.GetDirectoryName(fullPath);
            var stopOptions = false;
            foreach (var rawLine in File.ReadAllLines(fullPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                foreach (var token in TokenizeResponseLine(line, fullPath, ilcMode))
                {
                    if (!stopOptions && token == "--")
                    {
                        stopOptions = true;
                        output.Add(token);
                        continue;
                    }
                    if (!stopOptions && token.StartsWith('@'))
                    {
                        if (token.Length == 1) throw Error($"missing response file path after '@' in '{fullPath}'", ilcMode);
                        ExpandFile(token[1..], dir, active, output, ref ilcMode);
                        continue;
                    }
                    if (!stopOptions && !ilcMode && token == "--ilc")
                        ilcMode = true;
                    output.Add(token);
                }
            }
        }
        finally
        {
            active.Remove(canonical);
        }
    }

    private static List<string> TokenizeResponseLine(string line, string filePath, bool ilcMode)
    {
        if (!ilcMode) return SplitTokens(line, filePath, ilcMode: false);

        // ILCompiler response files emitted by MSBuild (WriteLinesToFile) place one option or path per line
        // without necessarily quoting paths that contain spaces (e.g. `-o:/dir with space/App.o` or `/dir with space/App.dll`).
        if (line[0] == '@')
        {
            if (line.Length > 1 && line[1] != '"')
            {
                var raw = line[1..];
                if (File.Exists(raw)
                    || (!Path.IsPathRooted(raw) && Path.GetDirectoryName(filePath) is { Length: > 0 } dir && File.Exists(Path.Combine(dir, raw))))
                    return [line];
            }
            return SplitTokens(line, filePath, ilcMode: true);
        }
        if (line[0] != '-')
        {
            return line[0] == '"'
                ? SplitTokens(line, filePath, ilcMode: true)
                : [UnquoteSingleToken(line, filePath, ilcMode: true)];
        }

        var firstWs = IndexOfUnquotedWhitespace(line);
        if (firstWs < 0)
            return [UnquoteSingleToken(line, filePath, ilcMode: true)];

        // `--opt:value with spaces` stays a single argument, while `-o out.o` or `-O --dehydrate` splits on whitespace.
        var head = line[..firstWs];
        if (head.IndexOfAny([':', '=']) >= 0)
            return [UnquoteSingleToken(line, filePath, ilcMode: true)];

        return SplitTokens(line, filePath, ilcMode: true);
    }

    private static int IndexOfUnquotedWhitespace(string line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\')
            {
                var bs = 0;
                while (i + bs < line.Length && line[i + bs] == '\\') bs++;
                if (i + bs < line.Length && line[i + bs] == '"')
                {
                    if (bs % 2 == 0) inQuotes = !inQuotes;
                    i += bs;
                }
                else
                {
                    i += bs - 1;
                }
                continue;
            }
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (!inQuotes && char.IsWhiteSpace(c)) return i;
        }
        return -1;
    }

    private static string UnquoteSingleToken(string line, string filePath, bool ilcMode)
    {
        var sb = new StringBuilder(line.Length);
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\')
            {
                var bs = 0;
                while (i + bs < line.Length && line[i + bs] == '\\') bs++;
                if (i + bs < line.Length && line[i + bs] == '"')
                {
                    sb.Append('\\', bs / 2);
                    if (bs % 2 == 1) sb.Append('"');
                    else inQuotes = !inQuotes;
                    i += bs;
                }
                else
                {
                    sb.Append('\\', bs);
                    i += bs - 1;
                }
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            sb.Append(c);
        }
        if (inQuotes) throw Error($"unterminated quote in response file '{filePath}'", ilcMode);
        return sb.ToString();
    }

    private static List<string> SplitTokens(string line, string filePath, bool ilcMode)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            var sb = new StringBuilder();
            var inQuotes = false;
            while (i < line.Length)
            {
                var c = line[i];
                if (!inQuotes && char.IsWhiteSpace(c)) break;
                if (c == '\\')
                {
                    var bs = 0;
                    while (i + bs < line.Length && line[i + bs] == '\\') bs++;
                    if (i + bs < line.Length && line[i + bs] == '"')
                    {
                        sb.Append('\\', bs / 2);
                        if (bs % 2 == 1) sb.Append('"');
                        else inQuotes = !inQuotes;
                        i += bs + 1;
                    }
                    else
                    {
                        sb.Append('\\', bs);
                        i += bs;
                    }
                    continue;
                }
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    i++;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            if (inQuotes) throw Error($"unterminated quote in response file '{filePath}'", ilcMode);
            tokens.Add(sb.ToString());
        }
        return tokens;
    }

    /// <summary>Parses <c>ilc</c>-compatible CLI arguments into <see cref="CompilerOptions"/>.</summary>
    public static CompilerOptions Parse(IReadOnlyList<string> args, out bool exitEarly)
    {
        exitEarly = false;
        // ilc compiles unoptimized unless -O / --Os / --Ot is passed.
        var o = new CompilerOptions { IlcMode = true, OptLevel = 0 };
        string? targetOs = null;
        string? targetArch = null;
        string? runtimeIdentifier = null;
        string? instructionSet = null;
        string? methodLayout = null;
        EmitKind? explicitEmit = null;
        var rawReferences = new List<string>();
        var inputs = new List<string>();
        var warnedFlags = new HashSet<string>(StringComparer.Ordinal);
        var onlyInputs = false;

        void WarnUnsupported(string flag, string message)
        {
            if (warnedFlags.Add(flag))
                o.Warnings.Add(message);
        }

        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (onlyInputs) { inputs.Add(a); continue; }
            if (a == "--") { onlyInputs = true; continue; }
            if (a == "--ilc") continue;
            if (!a.StartsWith('-')) { inputs.Add(a); continue; }

            var (name, inlineVal) = SplitOption(a);
            string TakeValue()
            {
                if (inlineVal is not null) return inlineVal;
                if (i + 1 < args.Count) return args[++i];
                throw new InvalidOperationException($"missing value for '{name}'");
            }
            void RejectValue()
            {
                if (inlineVal is not null) throw new InvalidOperationException($"option '{name}' does not take a value ('{a}')");
            }

            switch (name)
            {
                case "-?" or "-h" or "--help":
                    RejectValue();
                    Console.WriteLine(Usage);
                    exitEarly = true;
                    return o;
                case "-v" or "--version":
                    RejectValue();
                    Console.WriteLine($"csharpc {typeof(CompilerOptions).Assembly.GetName().Version} (ilc-compat)");
                    exitEarly = true;
                    return o;
                case "--verbose":
                    RejectValue();
                    o.Verbose = true;
                    break;
                case "-o" or "--out" or "--output":
                    o.Output = TakeValue();
                    break;
                case "--emit":
                    explicitEmit = TakeValue() switch
                    {
                        "exe" or "link" => EmitKind.Exe,
                        "obj" => EmitKind.Obj,
                        "asm" => EmitKind.Asm,
                        "llvm-ir" or "ll" => EmitKind.LlvmIr,
                        "llvm-bc" or "bc" => EmitKind.LlvmBc,
                        var k => throw new InvalidOperationException($"unknown --emit kind '{k}'"),
                    };
                    break;
                case "-r" or "--reference":
                    rawReferences.Add(TakeValue());
                    break;
                case "-O" or "--optimize":
                    RejectValue();
                    o.OptLevel = 2;
                    o.SizeLevel = 0;
                    o.OptLevelExplicit = true;
                    break;
                case "--Os" or "--optimize-space":
                    RejectValue();
                    o.OptLevel = 2;
                    o.SizeLevel = 1;
                    o.OptLevelExplicit = true;
                    break;
                case "--Ot" or "--optimize-time":
                    RejectValue();
                    o.OptLevel = 2;
                    o.SizeLevel = 0;
                    o.OptLevelExplicit = true;
                    break;
                case "-O0" or "-O1" or "-O2" or "-O3":
                    RejectValue();
                    o.OptLevel = name[2] - '0';
                    o.SizeLevel = 0;
                    o.OptLevelExplicit = true;
                    break;
                case "-Os" or "-Oz":
                    RejectValue();
                    o.OptLevel = 2;
                    o.SizeLevel = name == "-Os" ? 1 : 2;
                    o.OptLevelExplicit = true;
                    break;
                case "-g" or "--debug":
                    RejectValue();
                    o.Debug = true;
                    break;
                case "--gdwarf-5":
                    RejectValue();
                    o.Debug = true;
                    WarnUnsupported(name, "--gdwarf-5 is not supported by csharpc yet; emitting DWARF 4 debug info");
                    break;
                case "-g0":
                    RejectValue();
                    o.Debug = false;
                    break;
                case "--strip":
                    RejectValue();
                    o.Strip = true;
                    break;
                case "--no-strip":
                    RejectValue();
                    o.Strip = false;
                    break;
                case "--static":
                    RejectValue();
                    o.Static = true;
                    break;
                case "--targetos":
                    targetOs = TakeValue();
                    break;
                case "--targetarch":
                    targetArch = TakeValue();
                    break;
                case "--target":
                    o.Target = TakeValue();
                    break;
                case "--sysroot":
                {
                    var sysroot = TakeValue();
                    if (string.IsNullOrWhiteSpace(sysroot))
                        throw new InvalidOperationException("missing value for '--sysroot'");
                    o.Sysroot = sysroot;
                    break;
                }
                case "--instruction-set":
                    var isa = TakeValue();
                    instructionSet = instructionSet is null ? isa : instructionSet + "," + isa;
                    break;
                case "--cpu":
                    o.Cpu = TakeValue();
                    break;
                case "--features":
                    o.Features = TakeValue();
                    break;
                case "--parallelism" or "-j" or "--jobs":
                {
                    var text = TakeValue();
                    if (!int.TryParse(text, out var n) || n <= 0)
                        throw new InvalidOperationException($"'{name}' expects a positive integer, got '{text}'");
                    Parallelism.Threads = n;
                    break;
                }
                case var _ when a.StartsWith("-j", StringComparison.Ordinal) && a.Length > 2 && int.TryParse(a[2..], out var inlineJobs) && inlineJobs > 0:
                    Parallelism.Threads = inlineJobs;
                    break;
                case "--stacktracedata":
                {
                    string? mode = inlineVal;
                    if (mode is null && i + 1 < args.Count && args[i + 1] is var next && !next.StartsWith('-')
                        && (next.Equals("frames", StringComparison.OrdinalIgnoreCase)
                            || next.Equals("lines", StringComparison.OrdinalIgnoreCase)
                            || next.Equals("none", StringComparison.OrdinalIgnoreCase)))
                    {
                        mode = args[++i];
                    }
                    if (mode is null || mode.Equals("frames", StringComparison.OrdinalIgnoreCase) || mode.Equals("lines", StringComparison.OrdinalIgnoreCase))
                    {
                        o.StackTraces = true;
                        o.StackTraceLines = !string.Equals(mode, "frames", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (mode.Equals("none", StringComparison.OrdinalIgnoreCase))
                        o.StackTraces = false;
                    else
                        throw new InvalidOperationException($"unknown --stacktracedata value '{mode}' (expected frames, lines, or none)");
                    break;
                }
                case "--nostacktracedata":
                    RejectValue();
                    o.StackTraces = false;
                    break;
                case "--stack-traces":
                    RejectValue();
                    o.StackTraces = true;
                    o.StackTraceLines = true;
                    break;
                case "--nativelib":
                    o.NativeLib = inlineVal?.ToLowerInvariant() switch
                    {
                        null or "" or "shared" => NativeLibKind.Shared,
                        "static" => NativeLibKind.Static,
                        var other => throw new InvalidOperationException($"unknown --nativelib kind '{other}' (expected shared or static)"),
                    };
                    break;
                case "--splitinit":
                    RejectValue();
                    o.SplitInit = true;
                    break;
                case "--exportsfile":
                    o.ExportsFile = Path.GetFullPath(TakeValue());
                    break;
                case "--export-unmanaged-entrypoints":
                    RejectValue();
                    o.ExportUnmanagedEntryPoints = true;
                    break;
                case "--generateunmanagedentrypoints":
                    o.UnmanagedEntryPointAssemblies.Add(TakeValue());
                    break;
                case "--aggregateexe":
                {
                    var specifier = TakeValue();
                    var separatorIndex = specifier.IndexOf('=');
                    if (separatorIndex < 0)
                        throw new InvalidOperationException($"Invalid format for --aggregateexe: '{specifier}'. Missing '=' separator between assemblyName and MainEntryPointName. Expected format: assemblyName=MainEntryPointName.");
                    if (separatorIndex == 0 || separatorIndex != specifier.LastIndexOf('=') || separatorIndex == specifier.Length - 1)
                        throw new InvalidOperationException($"Invalid format for --aggregateexe: '{specifier}'. Expected format: assemblyName=MainEntryPointName with non-empty assemblyName and MainEntryPointName.");
                    o.AggregateExes.Add((specifier[..separatorIndex], specifier[(separatorIndex + 1)..]));
                    break;
                }
                case "--directpinvoke":
                {
                    var entry = TakeValue();
                    if (!IsFrameworkDirectPInvoke(entry))
                        o.DirectPInvokes.Add(entry);
                    break;
                }
                case "--directpinvokelist":
                {
                    var listPath = Path.GetFullPath(TakeValue());
                    if (!IsIlCompilerWindowsApiList(listPath))
                        o.DirectPInvokeLists.Add(listPath);
                    break;
                }
                case "--feature" or "--runtimeopt" or "--runtimeknob":
                {
                    var kv = TakeValue();
                    var eq = kv.IndexOf('=');
                    if (eq <= 0) throw new InvalidOperationException($"expected {name}:Key=Value, got '{kv}'");
                    var key = kv[..eq];
                    var val = kv[(eq + 1)..];
                    if (name == "--feature" && !bool.TryParse(val, out var featureFlag))
                        throw new InvalidOperationException($"expected {name}:Key=true|false, got '{kv}'");
                    var normalized = bool.TryParse(val, out var flag) ? (flag ? "true" : "false") : val;
                    o.RuntimeConfig.RemoveAll(entry => entry.Key == key);
                    o.RuntimeConfig.Add(new(key, normalized));
                    if (name == "--runtimeknob" && key == "RUNTIME_IDENTIFIER" && val.Length > 0)
                        runtimeIdentifier = val;
                    break;
                }
                case "--order":
                    o.OrderFile = Path.GetFullPath(TakeValue());
                    break;
                case "--no-cache":
                    RejectValue();
                    o.NoCache = true;
                    o.CacheDir = null;
                    break;
                case "--cache-dir":
                {
                    var dir = TakeValue();
                    if (string.IsNullOrWhiteSpace(dir)) throw new InvalidOperationException("missing value for '--cache-dir'");
                    o.NoCache = false;
                    o.CacheDir = Path.GetFullPath(dir);
                    break;
                }
                case "--pgo-gen":
                    o.PgoGenerate = true;
                    if (inlineVal is not null)
                    {
                        if (string.IsNullOrWhiteSpace(inlineVal)) throw new InvalidOperationException("missing value for '--pgo-gen'");
                        o.PgoGenOutputPath = Pgo.NormalizeGenOutputPath(inlineVal);
                    }
                    break;
                case "--pgo-use":
                {
                    var pgoUse = TakeValue();
                    if (string.IsNullOrWhiteSpace(pgoUse)) throw new InvalidOperationException("missing value for '--pgo-use'");
                    o.PgoUseProfile = Path.GetFullPath(pgoUse);
                    break;
                }
                case "--sample-profile":
                {
                    var sampleProf = TakeValue();
                    if (string.IsNullOrWhiteSpace(sampleProf)) throw new InvalidOperationException("missing value for '--sample-profile'");
                    o.SampleProfile = Path.GetFullPath(sampleProf);
                    break;
                }
                case "--bolt":
                {
                    var boltProf = TakeValue();
                    if (string.IsNullOrWhiteSpace(boltProf)) throw new InvalidOperationException("missing value for '--bolt'");
                    o.BoltProfile = Path.GetFullPath(boltProf);
                    break;
                }
                case "--method-layout":
                {
                    var layout = TakeValue();
                    if (!layout.Equals("explicit", StringComparison.OrdinalIgnoreCase)
                        && !layout.Equals("defaultsort", StringComparison.OrdinalIgnoreCase)
                        && !layout.Equals("default", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"unknown --method-layout value '{layout}' (expected DefaultSort or Explicit)");
                    methodLayout = layout;
                    break;
                }
                case "--descriptor":
                    o.Descriptors.Add(Path.GetFullPath(TakeValue()));
                    break;
                case "--rdxml":
                    o.RdXmlFiles.Add(Path.GetFullPath(TakeValue()));
                    break;
                case "--substitution":
                    o.Substitutions.Add(Path.GetFullPath(TakeValue()));
                    break;
                case "--framework-native-path":
                    o.FrameworkNativePath = Path.GetFullPath(TakeValue());
                    break;
                case "--openssl-path":
                {
                    var openSsl = TakeValue();
                    if (string.IsNullOrWhiteSpace(openSsl))
                        throw new InvalidOperationException("missing value for '--openssl-path'");
                    o.OpenSslPath = Path.GetFullPath(openSsl);
                    break;
                }
                case "--native-library":
                    o.NativeLibraries.Add(Path.GetFullPath(TakeValue()));
                    break;
                case "--native-system-library":
                    o.NativeSystemLibraries.Add(TakeValue());
                    break;
                case "--linker-arg":
                    o.LinkerArgs.Add(TakeValue());
                    break;
                case "--framework-il":
                    foreach (var item in TakeValue().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        if (item.Equals("none", StringComparison.OrdinalIgnoreCase)) o.FrameworkIlAutomatic = false;
                        else o.FrameworkIl.Add(item.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? item[..^4] : item);
                    break;
                case "--il-first":
                    o.IlFirst.AddRange(TakeValue().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--framework":
                    o.SharedFrameworks.Add(TakeValue());
                    break;
                case "--corelib":
                    o.CoreLibIl = TakeValue() switch
                    {
                        "il" => true,
                        "source" => false,
                        var other => throw new InvalidOperationException($"--corelib: expected 'il' or 'source', got '{other}'"),
                    };
                    break;
                case "--allow-unsupported":
                    RejectValue();
                    o.AllowUnsupported = true;
                    break;
                case "--shared-generics":
                    RejectValue();
                    o.SharedGenerics = true;
                    break;
                case "--no-shared-generics":
                    RejectValue();
                    o.SharedGenerics = false;
                    break;
                case "--no-runtime-lto":
                    RejectValue();
                    o.RuntimeLto = false;
                    break;
                case "--no-stack-allocation":
                    RejectValue();
                    o.StackAllocation = false;
                    break;
                case "--gc-nursery":
                    RejectValue();
                    o.GcNursery = true;
                    break;
                case "--gc-concurrent":
                    RejectValue();
                    o.GcConcurrent = true;
                    break;
                case "--hardening":
                    o.Hardening = Driver.Hardening.Parse(TakeValue());
                    break;
                case "--sanitize":
                    o.Sanitize = CompilerOptions.ValidateSanitize(TakeValue());
                    break;
                case "--cc":
                    o.CC = TakeValue();
                    break;
                case "--dump-il":
                    RejectValue();
                    o.DumpIl = true;
                    break;
                case "--dump-cfg":
                    RejectValue();
                    o.DumpCfg = true;
                    break;

                case "--export-dynamic-symbol":
                {
                    var raw = TakeValue();
                    var isData = raw.EndsWith(",DATA", StringComparison.OrdinalIgnoreCase);
                    var symbol = isData ? raw[..^",DATA".Length] : raw;
                    Toolchain.ValidateExportSymbol(symbol);
                    if (!NativeAotRuntimeExportSymbols.Contains(symbol))
                    {
                        if (!o.ExportDynamicSymbols.Contains(symbol, StringComparer.Ordinal))
                            o.ExportDynamicSymbols.Add(symbol);
                        if (isData)
                            o.ExportDynamicDataSymbols.Add(symbol);
                    }
                    break;
                }
                case "--completetypemetadata":
                    RejectValue();
                    WarnUnsupported(name, "--completetypemetadata is not supported by csharpc yet; complete reflection type metadata is not generated");
                    break;
                case "--defaultrooting":
                    RejectValue();
                    WarnUnsupported(name, "--defaultrooting is not supported by csharpc yet; default whole-assembly rooting is ignored");
                    break;
                case "--typemap-entry-assembly":
                {
                    var entryAsm = TakeValue().Split(',')[0].Trim();
                    if (entryAsm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entryAsm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        entryAsm = entryAsm[..^4];
                    if (entryAsm.Length > 0) o.TypeMapEntryAssembly = entryAsm;
                    break;
                }
                case "--dgmllog":
                {
                    var path = TakeValue();
                    if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("missing value for '--dgmllog'");
                    o.DgmlLogPath = Path.GetFullPath(path);
                    break;
                }
                case "--scandgmllog":
                {
                    var path = TakeValue();
                    if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("missing value for '--scandgmllog'");
                    o.ScanDgmlLogPath = Path.GetFullPath(path);
                    break;
                }
                case "--root":
                {
                    var rawRoot = TakeValue().Trim();
                    if (File.Exists(rawRoot))
                    {
                        var fullRoot = Path.GetFullPath(rawRoot);
                        if (!rawReferences.Contains(fullRoot, StringComparer.Ordinal))
                            rawReferences.Add(fullRoot);
                        var asmName = ReadAssemblySimpleName(fullRoot);
                        if (asmName.Length > 0 && !o.RootAssemblies.Contains(asmName, StringComparer.OrdinalIgnoreCase))
                            o.RootAssemblies.Add(asmName);
                    }
                    else
                    {
                        var asmName = rawRoot.Split(',')[0].Trim();
                        if (asmName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || asmName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            asmName = asmName[..^4];
                        if (asmName.Length > 0 && !o.RootAssemblies.Contains(asmName, StringComparer.OrdinalIgnoreCase))
                            o.RootAssemblies.Add(asmName);
                    }
                    break;
                }
                case "--satellite":
                    _ = TakeValue();
                    WarnUnsupported(name, "--satellite is not supported by csharpc yet; satellite resource assemblies are not loaded and neutral resources are used");
                    break;

                // Benign ILC metadata, warning, trimming, and diagnostics flags accepted cleanly.
                case "--dehydrate" or "--notrimwarn" or "--noaotwarn" or "--singlewarn" or "--warnaserror"
                    or "--scanreflection" or "--noinlinetls" or "--resilient"
                    or "--preinitstatics" or "--nopreinitstatics" or "--scan" or "--noscan"
                    or "--fulllog" or "--scanfulllog" or "--reachabilityinstrument"
                    or "--disable-generated-code-heuristics" or "--waitfordebugger":
                    RejectValue();
                    break;
                case "--reflectiondata":
                    if (TakeValue().Equals("all", StringComparison.OrdinalIgnoreCase)) o.ReflectionDataAll = true;
                    break;
                case "--nowarn" or "--warnaserr" or "--nowarnaserr" or "--singlewarnassembly" or "--nosinglewarnassembly"
                    or "--systemmodule"
                    or "--conditionalroot" or "--trim" or "--initassembly"
                    or "-m" or "--mibc" or "--metadatalog" or "--map" or "--mstat"
                    or "--sourcelink"
                    or "--methodbodyfolding" or "--max-vectort-bitwidth"
                    or "--win32resourcemodule" or "--ildump" or "--guard" or "--file-layout"
                    or "--codegenopt" or "--maxgenericcycle" or "--maxgenericcyclebreadth" or "--reachabilityuse"
                    or "--make-repro-path":
                    _ = TakeValue();
                    break;

                // Explicitly unsupported ILC modes.
                case "--multifile":
                    throw new InvalidOperationException("--multifile is not supported by csharpc yet: csharpc compiles closed-world assemblies");
                case "--singlemethodtypename" or "--singlemethodname" or "--singlemethodgenericarg":
                    throw new InvalidOperationException($"'{name}' (single-method compilation) is not supported by csharpc yet");
                case "--jitpath":
                    throw new InvalidOperationException("--jitpath is not supported by csharpc (csharpc uses LLVM, not RyuJIT)");

                default:
                    throw new InvalidOperationException($"unknown ilc option '{a}'");
            }
        }

        if (methodLayout is not null)
        {
            if (methodLayout.Equals("explicit", StringComparison.OrdinalIgnoreCase))
            {
                if (o.OrderFile is null)
                    WarnUnsupported("--method-layout", "--method-layout:explicit has no effect without --order");
            }
            else if (o.OrderFile is not null)
            {
                WarnUnsupported("--method-layout", $"--method-layout:{methodLayout} is not supported by csharpc yet; --order still controls symbol order");
            }
            else
            {
                WarnUnsupported("--method-layout", $"--method-layout:{methodLayout} is not supported by csharpc yet; default linker layout is used");
            }
        }

        if (inputs.Count == 0)
            throw new InvalidOperationException("no input assembly specified");
        if (inputs.Count > 1)
            throw new InvalidOperationException($"multiple primary input assemblies ({string.Join(", ", inputs)}) are not supported by csharpc yet; pass extra assemblies with -r:<dll>");

        var mainPath = Path.GetFullPath(inputs[0]);
        if (!File.Exists(mainPath))
            throw new FileNotFoundException($"input assembly '{inputs[0]}' not found");
        o.MainAssembly = mainPath;

        var outputIsObj = o.Output is { } outPath
            && (outPath.EndsWith(".o", StringComparison.OrdinalIgnoreCase)
                || outPath.EndsWith(".obj", StringComparison.OrdinalIgnoreCase));
        if (explicitEmit is { } emit)
        {
            if (outputIsObj && emit != EmitKind.Obj)
                throw new InvalidOperationException($"conflicting output options: '-o:{o.Output}' implies object emission (--emit obj), which conflicts with '--emit {FormatEmit(emit)}'");
            o.Emit = emit;
        }
        else if (outputIsObj)
        {
            o.Emit = EmitKind.Obj;
        }

        if (o.StackTraces is null
            && o.RuntimeConfig.LastOrDefault(kv => kv.Key == "System.Diagnostics.StackTrace.IsSupported").Value is { } traceFlag
            && bool.TryParse(traceFlag, out var traceSupported) && !traceSupported)
            o.StackTraces = false;

        if (o.Target is null && (targetOs is not null || targetArch is not null))
            o.Target = ResolveTargetTriple(targetOs, targetArch, runtimeIdentifier);

        if (instructionSet is not null)
            ApplyInstructionSet(o, instructionSet, o.Target ?? TargetMachine.HostTriple);

        RouteReferences(rawReferences, mainPath, o);
        return o;
    }

    private static string FormatEmit(EmitKind emit) => emit switch
    {
        EmitKind.Exe => "exe",
        EmitKind.Obj => "obj",
        EmitKind.Asm => "asm",
        EmitKind.LlvmIr => "llvm-ir",
        EmitKind.LlvmBc => "llvm-bc",
        _ => emit.ToString().ToLowerInvariant(),
    };

    private static (string Name, string? Value) SplitOption(string arg)
    {
        var colon = arg.IndexOf(':');
        var eq = arg.IndexOf('=');
        if (colon > 0 && (eq < 0 || colon < eq))
            return (arg[..colon], arg[(colon + 1)..]);
        if (eq > 0)
            return (arg[..eq], arg[(eq + 1)..]);
        return (arg, null);
    }

    private static string ResolveTargetTriple(string? targetOs, string? targetArch, string? runtimeIdentifier)
    {
        var os = (targetOs ?? (targetArch?.Equals("wasm", StringComparison.OrdinalIgnoreCase) == true
            ? "wasi"
            : OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")).ToLowerInvariant();
        var arch = (targetArch ?? (os == "wasi"
            ? "wasm"
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64")).ToLowerInvariant();
        var musl = runtimeIdentifier?.Contains("musl", StringComparison.OrdinalIgnoreCase) == true;

        return (os, arch) switch
        {
            ("linux", "x64") => musl ? "x86_64-unknown-linux-musl" : "x86_64-unknown-linux-gnu",
            ("linux", "arm64") => musl ? "aarch64-unknown-linux-musl" : "aarch64-unknown-linux-gnu",
            ("android" or "linux-bionic", "arm64") => $"aarch64-linux-android{TargetMachine.DefaultAndroidApiLevel}",
            ("android" or "linux-bionic", "x64") => $"x86_64-linux-android{TargetMachine.DefaultAndroidApiLevel}",
            ("osx" or "macos", "arm64") => $"arm64-apple-macosx{TargetMachine.DeploymentTarget}",
            ("osx" or "macos", "x64") => $"x86_64-apple-macosx{TargetMachine.DeploymentTarget}",
            ("win" or "windows", "x64") => "x86_64-w64-windows-gnu",
            ("win" or "windows", "arm64") => "aarch64-w64-windows-gnu",
            ("wasi", "wasm") => "wasm32-wasip1",
            _ => throw new InvalidOperationException($"target '--targetos:{os} --targetarch:{arch}' is not supported by csharpc yet"),
        };
    }

    private static void ApplyInstructionSet(CompilerOptions options, string instructionSet, string triple)
    {
        if (!InstructionSet.TryResolve(instructionSet, triple, out var cpu, out var features, out var optimistic, out var error, out var explicitCpu))
            throw new InvalidOperationException(error);
        if (cpu is not null)
            options.Cpu = explicitCpu ? cpu : options.Cpu ?? cpu;
        if (!string.IsNullOrEmpty(features))
            options.Features = string.IsNullOrEmpty(options.Features) ? features : $"{options.Features},{features}";
        options.OptimisticIsa = optimistic;
    }

    private static void RouteReferences(List<string> rawReferences, string mainAssemblyFullPath, CompilerOptions options)
    {
        var seenPaths = new HashSet<string>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        seenPaths.Add(mainAssemblyFullPath);
        var mainName = Path.GetFileNameWithoutExtension(mainAssemblyFullPath);
        var isAndroid = TargetMachine.IsAndroidTriple(options.Target ?? "");

        foreach (var spec in ExpandReferenceSpecs(rawReferences))
        {
            var fullPath = Path.GetFullPath(spec);
            var asmName = Path.GetFileNameWithoutExtension(fullPath);

            var keepAndroidCrypto = isAndroid
                && (asmName.Equals("System.Security.Cryptography", StringComparison.OrdinalIgnoreCase)
                    || asmName.Equals("System.Net.Security", StringComparison.OrdinalIgnoreCase))
                && File.Exists(fullPath)
                && HasAndroidCryptoNativeModuleRef(fullPath);

            if (!keepAndroidCrypto && IsFrameworkReference(spec, fullPath, asmName, out var isAspNetCore))
            {
                if (isAspNetCore && !options.SharedFrameworks.Contains("Microsoft.AspNetCore.App", StringComparer.OrdinalIgnoreCase))
                    options.SharedFrameworks.Add("Microsoft.AspNetCore.App");
                continue;
            }

            if (asmName.Equals(mainName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!File.Exists(fullPath))
                throw new InvalidOperationException($"referenced assembly '{spec}' not found");

            if (seenPaths.Add(fullPath))
                options.References.Add(fullPath);
        }
    }

    private static IEnumerable<string> ExpandReferenceSpecs(List<string> rawReferences)
    {
        foreach (var spec in rawReferences)
        {
            if (!spec.Contains('*') && !spec.Contains('?'))
            {
                yield return spec;
                continue;
            }
            var dir = Path.GetDirectoryName(spec);
            var pattern = Path.GetFileName(spec);
            var searchDir = string.IsNullOrEmpty(dir) ? Directory.GetCurrentDirectory() : dir;
            if (!Directory.Exists(searchDir))
                throw new InvalidOperationException($"reference directory '{searchDir}' not found");
            foreach (var match in Directory.EnumerateFiles(searchDir, pattern).Order(StringComparer.Ordinal))
                yield return match;
        }
    }

    private static bool IsFrameworkReference(string rawSpec, string fullPath, string asmName, out bool isAspNetCore)
    {
        isAspNetCore = false;
        if (NativeAotRuntimeAssemblies.Contains(asmName)) return true;

        var normalized = fullPath.Replace('\\', '/');
        if (normalized.Contains("/microsoft.aspnetcore.app.", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/shared/microsoft.aspnetcore.app/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/packs/microsoft.aspnetcore.app.ref/", StringComparison.OrdinalIgnoreCase))
        {
            isAspNetCore = true;
            return true;
        }
        if (normalized.Contains("/microsoft.netcore.app.", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/shared/microsoft.netcore.app/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/packs/microsoft.netcore.app.ref/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dir = Path.GetDirectoryName(fullPath);
        if (dir is not null)
        {
            if (SharedFramework.Directory is { } netcoreDir
                && string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(netcoreDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return true;
            if (SharedFramework.DirectoryOf("Microsoft.AspNetCore.App") is { } aspnetDir
                && string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(aspnetDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                isAspNetCore = true;
                return true;
            }
        }

        var dirHasCoreLib = dir is not null && (File.Exists(Path.Combine(dir, "System.Private.CoreLib.dll"))
            || File.Exists(Path.Combine(dir, "..", "native", "System.Private.CoreLib.dll"))
            || File.Exists(Path.Combine(dir, "..", "..", "native", "System.Private.CoreLib.dll")));

        var isBareName = string.IsNullOrEmpty(Path.GetDirectoryName(rawSpec));
        var isKnownNetCore = KnownNetCoreNames.Value.Contains(asmName);
        var isKnownAspNet = KnownAspNetCoreNames.Value.Contains(asmName);
        if (isKnownAspNet)
        {
            // Distinguish shared-framework Microsoft.AspNetCore.* from standalone user/NuGet DLLs only when in a pack/bare-missing/ref/facade.
            if ((isBareName && !File.Exists(fullPath)) || dirHasCoreLib || IsReferenceOrCoreLibFacade(fullPath))
            {
                isAspNetCore = true;
                return true;
            }
        }

        if (isKnownNetCore)
        {
            if (isBareName && !File.Exists(fullPath)) return true;
            if (dirHasCoreLib) return true;
            if (IsReferenceOrCoreLibFacade(fullPath)) return true;
        }

        // Handle NativeAOT/self-contained System.Private.* assemblies alongside CoreLib or bare pseudo-references.
        if (asmName.StartsWith("System.Private.", StringComparison.OrdinalIgnoreCase)
            && ((isBareName && !File.Exists(fullPath)) || dirHasCoreLib))
            return true;

        return false;
    }

    private static readonly Lazy<HashSet<string>> KnownNetCoreNames = new(() =>
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (SharedFramework.Directory is { } dir && Directory.Exists(dir))
            foreach (var dll in Directory.EnumerateFiles(dir, "*.dll"))
                names.Add(Path.GetFileNameWithoutExtension(dll));
        foreach (var r in RoslynFrontend.ReferenceAssemblies().OfType<PortableExecutableReference>())
            if (r.FilePath is { } p) names.Add(Path.GetFileNameWithoutExtension(p));
        return names;
    });

    private static readonly Lazy<HashSet<string>> KnownAspNetCoreNames = new(() =>
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (SharedFramework.DirectoryOf("Microsoft.AspNetCore.App") is { } dir && Directory.Exists(dir))
            foreach (var dll in Directory.EnumerateFiles(dir, "*.dll"))
                names.Add(Path.GetFileNameWithoutExtension(dll));
        return names;
    });

    private static bool HasAndroidCryptoNativeModuleRef(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) return false;
            var md = pe.GetMetadataReader();
            for (var i = 1; i <= md.GetTableRowCount(TableIndex.ModuleRef); i++)
            {
                var name = md.GetString(md.GetModuleReference(MetadataTokens.ModuleReferenceHandle(i)).Name);
                if (name is "libSystem.Security.Cryptography.Native.Android" or "System.Security.Cryptography.Native.Android")
                    return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
        return false;
    }

    private static string ReadAssemblySimpleName(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (pe.HasMetadata)
            {
                var md = pe.GetMetadataReader();
                if (md.IsAssembly)
                {
                    var name = md.GetString(md.GetAssemblyDefinition().Name);
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException) { }
        return Path.GetFileNameWithoutExtension(path);
    }

    private static bool IsReferenceOrCoreLibFacade(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) return false;
            var md = pe.GetMetadataReader();
            if (!md.IsAssembly) return false;
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attr = md.GetCustomAttribute(h);
                if (attr.Constructor.Kind == HandleKind.MemberReference
                    && md.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent is { Kind: HandleKind.TypeReference } parent
                    && md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name) == "ReferenceAssemblyAttribute")
                    return true;
            }
            // A pure CoreLib facade (like System.Runtime.dll) has no types other than <Module> and forwards to System.Private.CoreLib.
            if (md.TypeDefinitions.Count <= 1 && md.ExportedTypes.Count > 0)
            {
                foreach (var h in md.ExportedTypes)
                {
                    var e = md.GetExportedType(h);
                    if (e.Implementation.Kind == HandleKind.AssemblyReference
                        && md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)e.Implementation).Name)
                            .Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
        return false;
    }
}
