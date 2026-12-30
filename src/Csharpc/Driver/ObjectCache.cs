using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Csharpc.CodeGen;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Deterministic content-addressed cache for compiled object files (both ParallelOptimize partitions
/// and single-module builds). Opt-in via <c>--cache-dir</c> / <c>$CSHARPC_CACHE_DIR</c> /
/// <c>CsharpcCacheDir</c>.
/// </summary>
internal static class ObjectCache
{
    private const string FormatTag = "csharpc-objcache-v1";
    private static readonly byte[] s_compilerFingerprint = ComputeCompilerFingerprint();
    internal static ReadOnlySpan<byte> CompilerFingerprint => s_compilerFingerprint;

    private static byte[] ComputeCompilerFingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var asm = typeof(ObjectCache).Assembly;
        var fingerprintPath = !string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location)
            ? asm.Location
            : !string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath)
                ? Environment.ProcessPath
                : null;
        if (fingerprintPath is not null)
        {
            using var stream = File.OpenRead(fingerprintPath);
            Span<byte> buf = stackalloc byte[65536];
            int read;
            while ((read = stream.Read(buf)) > 0) hash.AppendData(buf[..read]);
        }
        else
        {
            hash.AppendData(asm.ManifestModule.ModuleVersionId.ToByteArray());
        }
        var (major, minor, patch) = Native.LlvmVersion;
        AppendInt32(hash, (int)major);
        AppendInt32(hash, (int)minor);
        AppendInt32(hash, (int)patch);
        return hash.GetHashAndReset();
    }

    internal static byte[] HashFile(string path)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = File.OpenRead(path);
        Span<byte> buf = stackalloc byte[65536];
        int read;
        while ((read = stream.Read(buf)) > 0) hash.AppendData(buf[..read]);
        return hash.GetHashAndReset();
    }

    internal static string ComputeKey(
        LLVMModuleRef module,
        TargetMachine target,
        string pipeline,
        int optLevel,
        int sizeLevel,
        bool isHot,
        bool heapToStack,
        bool gcConcurrent,
        bool gcNursery,
        bool deferCoroutines,
        bool sectionPerFunction,
        bool emitAddrsig,
        bool sectionPerGlobal,
        string? sanitize,
        (List<(string Name, LLVMLinkage Linkage)> Globals, List<string> PreviousUsed)? detached = null,
        IReadOnlyCollection<string>? detachedShared = null,
        byte[]? extraFingerprint = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(hash, FormatTag);
        AppendInt32(hash, s_compilerFingerprint.Length);
        hash.AppendData(s_compilerFingerprint);

        AppendString(hash, target.Triple);
        AppendString(hash, target.Cpu);
        AppendString(hash, target.Features);
        AppendInt32(hash, (int)target.OptLevel);
        AppendInt32(hash, (int)target.RelocMode);
        AppendString(hash, pipeline);
        AppendInt32(hash, optLevel);
        AppendInt32(hash, sizeLevel);
        AppendBool(hash, isHot);
        AppendBool(hash, heapToStack);
        AppendBool(hash, gcConcurrent);
        AppendBool(hash, gcNursery);
        AppendBool(hash, deferCoroutines);
        AppendBool(hash, sectionPerFunction);
        AppendBool(hash, emitAddrsig);
        AppendBool(hash, sectionPerGlobal);
        AppendBool(hash, NanFolding.NegativeDefaultFor(target.Triple));
        AppendBool(hash, TargetMachine.OrderedReductionsEnabled);
        AppendString(hash, sanitize ?? "");

        AppendBool(hash, detached is not null);
        if (detached is var (globals, previousUsed))
        {
            AppendInt32(hash, globals.Count);
            foreach (var (name, linkage) in globals)
            {
                AppendString(hash, name);
                AppendInt32(hash, (int)linkage);
            }
            AppendInt32(hash, previousUsed.Count);
            foreach (var name in previousUsed) AppendString(hash, name);
            var sharedCount = detachedShared?.Count ?? 0;
            AppendInt32(hash, sharedCount);
            if (sharedCount > 0)
            {
                var sorted = detachedShared!.OrderBy(s => s, StringComparer.Ordinal).ToArray();
                foreach (var name in sorted) AppendString(hash, name);
            }
        }

        AppendInt32(hash, extraFingerprint?.Length ?? 0);
        if (extraFingerprint is { Length: > 0 })
            hash.AppendData(extraFingerprint);

        using (var bitcode = BitcodeImage.Write(module))
        {
            AppendInt64(hash, bitcode.Size);
            bitcode.AppendToHash(hash);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static bool TryLoad(string cacheDir, string key, string outputPath)
    {
        var cachedPath = EntryPath(cacheDir, key);
        if (!File.Exists(cachedPath)) return false;
        try
        {
            File.Copy(cachedPath, outputPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static List<string>? TryLoadSet(string cacheDir, string key, string outputPathBase)
    {
        var metaPath = Path.Combine(cacheDir, key[..2], key + ".count");
        if (!File.Exists(metaPath)) return null;
        string text;
        try { text = File.ReadAllText(metaPath).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count) || count < 1)
            return null;
        var outputs = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var src = count == 1 ? EntryPath(cacheDir, key) : Path.Combine(cacheDir, key[..2], $"{key}.{i}.o");
            var dst = count == 1 ? outputPathBase + ".o" : $"{outputPathBase}.{i}.o";
            try
            {
                File.Copy(src, dst, overwrite: true);
                outputs.Add(dst);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var created in outputs) try { File.Delete(created); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
                return null;
            }
        }
        return outputs;
    }

    internal static void StoreSet(string cacheDir, string key, IReadOnlyList<string> objectPaths)
    {
        if (objectPaths.Count == 0) return;
        var dir = Path.Combine(cacheDir, key[..2]);
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        for (var i = 0; i < objectPaths.Count; i++)
        {
            var dest = objectPaths.Count == 1 ? EntryPath(cacheDir, key) : Path.Combine(dir, $"{key}.{i}.o");
            if (!StoreFile(dest, objectPaths[i])) return;
        }
        var metaPath = Path.Combine(dir, key + ".count");
        if (!File.Exists(metaPath))
        {
            var tmp = $"{metaPath}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, objectPaths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(tmp, metaPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
            }
            catch
            {
                try { File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    internal static void Store(string cacheDir, string key, string objectPath)
    {
        var dest = EntryPath(cacheDir, key);
        if (File.Exists(dest)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            StoreFile(dest, objectPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool StoreFile(string dest, string objectPath)
    {
        if (File.Exists(dest)) return true;
        var tmp = $"{dest}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(objectPath, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
            return File.Exists(dest);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static string EntryPath(string cacheDir, string key) =>
        Path.Combine(cacheDir, key[..2], key + ".o");

    private static void AppendBool(IncrementalHash hash, bool value)
    {
        Span<byte> b = [value ? (byte)1 : (byte)0];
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

    private static void AppendString(IncrementalHash hash, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        AppendInt32(hash, byteCount);
        if (byteCount == 0) return;
        if (byteCount <= 256)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(value, buf);
            hash.AppendData(buf);
        }
        else
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
        }
    }
}
