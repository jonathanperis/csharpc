using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace Csharpc.Frontend;

/// <summary>
/// Shared in-process and on-disk metadata cache for reference-pack assemblies and IL assembly references,
/// avoiding repeated <see cref="PEReader"/> passes across <see cref="FrameworkIl"/>,
/// <see cref="ImplementationTwin"/>, and <see cref="CoreLibFacade"/>.
/// </summary>
internal static class ReferencePackIndex
{
    internal sealed record AssemblyEntry(
        string Name,
        Version Version,
        byte[] PublicKey,
        string Culture,
        (string Ns, string Name)[] PublicTopLevelTypes);

    private readonly record struct FileStamp(long Length, long Ticks);

    private static readonly ConcurrentDictionary<string, (FileStamp Stamp, string[] References)> s_refsCache =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (FileStamp Stamp, AssemblyEntry? Entry)> s_entryCache =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Dictionary<string, AssemblyEntry?>> s_dirCache =
        new(StringComparer.Ordinal);
    private static readonly object s_dirLock = new();

    private const int DirectoryCacheThreshold = 8;
    private static readonly string s_buildTag =
        typeof(ReferencePackIndex).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];

    public static bool TryGetCachedAssemblyReferences(string path, out string[] references)
    {
        var full = Path.GetFullPath(path);
        var stamp = StampOf(full);
        if (stamp is { } s && s_refsCache.TryGetValue(full, out var cached) && cached.Stamp == s)
        {
            references = cached.References;
            return true;
        }
        references = [];
        return false;
    }

    public static void RecordAssemblyReferences(string path, string[] references)
    {
        var full = Path.GetFullPath(path);
        if (StampOf(full) is { } stamp)
            s_refsCache[full] = (stamp, references);
    }

    public static string[] GetAssemblyReferences(string path)
    {
        var full = Path.GetFullPath(path);
        var stamp = StampOf(full);
        if (stamp is { } s && s_refsCache.TryGetValue(full, out var cached) && cached.Stamp == s)
            return cached.References;
        try
        {
            using var pe = new PEReader(File.OpenRead(full));
            if (!pe.HasMetadata) return [];
            var md = pe.GetMetadataReader();
            var refs = ReadAssemblyReferences(md);
            if (stamp is { } recorded)
                s_refsCache[full] = (recorded, refs);
            return refs;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException)
        {
            return [];
        }
    }

    public static string[] ReadAssemblyReferences(MetadataReader md) =>
        [.. md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name))];

    /// <summary>Loads assembly identities and public top-level types, aligned with <paramref name="paths"/>.</summary>
    public static AssemblyEntry?[] Load(IReadOnlyList<string> paths, bool tolerateErrors = false)
    {
        var results = new AssemblyEntry?[paths.Count];
        var byDir = new Dictionary<string, List<(int Index, string FullPath, string FileName)>>(StringComparer.Ordinal);
        for (var i = 0; i < paths.Count; i++)
        {
            var full = Path.GetFullPath(paths[i]);
            var dir = Path.GetDirectoryName(full) ?? "";
            var name = Path.GetFileName(full);
            if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = [];
            list.Add((i, full, name));
        }
        foreach (var (dir, group) in byDir)
        {
            if (group.Count >= DirectoryCacheThreshold)
            {
                var cached = LoadDirectoryGroup(dir, group, tolerateErrors);
                foreach (var (index, _, fileName) in group)
                    results[index] = cached.GetValueOrDefault(fileName);
            }
            else
            {
                foreach (var (index, full, _) in group)
                    results[index] = LoadSingle(full, tolerateErrors).Entry;
            }
        }
        return results;
    }

    private static Dictionary<string, AssemblyEntry?> LoadDirectoryGroup(
        string dir, List<(int Index, string FullPath, string FileName)> group, bool tolerateErrors)
    {
        // Key on the full directory's *.dll set so ImplementationTwin and CoreLibFacade share one cache file
        // regardless of which assemblies are replaced by IL references for a given program.
        var allPaths = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.dll").Order(StringComparer.Ordinal).ToArray()
            : [.. group.Select(g => g.FullPath).Order(StringComparer.Ordinal)];
        var allSet = new HashSet<string>(allPaths, StringComparer.Ordinal);
        foreach (var g in group)
            if (!allSet.Contains(g.FullPath))
                return LoadFilesUncached(group, tolerateErrors);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHash(hash, "ref-pack-v1");
        AppendHash(hash, s_buildTag);
        AppendHash(hash, dir);
        var stamps = new (string FileName, string FullPath, FileStamp? Stamp)[allPaths.Length];
        for (var i = 0; i < allPaths.Length; i++)
        {
            var fullPath = allPaths[i];
            var fileName = Path.GetFileName(fullPath);
            var stamp = StampOf(fullPath);
            stamps[i] = (fileName, fullPath, stamp);
            AppendHash(hash, fileName);
            AppendHash(hash, stamp is { } s ? $"{s.Length}:{s.Ticks}" : "missing");
        }
        var key = Convert.ToHexString(hash.GetHashAndReset())[..16].ToLowerInvariant();
        if (s_dirCache.TryGetValue(key, out var mem)) return mem;

        lock (s_dirLock)
        {
            if (s_dirCache.TryGetValue(key, out mem)) return mem;
            var cachePath = Path.Combine(Driver.Toolchain.CacheDirectoryPath, $"ref-pack-{s_buildTag}-{key}.txt");
            if (File.Exists(cachePath) && TryReadDiskCache(cachePath, out var disk))
            {
                s_dirCache[key] = disk;
                return disk;
            }

            var map = new Dictionary<string, AssemblyEntry?>(stamps.Length, StringComparer.Ordinal);
            var allCacheable = true;
            foreach (var (fileName, fullPath, _) in stamps)
            {
                var (entry, cacheable) = LoadSingle(fullPath, tolerateErrors);
                map[fileName] = entry;
                allCacheable &= cacheable;
            }

            if (allCacheable)
            {
                TryWriteDiskCache(cachePath, stamps, map);
                s_dirCache[key] = map;
            }
            return map;
        }
    }

    private static Dictionary<string, AssemblyEntry?> LoadFilesUncached(
        List<(int Index, string FullPath, string FileName)> group, bool tolerateErrors)
    {
        var map = new Dictionary<string, AssemblyEntry?>(group.Count, StringComparer.Ordinal);
        foreach (var (_, fullPath, fileName) in group)
            map[fileName] = LoadSingle(fullPath, tolerateErrors).Entry;
        return map;
    }

    private static (AssemblyEntry? Entry, bool Cacheable) LoadSingle(string fullPath, bool tolerateErrors)
    {
        var stamp = StampOf(fullPath);
        if (stamp is { } s && s_entryCache.TryGetValue(fullPath, out var cached) && cached.Stamp == s)
            return (cached.Entry, true);
        AssemblyEntry? entry = null;
        try
        {
            using var pe = new PEReader(File.OpenRead(fullPath));
            if (pe.HasMetadata)
            {
                var md = pe.GetMetadataReader();
                if (md.IsAssembly)
                {
                    var asm = md.GetAssemblyDefinition();
                    var types = new List<(string Ns, string Name)>();
                    foreach (var th in md.TypeDefinitions)
                    {
                        var t = md.GetTypeDefinition(th);
                        if (!t.GetDeclaringType().IsNil || (t.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public)
                            continue;
                        types.Add((md.GetString(t.Namespace), md.GetString(t.Name)));
                    }
                    entry = new AssemblyEntry(
                        md.GetString(asm.Name),
                        asm.Version,
                        md.GetBlobBytes(asm.PublicKey),
                        md.GetString(asm.Culture),
                        [.. types]);
                }
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException)
        {
            if (!tolerateErrors) throw;
            // Never cache I/O or metadata failures as null.
            return (null, false);
        }
        if (stamp is { } recorded)
            s_entryCache[fullPath] = (recorded, entry);
        return (entry, true);
    }

    private static bool TryReadDiskCache(string path, out Dictionary<string, AssemblyEntry?> map)
    {
        var result = new Dictionary<string, AssemblyEntry?>(StringComparer.Ordinal);
        map = result;
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            if (reader.ReadLine() is not { } header || !header.StartsWith("ref-pack-v1\t", StringComparison.Ordinal))
                return false;
            if (!int.TryParse(header["ref-pack-v1\t".Length..], out var expectedCount) || expectedCount < 0)
                return false;
            AssemblyEntry? current = null;
            List<(string Ns, string Name)>? types = null;
            string? currentFile = null;
            void Flush()
            {
                if (currentFile is null) return;
                result[currentFile] = current is null ? null : current with { PublicTopLevelTypes = [.. types!] };
                currentFile = null;
                current = null;
                types = null;
            }
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.StartsWith("F\t", StringComparison.Ordinal))
                {
                    Flush();
                    var parts = line.Split('\t');
                    if (parts.Length == 2)
                    {
                        currentFile = parts[1];
                        result[currentFile] = null;
                        currentFile = null;
                    }
                    else if (parts.Length == 6 && Version.TryParse(parts[3], out var version))
                    {
                        currentFile = parts[1];
                        var keyBytes = parts[4].Length == 0 ? [] : Convert.FromBase64String(parts[4]);
                        current = new AssemblyEntry(parts[2], version, keyBytes, parts[5], []);
                        types = [];
                    }
                    else return false;
                }
                else if (line.StartsWith("T\t", StringComparison.Ordinal) && types is not null)
                {
                    var parts = line.Split('\t');
                    if (parts.Length != 3) return false;
                    types.Add((parts[1], parts[2]));
                }
                else return false;
            }
            Flush();
            return result.Count == expectedCount;
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryWriteDiskCache(
        string path,
        (string FileName, string FullPath, FileStamp? Stamp)[] stamps,
        Dictionary<string, AssemblyEntry?> map)
    {
        // Refuse to serialize entries containing delimiter/newline characters.
        static bool Safe(string s) => s.IndexOfAny(['\t', '\r', '\n']) < 0;
        var lines = new List<string>(stamps.Length * 4 + 1) { $"ref-pack-v1\t{stamps.Length}" };
        foreach (var (fileName, _, _) in stamps)
        {
            if (!Safe(fileName)) return;
            var entry = map[fileName];
            if (entry is null)
            {
                lines.Add($"F\t{fileName}");
                continue;
            }
            if (!Safe(entry.Name) || !Safe(entry.Culture)) return;
            lines.Add($"F\t{fileName}\t{entry.Name}\t{entry.Version}\t{Convert.ToBase64String(entry.PublicKey)}\t{entry.Culture}");
            foreach (var (ns, name) in entry.PublicTopLevelTypes)
            {
                if (!Safe(ns) || !Safe(name)) return;
                lines.Add($"T\t{ns}\t{name}");
            }
        }
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var temp = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllLines(temp, lines, Encoding.UTF8);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static FileStamp? StampOf(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void AppendHash(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }
}
