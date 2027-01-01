using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Csharpc.Frontend;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Csharpc.Wasm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Csharpc.Driver;

/// <summary>
/// Deterministic content-addressed whole-build cache (Tier 1), stored under <c>&lt;cacheDir&gt;/build/&lt;xx&gt;/&lt;key&gt;.*</c>.
/// Complements <see cref="ObjectCache"/> (Tier 2): identical inputs replay the linked executable or emitted object
/// plus sidecars and diagnostics without loading IL metadata, running Roslyn binding, lowering IR, optimizing, or linking.
/// </summary>
internal static class BuildCache
{
    private const string FormatTag = "csharpc-buildcache-v1";

    private static readonly string s_roslynVersion =
        typeof(CSharpCompilation).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?";

    private static readonly string s_hostOsFamily =
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    private static readonly string[] s_affectingEnvVars =
    [
        "CSHARPC_OPT_UNITS",
        "CSHARPC_OPT_TIERED",
        "CSHARPC_CODEGEN_UNITS",
        "CSHARPC_KEEP_VALUE_NAMES",
        "CSHARPC_ORDERED_REDUCTIONS",
        "CSHARPC_SHARED_GENERICS_EXCLUDE",
        "CSHARPC_RUNTIME_CFLAGS",
        "CSHARPC_LD",
        "CSHARPC_DSYMUTIL",
        "CSHARPC_LINUX_NATIVE_TLS",
        "CSHARPC_LLVM_PROFDATA",
        "CSHARPC_WASM_EH",
        "CSHARPC_NO_GENERATORS",
        "CSHARPC_NO_CORELIB",
        "CSHARPC_UPSTREAM_MAP",
        "CSHARPC_IL_FIRST",
        "CSHARPC_SHARED_FRAMEWORK",
        "CSHARPC_REFERENCES",
        "MACOSX_DEPLOYMENT_TARGET",
        "SOURCE_DATE_EPOCH",
        "WASI_SDK_PATH",
        "SDKROOT",
    ];

    private static readonly string[] s_disablingNonEmptyEnvVars =
    [
        "CSHARPC_KEEP_OBJ",
        "CSHARPC_DUMP_GENERATED",
        "CSHARPC_GENERIC_REPORT",
        "CSHARPC_WHY_LOWERED",
    ];

    private static readonly string[] s_disablingFlagEnvVars =
    [
        "CSHARPC_TRACE",
        "CSHARPC_TRACE_REFLECTION",
        "CSHARPC_WHY",
        "CSHARPC_CORELIB_SURVEY",
        "CSHARPC_CHECK_CORELIB",
    ];

    internal sealed record CachedDiagnostic(string Text, bool UseDiagnosticFormat);

    internal sealed record CacheMeta(
        string Format,
        int? UnixMode,
        bool HasImplib,
        bool HasExports,
        bool HasDgml,
        List<CachedDiagnostic> Diagnostics);

    internal sealed record Inputs(
        CompilerOptions Options,
        TargetMachine Target,
        Toolchain Toolchain,
        FrontendSettings Settings,
        IlProgram? MainProgram,
        IReadOnlyList<string> IlPaths,
        IReadOnlyList<string> DirectPInvokeEntries,
        IReadOnlyList<string> DirectPInvokeLists,
        IReadOnlyList<string> NativeLibraries,
        IReadOnlyList<string> NativeSystemLibraries,
        IReadOnlyList<string> LinkerArgs,
        IReadOnlyList<string> NativeLinkArguments,
        IReadOnlyList<string> Descriptors,
        IReadOnlyList<string> RdXmlFiles,
        IReadOnlyCollection<string> LinkedShims,
        IReadOnlyList<string> ShimArchives,
        string? EffectivePgoUsePath,
        string ActualOutputPath,
        bool Darwin,
        bool Windows,
        bool BrowserWasm);

