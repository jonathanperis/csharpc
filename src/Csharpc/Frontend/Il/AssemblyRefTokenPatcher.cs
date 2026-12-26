using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Csharpc.Frontend.Il;

/// <summary>
/// Rewrites nil <c>AssemblyRef.PublicKeyOrToken</c> entries in a patched copy of an IL assembly's raw CLI metadata
/// root when the referenced assembly is known to be strong-named (loaded via <c>-r</c> or the reference pack).
/// Code generators such as <c>dotnet/android</c>'s <c>PEAssemblyBuilder</c> emit <c>AssemblyRef</c> rows for
/// <c>System.Runtime</c>, <c>System.Runtime.InteropServices</c>, and <c>Java.Interop</c> without a public key token
/// and with version <c>0.0.0.0</c>; Roslyn refuses to unify those against strong-named references, leaving base types
/// (<c>System.Object</c>), attributes, and method signatures as error types. The original PE bytes remain untouched for
/// IL bodies, RVAs, and manifest resources.
/// </summary>
internal static class AssemblyRefTokenPatcher
{
    private static Dictionary<string, byte[]>? s_referencePackTokens;

    private readonly struct StreamEntry(string name, uint offset, uint size)
    {
        public string Name { get; } = name;
        public uint Offset { get; } = offset;
        public uint Size { get; } = size;
    }

    public static bool HasNilAssemblyRefToken(MetadataReader reader)
    {
        foreach (var handle in reader.AssemblyReferences)
            if (reader.GetAssemblyReference(handle).PublicKeyOrToken.IsNil)
                return true;
        return false;
    }

