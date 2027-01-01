using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Profile data parsed from an indexed LLVM <c>.profdata</c> (via <c>llvm-profdata show</c>),
/// LLVM text <c>:ir</c>/<c>:csir</c> profile, or SamplePGO text profile. Used for profile-guided
/// devirtualization, hot/cold section placement, and linker symbol ordering.
/// </summary>
public sealed class PgoProfile
{
    public required Dictionary<string, ulong> CountsBySymbol { get; init; }
    public required Dictionary<string, ulong> CountsByNormalizedKey { get; init; }
    public required IReadOnlyList<string> HotSymbolsOrdered { get; init; }
    public required ulong MaxCount { get; init; }
    public required string Format { get; init; }

    public bool TryGetFunctionCount(string symbol, out ulong count)
    {
        var key = NormalizeSymbol(symbol);
        if (CountsBySymbol.TryGetValue(key, out count)) return true;
        if (SymbolOrder.TryNormalizeMangledMethod(key) is { } norm && CountsByNormalizedKey.TryGetValue(norm, out count))
            return true;
        count = 0;
        return false;
    }

    public bool IsHot(ulong count) => count > 0 && count >= Math.Max(1UL, MaxCount / 10_000UL);

    internal static string NormalizeSymbol(string name)
    {
        if (name.Length > 0 && name[0] == '\x01') name = name[1..];
        if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
        var sep = Math.Max(name.LastIndexOf(':'), name.LastIndexOf(';'));
        if (sep >= 0 && sep + 1 < name.Length)
        {
            name = name[(sep + 1)..];
            if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
        }
        return name;
    }
}

/// <summary>
/// End-to-end LLVM PGO and post-link layout support:
/// <list type="bullet">
///   <item><c>--pgo-gen[=&lt;path&gt;]</c>: IR instrumentation (<c>pgo-instr-gen,instrprof</c>) + <c>-fprofile-generate</c> runtime.</item>
///   <item><c>--pgo-use=&lt;profdata&gt;</c>: IR profile feedback (<c>pgo-instr-use</c>) + profile-ordered devirt, sections, and symbol ordering.</item>
///   <item><c>--sample-profile=&lt;prof&gt;</c>: SamplePGO (<c>sample-profile</c>) + profile-ordered devirt, sections, and symbol ordering.</item>
///   <item><c>--bolt=&lt;profile&gt;</c>: post-link <c>llvm-bolt</c> layout optimization on ELF targets linked with <c>--emit-relocs</c>.</item>
/// </list>
/// </summary>
public static class Pgo
{
    private static readonly Lock s_clLock = new();
    private static bool s_clConfigured;
    private static string? s_configuredUsePath;
    private static string? s_configuredSamplePath;

    /// <summary>Validates PGO/BOLT option combinations, target support, and input file presence.</summary>
    public static string? Validate(CompilerOptions options, string triple, bool wasm)
    {
        var modes = (options.PgoGenerate ? 1 : 0)
            + (options.PgoUseProfile is not null ? 1 : 0)
            + (options.SampleProfile is not null ? 1 : 0);
        if (modes > 1)
            return "--pgo-gen, --pgo-use, and --sample-profile are mutually exclusive";
        if (modes > 0 && wasm)
            return $"--pgo-gen / --pgo-use / --sample-profile for '{triple}' is not supported by csharpc yet";
        if (modes > 0 && options.OptLevel == 0)
            return "PGO flags (--pgo-gen / --pgo-use / --sample-profile) require optimization (-O1, -O2, -O3, -Os, or -Oz)";
        if (options.PgoUseProfile is { } usePath && !File.Exists(usePath))
            return $"--pgo-use: profile file '{usePath}' not found";
        if (options.SampleProfile is { } samplePath && !File.Exists(samplePath))
            return $"--sample-profile: profile file '{samplePath}' not found";
        if (options.BoltProfile is { } boltPath)
        {
            if (wasm || TargetMachine.IsDarwinTriple(triple) || TargetMachine.IsWindowsTriple(triple))
                return $"--bolt for '{triple}' is not supported by csharpc yet (ELF targets only)";
            if (options.Emit != EmitKind.Exe || options.NativeLib == NativeLibKind.Static)
                return "--bolt applies only to linked ELF executables or shared libraries";
            if (!File.Exists(boltPath))
                return $"--bolt: profile file '{boltPath}' not found";
        }
        return null;
    }