    internal static bool IsEligible(CompilerOptions options, bool darwin, bool wasm)
    {
        if (options.NoCache || string.IsNullOrEmpty(options.CacheDir)) return false;
        if (options.Emit is not (EmitKind.Exe or EmitKind.Obj)) return false;
        if (options.DumpCfg || options.DumpIl || options.IlSurvey || options.PgoGenerate) return false;
        if (options.BoltProfile is not null) return false;
        // macOS -g produces a .dSYM bundle beside the binary; skip whole-build caching for that mode.
        if (darwin && options.Debug) return false;
        if (s_disablingNonEmptyEnvVars.Any(static name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))))
            return false;
        if (s_disablingFlagEnvVars.Any(static name => Environment.GetEnvironmentVariable(name) == "1"))
            return false;
        if (Environment.GetEnvironmentVariable("CSHARPC_DYNAMIC_TRACE") is "1" or "2")
            return false;
        _ = wasm;
        return true;
    }

    internal static string ComputeKey(Inputs inputs)
    {
        var fileDigests = HashAllFiles(inputs);
        var o = inputs.Options;
        var s = inputs.Settings;
        var t = inputs.Target;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(hash, FormatTag);
        AppendBytes(hash, ObjectCache.CompilerFingerprint);
        AppendBytes(hash, typeof(CSharpCompilation).Assembly.ManifestModule.ModuleVersionId.ToByteArray());
        AppendString(hash, s_roslynVersion);
        AppendString(hash, s_hostOsFamily);

        // Target & resolved toolchain/runtime fingerprint.
        AppendString(hash, t.Triple);
        AppendString(hash, t.Cpu);
        AppendString(hash, t.Features);
        AppendInt32(hash, (int)t.OptLevel);
        AppendInt32(hash, (int)t.RelocMode);
        AppendBool(hash, t.FusedMultiplyAddEstimate);
        AppendBool(hash, t.HasExplicitCpuOrFeatures);
        AppendBool(hash, t.OptimisticIsa);
        AppendString(hash, o.Cpu ?? "");
        AppendString(hash, o.Features ?? "");
        AppendBool(hash, o.OptimisticIsa);
        AppendBool(hash, inputs.BrowserWasm);
        AppendBytes(hash, inputs.Toolchain.ComputeBuildFingerprint(t.Triple, inputs.NativeLinkArguments));
        AppendFileList(hash, inputs.ShimArchives, fileDigests);

        // CompilerOptions affecting output or replayed diagnostics.
        AppendInt32(hash, (int)o.Emit);
        AppendInt32(hash, o.OptLevel);
        AppendInt32(hash, o.SizeLevel);
        AppendNullableBool(hash, o.Strip);
        AppendBool(hash, o.Static);
        AppendBool(hash, o.Debug);
        AppendString(hash, o.Configuration);
        AppendInt32(hash, (int)o.Hardening);
        AppendString(hash, o.Sanitize ?? "");
        AppendBool(hash, o.RuntimeLto);
        AppendBool(hash, o.StackAllocation);
        AppendBool(hash, o.RuntimeEvents);
        AppendBool(hash, o.GcNursery);
        AppendBool(hash, o.GcConcurrent);
        AppendBool(hash, o.SharedGenerics);
        AppendNullableBool(hash, o.StackTraces);
        AppendBool(hash, o.StackTraceLines);
        AppendBool(hash, o.IlcMode);
        AppendBool(hash, o.ReflectionDataAll);
        AppendBool(hash, o.AllowUnsupported);
        AppendBool(hash, o.ShowWarnings);
        AppendBool(hash, o.ImplicitUsings);
        AppendBool(hash, o.CoreLibIl);
        AppendBool(hash, o.FrameworkIlAutomatic);
        AppendStringList(hash, o.FrameworkIl);
        AppendStringList(hash, o.IlFirst);
        AppendString(hash, IlFirst.On ? IlFirst.Key : "");
        AppendBool(hash, NativeTls.On);
        AppendString(hash, o.OpenSslPath ?? "");
        AppendBool(hash, ExnRefLowering.IsEnabled);
        AppendInt32(hash, (int)o.NativeLib);
        AppendBool(hash, o.SplitInit);
        AppendNullableBool(hash, o.ExportUnmanagedEntryPoints);
        AppendBool(hash, o.ExportsFile is not null);
        AppendStringList(hash, o.ExportDynamicSymbols);
        AppendStringList(hash, o.ExportDynamicDataSymbols.Order(StringComparer.Ordinal).ToList());
        AppendStringList(hash, o.UnmanagedEntryPointAssemblies);
        AppendInt32(hash, o.AggregateExes.Count);
        foreach (var (asm, entry) in o.AggregateExes)
        {
            AppendString(hash, asm);
            AppendString(hash, entry);
        }
        AppendStringList(hash, o.RootAssemblies);
        AppendString(hash, o.TypeMapEntryAssembly ?? "");
        AppendBool(hash, o.DgmlLogPath is not null || o.ScanDgmlLogPath is not null);
        AppendString(hash, o.DefaultOutputName ?? "");
        // macOS install_name (@rpath/<name>) and Windows --out-implib (<name>.lib) depend on the output file name.
        if ((inputs.Darwin || inputs.Windows) && o.NativeLib == NativeLibKind.Shared)
            AppendString(hash, Path.GetFileName(inputs.ActualOutputPath));

        // FrontendSettings.
        AppendString(hash, s.AssemblyName ?? "");
        AppendString(hash, s.AssemblyVersion ?? "");
        AppendString(hash, s.AssemblyInfo ?? "");
        AppendString(hash, s.LanguageVersion ?? "");
        AppendString(hash, s.Nullable ?? "");
        AppendBool(hash, s.AllowUnsafe);
        AppendString(hash, s.GlobalUsings ?? "");
        AppendString(hash, s.MainTypeName ?? "");
        AppendBool(hash, s.CoreLibAsIl);
        AppendBool(hash, s.ConvertersFromIl);
        AppendBool(hash, s.Symbols is not null);
        if (s.Symbols is { } sym)
        {
            AppendBool(hash, sym.Optimize);
            AppendBool(hash, sym.HasPdb);
            AppendString(hash, sym.PathMap ?? "");
            AppendBool(hash, sym.PackagePdbs);
        }
        AppendStringList(hash, s.Defines);
        AppendStringList(hash, s.CoreLibDefines);
        AppendStringList(hash, s.SharedFrameworks);
        AppendInt32(hash, s.RuntimeConfig.Count);
        foreach (var (k, v) in s.RuntimeConfig)
        {
            AppendString(hash, k);
            AppendString(hash, v);
        }
        AppendStringList(hash, s.ResourceTypes.Order(StringComparer.Ordinal).ToList());

        // Source files, embedded resources, generators, and multi-project units.
        AppendFileList(hash, s.Files, fileDigests);
        AppendInt32(hash, s.EmbeddedResources.Count);
        foreach (var res in s.EmbeddedResources)
        {
            AppendString(hash, res.Assembly);
            AppendString(hash, res.Name);
            AppendHashedFile(hash, res.Path, includePath: false, fileDigests);
        }
        AppendGenerators(hash, s.Generators, fileDigests);
        AppendInt32(hash, s.Projects.Count);
        foreach (var p in s.Projects)
        {
            AppendString(hash, NormalizePath(p.ProjectPath));
            AppendString(hash, p.AssemblyName);
            AppendString(hash, p.AssemblyVersion ?? "");
            AppendString(hash, p.AssemblyInfo ?? "");
            AppendBool(hash, p.IsRoot);
            AppendFileList(hash, p.Files, fileDigests);
            AppendStringList(hash, p.Defines);
            AppendString(hash, p.LanguageVersion ?? "");
            AppendString(hash, p.Nullable ?? "");
            AppendBool(hash, p.AllowUnsafe);
            AppendString(hash, p.GlobalUsings ?? "");
            AppendStringList(hash, p.References.Select(NormalizePath).ToList());
            AppendBool(hash, p.DisableTransitiveProjectReferences);
            AppendGenerators(hash, p.Generators, fileDigests);
        }

        // Main IL program metadata (when compiling app.dll / --ilc).
        AppendBool(hash, inputs.MainProgram is not null);
        if (inputs.MainProgram is { } main)
        {
            AppendString(hash, NormalizePath(main.Path));
            AppendString(hash, main.Name);
            AppendInt32(hash, main.EntryPointToken);
            AppendInt32(hash, main.RuntimeConfig.Count);
            foreach (var (k, v) in main.RuntimeConfig)
            {
                AppendString(hash, k);
                AppendString(hash, v);
            }
            AppendStringList(hash, main.Frameworks);
            AppendStringList(hash, main.AppLocalAssemblies.Select(NormalizePath).ToList());
        }

        // IL assemblies and sibling PDBs (line info in stack traces reads sibling PDBs).
        AppendInt32(hash, inputs.IlPaths.Count);
        foreach (var ilPath in inputs.IlPaths)
        {
            AppendHashedFile(hash, ilPath, includePath: true, fileDigests);
            var pdb = Path.ChangeExtension(ilPath, ".pdb");
            AppendBool(hash, fileDigests.ContainsKey(NormalizePath(pdb)));
            if (fileDigests.ContainsKey(NormalizePath(pdb)))
                AppendHashedFile(hash, pdb, includePath: false, fileDigests);
        }
        if (s.CoreLibAsIl && CoreLibAssembly.Current is { } coreLib)
        {
            var shadowsPath = Path.ChangeExtension(coreLib.Path, ".shadows");
            AppendBool(hash, fileDigests.ContainsKey(NormalizePath(shadowsPath)));
            if (fileDigests.ContainsKey(NormalizePath(shadowsPath)))
                AppendHashedFile(hash, shadowsPath, includePath: false, fileDigests);
        }
        if (!o.CoreLibIl)
        {
            var coreLibFiles = RoslynFrontend.CoreLibFiles();
            AppendInt32(hash, coreLibFiles.Count);
            foreach (var (file, treePath) in coreLibFiles)
            {
                AppendString(hash, treePath);
                AppendHashedFile(hash, file, includePath: false, fileDigests);
            }
        }

        // Upstream slice maps.
        AppendFileList(hash, GetUpstreamMapPaths(inputs.Target.IsWasm), fileDigests);

        // Reference pack: hash contents when CSHARPC_REFERENCES is overridden; stat immutable SDK ref pack otherwise.
        var explicitRefPack = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSHARPC_REFERENCES"));
        var refPaths = RoslynFrontend.ReferenceAssemblies()
            .OfType<PortableExecutableReference>()
            .Select(static r => r.FilePath)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToList();
        AppendBool(hash, explicitRefPack);
        AppendInt32(hash, refPaths.Count);
        foreach (var refPath in refPaths)
        {
            if (explicitRefPack)
            {
                AppendHashedFile(hash, refPath, includePath: true, fileDigests);
            }
            else
            {
                AppendString(hash, NormalizePath(refPath));
                var info = new FileInfo(refPath);
                AppendInt64(hash, info.Exists ? info.Length : -1);
                AppendInt64(hash, info.Exists ? info.LastWriteTimeUtc.Ticks : -1);
            }
        }

        // External linker/config/descriptor/profile inputs.
        AppendStringList(hash, inputs.DirectPInvokeEntries);
        AppendFileList(hash, inputs.DirectPInvokeLists, fileDigests);
        AppendInt32(hash, inputs.NativeLibraries.Count);
        foreach (var lib in inputs.NativeLibraries)
        {
            if (fileDigests.ContainsKey(NormalizePath(lib)))
            {
                AppendBool(hash, true);
                AppendHashedFile(hash, lib, includePath: true, fileDigests);
            }
            else
            {
                AppendBool(hash, false);
                AppendString(hash, lib);
            }
        }
        AppendStringList(hash, inputs.NativeSystemLibraries);
        AppendStringList(hash, inputs.LinkerArgs);
        AppendFileList(hash, inputs.Descriptors, fileDigests);
        AppendFileList(hash, inputs.RdXmlFiles, fileDigests);
        AppendFileList(hash, o.Substitutions, fileDigests);
        AppendOptionalFile(hash, o.OrderFile, fileDigests);
        AppendOptionalFile(hash, o.PgoUseProfile, fileDigests);
        AppendOptionalFile(hash, inputs.EffectivePgoUsePath, fileDigests);
        AppendOptionalFile(hash, o.SampleProfile, fileDigests);
        if (o.PgoUseProfile is not null)
        {
            var profdata = Pgo.FindLlvmProfdata(inputs.Toolchain.CC) ?? "";
            AppendString(hash, profdata);
            if (profdata.Length > 0)
            {
                var info = new FileInfo(profdata);
                AppendInt64(hash, info.Exists ? info.Length : -1);
                AppendInt64(hash, info.Exists ? info.LastWriteTimeUtc.Ticks : -1);
            }
        }
        AppendStringList(hash, inputs.LinkedShims.Order(StringComparer.Ordinal).ToList());

        // Environment variables that affect generated output or toolchain behavior.
        foreach (var envVar in s_affectingEnvVars)
        {
            AppendString(hash, envVar);
            AppendString(hash, Environment.GetEnvironmentVariable(envVar) ?? "\0");
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static bool TryRestore(
        string cacheDir,
        string key,
        string actualOutputPath,
        CompilerOptions options,
        bool windows,
        out List<CachedDiagnostic> diagnostics)
    {
        diagnostics = [];
        var dir = EntryDir(cacheDir, key);
        var metaPath = Path.Combine(dir, key + ".meta.json");
        if (!File.Exists(metaPath)) return false;

        CacheMeta? meta;
        try { meta = JsonSerializer.Deserialize<CacheMeta>(File.ReadAllBytes(metaPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
        if (meta is null || meta.Format != FormatTag) return false;

        var binPath = Path.Combine(dir, key + ".bin");
        if (!File.Exists(binPath)) return false;

        var implibDest = windows && options.NativeLib == NativeLibKind.Shared ? ImplibPath(actualOutputPath) : null;
        var implibSrc = Path.Combine(dir, key + ".implib");
        if (implibDest is not null && (!meta.HasImplib || !File.Exists(implibSrc))) return false;

        var exportsSrc = Path.Combine(dir, key + ".exports");
        if (options.ExportsFile is not null && (!meta.HasExports || !File.Exists(exportsSrc))) return false;

        var dgmlTargets = new[] { options.DgmlLogPath, options.ScanDgmlLogPath }.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var dgmlSrc = Path.Combine(dir, key + ".dgml");
        if (dgmlTargets.Count > 0 && (!meta.HasDgml || !File.Exists(dgmlSrc))) return false;

        try
        {
            RestoreFileAtomic(binPath, actualOutputPath, meta.UnixMode);
            if (implibDest is not null)
                RestoreFileAtomic(implibSrc, implibDest, unixMode: null);
            if (options.ExportsFile is not null)
                RestoreFileAtomic(exportsSrc, options.ExportsFile, unixMode: null);
            foreach (var dgmlPath in dgmlTargets)
                RestoreFileAtomic(dgmlSrc, dgmlPath, unixMode: null);
            diagnostics = meta.Diagnostics ?? [];
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void Store(
        string cacheDir,
        string key,
        string actualOutputPath,
        CompilerOptions options,
        bool windows,
        IReadOnlyList<CachedDiagnostic> diagnostics)
    {
        if (!File.Exists(actualOutputPath)) return;
        var dir = EntryDir(cacheDir, key);
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        try
        {
            if (!StoreFileAtomic(actualOutputPath, Path.Combine(dir, key + ".bin"))) return;

            var hasImplib = false;
            if (windows && options.NativeLib == NativeLibKind.Shared)
            {
                var implib = ImplibPath(actualOutputPath);
                if (File.Exists(implib))
                {
                    if (!StoreFileAtomic(implib, Path.Combine(dir, key + ".implib"))) return;
                    hasImplib = true;
                }
            }

            var hasExports = false;
            if (options.ExportsFile is not null && File.Exists(options.ExportsFile))
            {
                if (!StoreFileAtomic(options.ExportsFile, Path.Combine(dir, key + ".exports"))) return;
                hasExports = true;
            }

            var hasDgml = false;
            var dgmlPath = options.DgmlLogPath ?? options.ScanDgmlLogPath;
            if (dgmlPath is not null && File.Exists(dgmlPath))
            {
                if (!StoreFileAtomic(dgmlPath, Path.Combine(dir, key + ".dgml"))) return;
                hasDgml = true;
            }

            int? unixMode = null;
            if (!OperatingSystem.IsWindows())
                unixMode = (int)File.GetUnixFileMode(actualOutputPath);

            var meta = new CacheMeta(FormatTag, unixMode, hasImplib, hasExports, hasDgml, [.. diagnostics]);
            var metaPath = Path.Combine(dir, key + ".meta.json");
            var tmp = $"{metaPath}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(meta));
                File.Move(tmp, metaPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(tmp);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only or full cache directories must never fail a successful compilation.
        }
    }

    private static string EntryDir(string cacheDir, string key) =>
        Path.Combine(cacheDir, "build", key[..2]);

    private static string ImplibPath(string actualOutputPath) =>
        actualOutputPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? actualOutputPath[..^4] + ".lib"
            : actualOutputPath + ".lib";

    private static void RestoreFileAtomic(string src, string dst, int? unixMode)
    {
        var fullDst = Path.GetFullPath(dst);
        if (Path.GetDirectoryName(fullDst) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
        var tmp = $"{fullDst}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(src, tmp, overwrite: true);
            // Windows CopyFileEx preserves source timestamps; stamp current UTC time so MSBuild/Make
            // incremental checks see restored outputs as newer than inputs.
            File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow);
            if (unixMode is { } mode && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, (UnixFileMode)mode);
            File.Move(tmp, fullDst, overwrite: true);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static bool StoreFileAtomic(string src, string dst)
    {
        if (File.Exists(dst)) return true;
        var tmp = $"{dst}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dst, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            return File.Exists(dst);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static ConcurrentDictionary<string, byte[]> HashAllFiles(Inputs inputs)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        void AddIfExists(string? path)
        {
            if (string.IsNullOrEmpty(path)) return;
            var full = NormalizePath(path);
            if (File.Exists(full)) paths.Add(full);
        }
        void AddGenerators(GeneratorInputs? g)
        {
            if (g is null) return;
            foreach (var p in g.Analyzers) AddIfExists(p);
            foreach (var p in g.AdditionalFiles) AddIfExists(p);
            foreach (var p in g.AnalyzerConfigFiles) AddIfExists(p);
            foreach (var p in g.PreGeneratedFiles) AddIfExists(p);
        }

        foreach (var p in inputs.ShimArchives) AddIfExists(p);
        foreach (var p in inputs.Settings.Files) AddIfExists(p);
        foreach (var r in inputs.Settings.EmbeddedResources) AddIfExists(r.Path);
        AddGenerators(inputs.Settings.Generators);
        foreach (var proj in inputs.Settings.Projects)
        {
            foreach (var p in proj.Files) AddIfExists(p);
            AddGenerators(proj.Generators);
        }
        foreach (var p in inputs.IlPaths)
        {
            AddIfExists(p);
            AddIfExists(Path.ChangeExtension(p, ".pdb"));
        }
        if (inputs.Settings.CoreLibAsIl && CoreLibAssembly.Current is { } coreLib)
            AddIfExists(Path.ChangeExtension(coreLib.Path, ".shadows"));
        if (!inputs.Options.CoreLibIl)
            foreach (var (file, _) in RoslynFrontend.CoreLibFiles())
                AddIfExists(file);
        foreach (var p in GetUpstreamMapPaths(inputs.Target.IsWasm)) AddIfExists(p);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSHARPC_REFERENCES")))
            foreach (var r in RoslynFrontend.ReferenceAssemblies().OfType<PortableExecutableReference>())
                AddIfExists(r.FilePath);
        foreach (var p in inputs.DirectPInvokeLists) AddIfExists(p);
        foreach (var p in inputs.NativeLibraries) AddIfExists(p);
        foreach (var p in inputs.Descriptors) AddIfExists(p);
        foreach (var p in inputs.RdXmlFiles) AddIfExists(p);
        foreach (var p in inputs.Options.Substitutions) AddIfExists(p);
        AddIfExists(inputs.Options.OrderFile);
        AddIfExists(inputs.Options.PgoUseProfile);
        AddIfExists(inputs.EffectivePgoUsePath);
        AddIfExists(inputs.Options.SampleProfile);

        var digests = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        Parallel.ForEach(paths, Parallelism.Options, path => digests[path] = ObjectCache.HashFile(path));
        return digests;
    }

    private static List<string> GetUpstreamMapPaths(bool pointer32)
    {
        var maps = (Environment.GetEnvironmentVariable("CSHARPC_UPSTREAM_MAP") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var shipped = pointer32
            ? Path.Combine(AppContext.BaseDirectory, "upstream32", "CsharpcUpstream.map")
            : Path.Combine(AppContext.BaseDirectory, "CsharpcUpstream.map");
        if (File.Exists(shipped)) maps.Insert(0, shipped);
        return maps;
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).Replace('\\', '/');

    private static void AppendGenerators(IncrementalHash hash, GeneratorInputs? g, ConcurrentDictionary<string, byte[]> fileDigests)
    {
        AppendBool(hash, g is not null);
        if (g is null) return;
        AppendFileList(hash, g.Analyzers, fileDigests);
        AppendFileList(hash, g.AdditionalFiles, fileDigests);
        AppendFileList(hash, g.AnalyzerConfigFiles, fileDigests);
        AppendBool(hash, g.PreGenerated);
        AppendFileList(hash, g.PreGeneratedFiles, fileDigests);
        AppendInt32(hash, g.Features.Count);
        foreach (var (k, v) in g.Features.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            AppendString(hash, k);
            AppendString(hash, v);
        }
        AppendString(hash, g.GeneratedFilesDirectory is { } dir ? NormalizePath(dir) : "");
    }

    private static void AppendFileList(IncrementalHash hash, IReadOnlyList<string> paths, ConcurrentDictionary<string, byte[]> fileDigests)
    {
        AppendInt32(hash, paths.Count);
        foreach (var path in paths) AppendHashedFile(hash, path, includePath: true, fileDigests);
    }

    private static void AppendOptionalFile(IncrementalHash hash, string? path, ConcurrentDictionary<string, byte[]> fileDigests)
    {
        AppendBool(hash, path is not null);
        if (path is not null) AppendHashedFile(hash, path, includePath: false, fileDigests);
    }

    private static void AppendHashedFile(IncrementalHash hash, string path, bool includePath, ConcurrentDictionary<string, byte[]> fileDigests)
    {
        var full = NormalizePath(path);
        if (includePath) AppendString(hash, full);
        if (fileDigests.TryGetValue(full, out var digest))
        {
            AppendBool(hash, true);
            AppendBytes(hash, digest);
        }
        else
        {
            AppendBool(hash, false);
        }
    }

    private static void AppendStringList(IncrementalHash hash, IReadOnlyList<string> items)
    {
        AppendInt32(hash, items.Count);
        foreach (var item in items) AppendString(hash, item);
    }

    private static void AppendBool(IncrementalHash hash, bool value)
    {
        Span<byte> b = [value ? (byte)1 : (byte)0];
        hash.AppendData(b);
    }

    private static void AppendNullableBool(IncrementalHash hash, bool? value)
    {
        Span<byte> b = [value is null ? (byte)2 : value.Value ? (byte)1 : (byte)0];
        hash.AppendData(b);
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        hash.AppendData(b);
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        hash.AppendData(b);
    }

    private static void AppendBytes(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        AppendInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void AppendString(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }
}