    public static Dictionary<string, byte[]> CollectKnownTokens(IReadOnlyList<(string Path, byte[] Image)> images)
    {
        var tokens = new Dictionary<string, byte[]>(GetReferencePackTokens(), StringComparer.OrdinalIgnoreCase);
        foreach (var (_, bytes) in images)
        {
            using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(bytes));
            if (TryReadPublicKeyToken(pe, out var name, out var token))
                tokens[name] = token;
        }
        return tokens;
    }

    private static bool TryReadPublicKeyToken(PEReader pe, out string name, out byte[] token)
    {
        name = "";
        token = [];
        if (!pe.HasMetadata) return false;
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) return false;
        var asm = reader.GetAssemblyDefinition();
        if (asm.PublicKey.IsNil) return false;
        var key = reader.GetBlobBytes(asm.PublicKey);
        if (key.Length == 8)
            token = key;
        else if (key.Length > 8)
        {
            var hash = SHA1.HashData(key);
            token = new byte[8];
            for (var i = 0; i < 8; i++) token[i] = hash[hash.Length - 1 - i];
        }
        else
            return false;
        name = reader.GetString(asm.Name);
        return !string.IsNullOrEmpty(name);
    }

    private static Dictionary<string, byte[]> GetReferencePackTokens()
    {
        if (s_referencePackTokens is { } cached) return cached;
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var reference in RoslynFrontend.ReferenceAssemblies().OfType<PortableExecutableReference>())
            {
                if (reference.FilePath is not { Length: > 0 } file || !File.Exists(file)) continue;
                try
                {
                    using var stream = File.OpenRead(file);
                    using var pe = new PEReader(stream);
                    if (TryReadPublicKeyToken(pe, out var name, out var pkt))
                        map.TryAdd(name, pkt);
                }
                catch (Exception e) when (e is BadImageFormatException or IOException or InvalidOperationException)
                {
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
        }
        return s_referencePackTokens = map;
    }

    public static bool TryCreatePatchedReference(
        PEReader pe,
        MetadataReader reader,
        byte[] peBytes,
        string path,
        IReadOnlyDictionary<string, byte[]> knownTokens,
        out MetadataReference reference,
        out AssemblyMetadata? metadata,
        out GCHandle pinnedHandle)
    {
        reference = null!;
        metadata = null;
        pinnedHandle = default;

        List<(int RowNumber, byte[] Token)> patches = [];
        var rowNumber = 0;
        foreach (var handle in reader.AssemblyReferences)
        {
            rowNumber++;
            var asmRef = reader.GetAssemblyReference(handle);
            if (!asmRef.PublicKeyOrToken.IsNil) continue;
            var refName = reader.GetString(asmRef.Name);
            if (knownTokens.TryGetValue(refName, out var token))
                patches.Add((rowNumber, token));
        }
        if (patches.Count == 0) return false;

        var mdStart = pe.PEHeaders.MetadataStartOffset;
        var mdSize = pe.PEHeaders.MetadataSize;
        if (mdStart <= 0 || mdSize < 20 || mdStart + mdSize > peBytes.Length) return false;

        var rawMd = peBytes.AsSpan(mdStart, mdSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(rawMd) != 0x424A5342) return false; // "BSJB"
        var versionLen = BinaryPrimitives.ReadInt32LittleEndian(rawMd.Slice(12, 4));
        var headerPos = 16 + versionLen;
        if (versionLen < 0 || headerPos + 4 > rawMd.Length) return false;
        var numStreams = BinaryPrimitives.ReadUInt16LittleEndian(rawMd.Slice(headerPos + 2, 2));
        headerPos += 4;

        var streams = new List<StreamEntry>(numStreams);
        var streamHeaderPositions = new List<int>(numStreams);
        var tildeIdx = -1;
        var blobIdx = -1;
        for (var i = 0; i < numStreams; i++)
        {
            if (headerPos + 8 > rawMd.Length) return false;
            streamHeaderPositions.Add(headerPos);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(rawMd.Slice(headerPos, 4));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(rawMd.Slice(headerPos + 4, 4));
            var nameStart = headerPos + 8;
            var nameEnd = nameStart;
            while (nameEnd < rawMd.Length && rawMd[nameEnd] != 0) nameEnd++;
            if (nameEnd >= rawMd.Length) return false;
            var name = Encoding.ASCII.GetString(rawMd.Slice(nameStart, nameEnd - nameStart));
            if (name is "#~" or "#-") tildeIdx = i;
            else if (name == "#Blob") blobIdx = i;
            streams.Add(new StreamEntry(name, offset, size));
            headerPos = (nameEnd + 1 + 3) & ~3;
            if ((long)offset + size > rawMd.Length) return false;
        }
        if (tildeIdx < 0 || blobIdx < 0 || headerPos > rawMd.Length) return false;

        var tildeStream = streams[tildeIdx];
        var blobStream = streams[blobIdx];
        if (tildeStream.Size < 24) return false;
        var heapSizes = rawMd[(int)tildeStream.Offset + 6];
        var stringIndexSize = (heapSizes & 0x01) != 0 ? 4 : 2;
        var blobIndexSize = (heapSizes & 0x04) != 0 ? 4 : 2;
        var expectedRowSize = 12 + 2 * blobIndexSize + 2 * stringIndexSize;
        var rowSize = reader.GetTableRowSize(TableIndex.AssemblyRef);
        if (rowSize != expectedRowSize) return false;

        var assemblyRefOffsetInTilde = reader.GetTableMetadataOffset(TableIndex.AssemblyRef) - (int)tildeStream.Offset;
        if (assemblyRefOffsetInTilde < 0 || assemblyRefOffsetInTilde + (long)rowNumber * rowSize > tildeStream.Size)
            return false;

        // Deduplicate 8-byte tokens appended to #Blob as [0x08, b0..b7].
        var tokenOffsets = new Dictionary<ulong, uint>();
        var appendedBlob = new List<byte>();
        var rowPatches = new List<(int RowNumber, uint BlobOffset)>(patches.Count);
        foreach (var (rn, token) in patches)
        {
            var key = BinaryPrimitives.ReadUInt64LittleEndian(token);
            if (!tokenOffsets.TryGetValue(key, out var blobOffset))
            {
                blobOffset = blobStream.Size + (uint)appendedBlob.Count;
                appendedBlob.Add(0x08);
                appendedBlob.AddRange(token);
                tokenOffsets[key] = blobOffset;
            }
            rowPatches.Add((rn, blobOffset));
        }

        var newBlobSize = blobStream.Size + (uint)appendedBlob.Count;
        var newBlobPaddedSize = (newBlobSize + 3u) & ~3u;
        if (blobIndexSize == 2 && newBlobSize > 0xFFFF) return false;

        var totalSize = (long)headerPos;
        var newOffsets = new uint[numStreams];
        var newSizes = new uint[numStreams];
        for (var i = 0; i < numStreams; i++)
        {
            newOffsets[i] = (uint)totalSize;
            newSizes[i] = i == blobIdx ? newBlobPaddedSize : streams[i].Size;
            totalSize += (newSizes[i] + 3u) & ~3u;
        }

        var patchedMd = new byte[totalSize];
        rawMd.Slice(0, headerPos).CopyTo(patchedMd);
        for (var i = 0; i < numStreams; i++)
        {
            var shp = streamHeaderPositions[i];
            BinaryPrimitives.WriteUInt32LittleEndian(patchedMd.AsSpan(shp, 4), newOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(patchedMd.AsSpan(shp + 4, 4), newSizes[i]);
            var src = streams[i];
            rawMd.Slice((int)src.Offset, (int)src.Size).CopyTo(patchedMd.AsSpan((int)newOffsets[i]));
            if (i == blobIdx)
                CollectionsMarshal.AsSpan(appendedBlob).CopyTo(patchedMd.AsSpan((int)(newOffsets[i] + src.Size)));
        }

        var newTableStart = (int)newOffsets[tildeIdx] + assemblyRefOffsetInTilde;
        foreach (var (rn, blobOffset) in rowPatches)
        {
            var rowOffset = newTableStart + (rn - 1) * rowSize;
            // Clear AssemblyFlags.PublicKey (0x0001) because we store the 8-byte PublicKeyToken.
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(patchedMd.AsSpan(rowOffset + 8, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(patchedMd.AsSpan(rowOffset + 8, 4), flags & ~1u);
            if (blobIndexSize == 2)
                BinaryPrimitives.WriteUInt16LittleEndian(patchedMd.AsSpan(rowOffset + 12, 2), (ushort)blobOffset);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(patchedMd.AsSpan(rowOffset + 12, 4), blobOffset);
        }

        pinnedHandle = GCHandle.Alloc(patchedMd, GCHandleType.Pinned);
        try
        {
            var moduleMetadata = ModuleMetadata.CreateFromMetadata(pinnedHandle.AddrOfPinnedObject(), patchedMd.Length);
            metadata = AssemblyMetadata.Create(moduleMetadata);
            reference = metadata.GetReference(filePath: path);
            return true;
        }
        catch
        {
            metadata?.Dispose();
            metadata = null;
            if (pinnedHandle.IsAllocated) pinnedHandle.Free();
            pinnedHandle = default;
            throw;
        }
    }
}