    private sealed class TempFileScope(string path) : IDisposable
    {
        public void Dispose()
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// Converts a text <c>:ir</c>/<c>:csir</c> profile into a temporary indexed <c>.profdata</c> file because
    /// LLVM's <c>pgo-instr-use</c> pass (<c>IndexedInstrProfReader</c>) requires binary indexed input.
    /// Returns a scope that deletes the temporary file when compilation finishes.
    /// </summary>
    public static IDisposable? PrepareUseProfile(CompilerOptions options, out string? effectiveUsePath, out string? error)
    {
        effectiveUsePath = options.PgoUseProfile;
        error = null;
        if (options.PgoUseProfile is not { } usePath || !IsTextInstrProfile(usePath))
            return null;
        var profdata = FindLlvmProfdata(options.CC);
        if (profdata is null)
        {
            error = "--pgo-use: text IR profile requires llvm-profdata on PATH (or set CSHARPC_LLVM_PROFDATA)";
            return null;
        }
        var tmpPath = Path.Combine(Path.GetTempPath(), $"csharpc-pgo-{Environment.ProcessId}-{Guid.NewGuid():N}.profdata");
        var psi = new ProcessStartInfo(profdata) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("merge");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(tmpPath);
        psi.ArgumentList.Add(usePath);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = $"--pgo-use: failed to start '{profdata}'";
                return null;
            }
            var stderrTask = proc.StandardError.ReadToEndAsync();
            _ = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            var stderr = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                try { File.Delete(tmpPath); }
                catch (IOException) { }
                error = $"--pgo-use: llvm-profdata merge failed (exit {proc.ExitCode}): {stderr.Trim()}";
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            try { File.Delete(tmpPath); }
            catch (IOException) { }
            error = $"--pgo-use: failed to index text IR profile with '{profdata}': {ex.Message}";
            return null;
        }
        effectiveUsePath = tmpPath;
        return new TempFileScope(tmpPath);
    }

    /// <summary>
    /// Configures LLVM's global profile path options (<c>-pgo-test-profile-file</c> / <c>-sample-profile-file</c>)
    /// before running <c>pgo-instr-use</c> or <c>sample-profile</c> through <c>LLVMRunPasses</c>.
    /// </summary>
    public static void ConfigureLlvmOptions(string? pgoUsePath, string? sampleProfilePath)
    {
        if (pgoUsePath is null && sampleProfilePath is null) return;
        lock (s_clLock)
        {
            if (s_clConfigured)
            {
                if (!string.Equals(s_configuredUsePath, pgoUsePath, StringComparison.Ordinal)
                    || !string.Equals(s_configuredSamplePath, sampleProfilePath, StringComparison.Ordinal))
                    throw new InvalidOperationException("LLVM PGO profile path cannot change within the same compiler process");
                return;
            }
            var args = new List<string> { "csharpc" };
            if (pgoUsePath is { } usePath) args.Add($"-pgo-test-profile-file={usePath}");
            if (sampleProfilePath is { } samplePath) args.Add($"-sample-profile-file={samplePath}");
            ParseLlvmCommandLine(args);
            s_configuredUsePath = pgoUsePath;
            s_configuredSamplePath = sampleProfilePath;
            s_clConfigured = true;
        }
    }

    private static unsafe void ParseLlvmCommandLine(IReadOnlyList<string> args)
    {
        var buffers = new byte[args.Count][];
        for (var i = 0; i < args.Count; i++)
            buffers[i] = Encoding.UTF8.GetBytes(args[i] + "\0");
        var handles = new GCHandle[args.Count];
        var argv = stackalloc byte*[args.Count];
        try
        {
            for (var i = 0; i < args.Count; i++)
            {
                handles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                argv[i] = (byte*)handles[i].AddrOfPinnedObject();
            }
            LLVMParseCommandLineOptions(args.Count, argv, null);
        }
        finally
        {
            for (var i = 0; i < args.Count; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
    }

    /// <summary>Prepends the active LLVM PGO pass prefix to <paramref name="basePipeline"/>.</summary>
    public static string BuildPipeline(string basePipeline, bool generate, bool use, bool sample)
    {
        if (generate) return "pgo-instr-gen,instrprof," + basePipeline;
        if (use) return "pgo-instr-use," + basePipeline;
        if (sample) return "sample-profile," + basePipeline;
        return basePipeline;
    }

    /// <summary>Resolves a <c>--pgo-gen=&lt;path&gt;</c> value while preserving an explicit trailing directory separator.</summary>
    public static string NormalizeGenOutputPath(string raw)
    {
        var endsWithSep = raw.EndsWith('/') || raw.EndsWith('\\');
        var full = Path.GetFullPath(raw);
        if (endsWithSep && !full.EndsWith(Path.DirectorySeparatorChar) && !full.EndsWith(Path.AltDirectorySeparatorChar))
            full += Path.DirectorySeparatorChar;
        return full;
    }

    /// <summary>
    /// When <c>--pgo-gen=&lt;path&gt;</c> specifies an output file or directory, defines <c>@__llvm_profile_filename</c>
    /// (matching <c>clang -fprofile-generate=&lt;path&gt;</c>) to override the weak default in <c>libclang_rt.profile</c>.
    /// <c>LLVM_PROFILE_FILE</c> in the environment still overrides it automatically at run time.
    /// </summary>
    public static void InjectProfileFilenameGlobal(LlvmModule module, LlvmContext llvm, string outputPath, bool windows)
    {
        if (string.IsNullOrEmpty(outputPath)) return;
        var effectivePath = Directory.Exists(outputPath) || outputPath.EndsWith('/') || outputPath.EndsWith('\\')
            ? Path.Combine(outputPath, "default_%m.profraw")
            : outputPath;
        var existing = LLVMGetNamedGlobal(module.Ref, "__llvm_profile_filename");
        if (!existing.IsNull) LLVMDeleteGlobal(existing);
        var pathBytes = Encoding.UTF8.GetBytes(effectivePath);
        var global = module.AddGlobal("__llvm_profile_filename", LLVMArrayType2(llvm.I8, (ulong)(pathBytes.Length + 1)),
            llvm.ConstCString(effectivePath), constant: true, LLVMLinkage.External);
        LLVMSetUnnamedAddress(global, 1);
        if (!windows) LLVMSetVisibility(global, HiddenVisibility);
    }

    /// <summary>Loads function counts from a <c>.profdata</c>, text <c>:ir</c>, or SamplePGO text file.</summary>
    public static PgoProfile? LoadProfile(CompilerOptions options, Action<string>? log)
    {
        if (options.PgoUseProfile is { } usePath)
        {
            if (IsTextInstrProfile(usePath))
                return ParseTextInstrProfile(File.ReadLines(usePath), "instr-text");
            var profdata = FindLlvmProfdata(options.CC);
            if (profdata is null)
            {
                log?.Invoke("PGO: llvm-profdata not found; skipping profile-ordered devirt/layout (LLVM pgo-instr-use still runs)");
                return null;
            }
            var psi = new ProcessStartInfo(profdata) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("show");
            psi.ArgumentList.Add("--all-functions");
            psi.ArgumentList.Add("--counts");
            psi.ArgumentList.Add(usePath);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            var stderr = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                log?.Invoke($"PGO: llvm-profdata show failed ({proc.ExitCode}): {stderr.Trim()}");
                return null;
            }
            return ParseProfdataShow(output);
        }
        if (options.SampleProfile is { } samplePath)
        {
            if (IsBinarySampleProfile(samplePath))
            {
                log?.Invoke("PGO: binary sample profile loaded by LLVM sample-profile (skipping C# text parser)");
                return null;
            }
            return ParseSampleTextProfile(File.ReadLines(samplePath));
        }
        return null;
    }

    internal static string? FindLlvmProfdata(string cc)
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_LLVM_PROFDATA") is { Length: > 0 } explicitTool && File.Exists(explicitTool))
            return explicitTool;
        var major = LlvmVersion.Major;
        if (Toolchain.FindToolNextToOrOnPath(cc, $"llvm-profdata-{major}") is { } versioned) return versioned;
        if (Toolchain.FindToolNextToOrOnPath(cc, "llvm-profdata") is { } plain) return plain;
        foreach (var candidate in (ReadOnlySpan<string>)[
            $"/usr/lib/llvm-{major}/bin/llvm-profdata",
            $"/opt/homebrew/opt/llvm@{major}/bin/llvm-profdata",
            $"/usr/local/opt/llvm@{major}/bin/llvm-profdata",
        ])
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Computes the object-cache fingerprint for a PGO/sample profile input, covering both the raw
    /// profile bytes and whether <see cref="LoadProfile"/> produced parsed counts (plus their digest),
    /// so installing or pointing <c>CSHARPC_LLVM_PROFDATA</c> at <c>llvm-profdata</c> invalidates stale objects.
    /// </summary>
    internal static byte[] ComputeCacheFingerprint(string profilePath, PgoProfile? profile)
    {
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hasher.AppendData(ObjectCache.HashFile(profilePath));
        hasher.AppendData([profile is null ? (byte)0 : (byte)1]);
        if (profile is not null)
        {
            static void AppendStr(System.Security.Cryptography.IncrementalHash h, string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                Span<byte> len = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
                h.AppendData(len);
                h.AppendData(bytes);
            }
            Span<byte> u64 = stackalloc byte[8];
            AppendStr(hasher, profile.Format);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(u64, profile.MaxCount);
            hasher.AppendData(u64);
            foreach (var (sym, count) in profile.CountsBySymbol.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                AppendStr(hasher, sym);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(u64, count);
                hasher.AppendData(u64);
            }
        }
        return hasher.GetHashAndReset();
    }

    private static bool IsTextInstrProfile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[64];
            var n = fs.Read(head);
            if (n >= 8 && head[0] == 0xff && head[1] == (byte)'l' && head[2] == (byte)'p' && head[3] == (byte)'r') return false;
            var text = Encoding.UTF8.GetString(head[..n]).TrimStart();
            return text.StartsWith(":ir", StringComparison.Ordinal)
                || text.StartsWith(":csir", StringComparison.Ordinal)
                || text.StartsWith("#", StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
    }

    private static bool IsBinarySampleProfile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            var n = fs.Read(head);
            // LLVM SampleProfile binary/extbinary magic starts with "SPB" / "SPFB" / 0xff.
            return n >= 4 && (head[0] == 0xff || (head[0] == 'S' && head[1] == 'P'));
        }
        catch (IOException) { return false; }
    }

    private static PgoProfile ParseProfdataShow(string output)
    {
        var counts = new Dictionary<string, ulong>(StringComparer.Ordinal);
        string? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line.StartsWith("Counters:", StringComparison.Ordinal)
                || line.StartsWith("Instrumentation level:", StringComparison.Ordinal)
                || line.StartsWith("Functions shown:", StringComparison.Ordinal)
                || line.StartsWith("Total functions:", StringComparison.Ordinal)
                || line.StartsWith("Maximum ", StringComparison.Ordinal)
                || line.StartsWith("Total ", StringComparison.Ordinal))
            {
                current = null;
                continue;
            }
            if (line.StartsWith("  ", StringComparison.Ordinal) && !line.StartsWith("    ", StringComparison.Ordinal) && line.EndsWith(':'))
            {
                current = PgoProfile.NormalizeSymbol(line[2..^1].Trim());
                continue;
            }
            if (current is not null && line.TrimStart().StartsWith("Block counts: [", StringComparison.Ordinal))
            {
                var start = line.IndexOf('[') + 1;
                var end = line.IndexOf(']');
                if (end > start)
                {
                    ulong maxBlock = 0;
                    foreach (var part in line[start..end].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        if (ulong.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > maxBlock)
                            maxBlock = v;
                    AddMax(counts, current, maxBlock);
                }
            }
        }
        return BuildProfile(counts, "profdata");
    }

    private static PgoProfile ParseTextInstrProfile(IEnumerable<string> lines, string format)
    {
        var counts = new Dictionary<string, ulong>(StringComparer.Ordinal);
        string? current = null;
        var expect = "";
        var remainingCounters = 0;
        var skippingValues = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                current = null;
                expect = "";
                remainingCounters = 0;
                skippingValues = false;
                continue;
            }
            if (line[0] == ':') continue;
            if (line[0] == '#')
            {
                if (line.Contains("Func Hash", StringComparison.Ordinal)) { expect = "hash"; skippingValues = false; }
                else if (line.Contains("Num Counters", StringComparison.Ordinal)) { expect = "num"; skippingValues = false; }
                else if (line.Contains("Counter Values", StringComparison.Ordinal)) { expect = "val"; skippingValues = false; }
                else { expect = ""; skippingValues = true; }
                continue;
            }
            if (skippingValues) continue;
            if (expect == "hash") { expect = ""; continue; }
            if (expect == "num")
            {
                int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out remainingCounters);
                expect = "";
                continue;
            }
            if (expect == "val" && current is not null)
            {
                if (ulong.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                {
                    AddMax(counts, current, v);
                    if (remainingCounters > 0 && --remainingCounters == 0) expect = "";
                    continue;
                }
                // Non-numeric line without a blank separator starts the next function record.
                remainingCounters = 0;
            }
            current = PgoProfile.NormalizeSymbol(line);
            expect = "";
            remainingCounters = 0;
            skippingValues = false;
        }
        return BuildProfile(counts, format);
    }

    private static PgoProfile ParseSampleTextProfile(IEnumerable<string> lines)
    {
        var counts = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            if (raw.Length == 0 || char.IsWhiteSpace(raw[0]) || raw[0] == '#') continue;
            var firstColon = raw.IndexOf(':');
            if (firstColon <= 0) continue;
            var secondColon = raw.IndexOf(':', firstColon + 1);
            var sym = PgoProfile.NormalizeSymbol(raw[..firstColon].Trim());
            var countSpan = secondColon > firstColon
                ? raw.AsSpan(firstColon + 1, secondColon - firstColon - 1)
                : raw.AsSpan(firstColon + 1);
            if (ulong.TryParse(countSpan.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var total))
                AddMax(counts, sym, total);
        }
        return BuildProfile(counts, "sample-text");
    }

    private static void AddMax(Dictionary<string, ulong> map, string key, ulong value)
    {
        if (map.TryGetValue(key, out var existing))
        {
            if (value > existing) map[key] = value;
        }
        else map[key] = value;
    }

    private static PgoProfile BuildProfile(Dictionary<string, ulong> counts, string format)
    {
        var byNorm = new Dictionary<string, ulong>(StringComparer.Ordinal);
        ulong max = 0;
        foreach (var (sym, count) in counts)
        {
            if (count > max) max = count;
            if (SymbolOrder.TryNormalizeMangledMethod(sym) is { } norm)
                AddMax(byNorm, norm, count);
        }
        var hot = counts
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .ToList();
        return new PgoProfile
        {
            CountsBySymbol = counts,
            CountsByNormalizedKey = byNorm,
            HotSymbolsOrdered = hot,
            MaxCount = max,
            Format = format,
        };
    }

    /// <summary>
    /// ELF: splits functions into <c>.text.hot.&lt;name&gt;</c> and <c>.text.unlikely.&lt;name&gt;</c> when
    /// the profile covers enough functions in <paramref name="module"/> to distinguish hot vs cold safely.
    /// </summary>
    public static int ApplyHotColdSections(LLVMModuleRef module, PgoProfile? profile, bool isElf)
    {
        if (!isElf || profile is null || profile.CountsBySymbol.Count == 0) return 0;
        var matched = 0;
        var total = 0;
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0) continue;
            total++;
            var name = TakeName(fn);
            if (name.Length > 0 && profile.TryGetFunctionCount(name, out var c) && c > 0) matched++;
        }
        if (matched < 2 || matched == total) return 0;
        var placed = 0;
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0) continue;
            var existing = LLVMGetSection(fn);
            if (existing != 0 && Marshal.PtrToStringUTF8(existing) is { Length: > 0 }) continue;
            var name = TakeName(fn);
            if (name.Length == 0) continue;
            if (profile.TryGetFunctionCount(name, out var count) && profile.IsHot(count))
            {
                LLVMSetSection(fn, ".text.hot." + name);
                placed++;
            }
            else if (profile.TryGetFunctionCount(name, out var zero) && zero == 0)
            {
                LLVMSetSection(fn, ".text.unlikely." + name);
                placed++;
            }
        }
        return placed;
    }

    /// <summary>Runs post-link <c>llvm-bolt</c> on an ELF executable built with <c>--emit-relocs</c>.</summary>
    public static void RunBolt(Toolchain toolchain, string inputExe, string outputExe, string boltProfile, Action<string>? log)
    {
        var bolt = Environment.GetEnvironmentVariable("CSHARPC_BOLT") is { Length: > 0 } envBolt && File.Exists(envBolt)
            ? envBolt
            : Toolchain.FindToolNextToOrOnPath(toolchain.CC, $"llvm-bolt-{LlvmVersion.Major}")
              ?? Toolchain.FindToolNextToOrOnPath(toolchain.CC, "llvm-bolt")
              ?? throw new InvalidOperationException("--bolt requires llvm-bolt on PATH (or set CSHARPC_BOLT to its path)");
        var psi = new ProcessStartInfo(bolt) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(inputExe);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputExe);
        psi.ArgumentList.Add($"-data={boltProfile}");
        psi.ArgumentList.Add("-reorder-blocks=ext-tsp");
        psi.ArgumentList.Add("-reorder-functions=hfsort");
        psi.ArgumentList.Add("-split-functions");
        psi.ArgumentList.Add("-split-all-cold");
        psi.ArgumentList.Add("-split-eh");
        psi.ArgumentList.Add("-dyno-stats");
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start '{bolt}'");
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"llvm-bolt failed (exit {proc.ExitCode}):\n{stderr}\n{stdout}".TrimEnd());
        log?.Invoke($"llvm-bolt optimized '{outputExe}' from '{boltProfile}'");
    }
}
