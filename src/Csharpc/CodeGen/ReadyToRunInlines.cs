using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;

namespace Csharpc.CodeGen;

/// <summary>
/// Which methods a ReadyToRun framework assembly's precompiled code inlined into which: the image's inlining table
/// (READYTORUN_SECTION_CROSS_MODULE_INLINE_INFO, 119, or INLINING_INFO2, 114), as the runtime reads it for the profiler
/// (src/coreclr/vm/inlinetracking.cpp; written by ILCompiler.ReadyToRun's InliningInfoNode). .NET runs the framework from
/// that precompiled code, so a method inlined there has no frame of its own in a stack trace: the trace goes from the
/// inlinee's callee straight to the method it was inlined into (the root method compiled, however deep the inlining).
/// Only inlines within the assembly are read (an inlinee or inliner of another module is skipped).
/// </summary>
internal static class ReadyToRunInlines
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<int, int[]>> s_cache = new(StringComparer.Ordinal);

    /// <summary>Inlinee method RID → the RIDs of the methods it was inlined into; empty when the file has no such table.</summary>
    public static IReadOnlyDictionary<int, int[]> Of(string path) => s_cache.GetOrAdd(path, Read);

    private const uint Signature = 0x00525452; // "RTR"
    private const uint FlagMultiModuleVersionBubble = 0x40;
    private const int SectionInliningInfo2 = 114, SectionCrossModuleInlineInfo = 119;

    private static IReadOnlyDictionary<int, int[]> Read(string path)
    {
        var result = new Dictionary<int, int[]>();
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var native = pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory ?? default;
            if (native.Size == 0 || !pe.PEHeaders.TryGetDirectoryOffset(native, out int header)) return result;
            if (header < 0 || header + 16L > stream.Length) return result;
            Span<byte> rtrHeader = stackalloc byte[16];
            stream.Position = header;
            stream.ReadExactly(rtrHeader);
            if (BitConverter.ToUInt32(rtrHeader) != Signature) return result;
            var flags = BitConverter.ToUInt32(rtrHeader.Slice(8, 4));
            var count = BitConverter.ToInt32(rtrHeader.Slice(12, 4));
            if (count <= 0 || header + 16L + count * 12L > stream.Length) return result;
            var tableSize = count * 12;
            byte[]? rentedTable = tableSize > 768 ? ArrayPool<byte>.Shared.Rent(tableSize) : null;
            try
            {
                Span<byte> table = rentedTable is not null ? rentedTable.AsSpan(0, tableSize) : stackalloc byte[tableSize];
                stream.ReadExactly(table);
                for (var i = 0; i < count; i++)
                {
                    var entry = table.Slice(i * 12, 12);
                    var type = BitConverter.ToInt32(entry);
                    if (type is not (SectionInliningInfo2 or SectionCrossModuleInlineInfo)) continue;
                    var directory = new DirectoryEntry(BitConverter.ToInt32(entry.Slice(4, 4)), BitConverter.ToInt32(entry.Slice(8, 4)));
                    if (directory.Size <= 0 || !pe.PEHeaders.TryGetDirectoryOffset(directory, out int start)) continue;
                    if (start < 0 || (long)start + directory.Size > stream.Length) continue;
                    var rentedSection = ArrayPool<byte>.Shared.Rent(directory.Size);
                    try
                    {
                        var section = rentedSection.AsSpan(0, directory.Size);
                        stream.Position = start;
                        stream.ReadExactly(section);
                        if (type == SectionCrossModuleInlineInfo) ReadCrossModule(section, (flags & FlagMultiModuleVersionBubble) != 0, result);
                        else ReadInliningInfo2(section, result);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rentedSection);
                    }
                }
            }
            finally
            {
                if (rentedTable is not null) ArrayPool<byte>.Shared.Return(rentedTable);
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or ArgumentOutOfRangeException or IndexOutOfRangeException or ArgumentException)
        {
            result.Clear(); // not a ReadyToRun image we can read: no frame is hidden
        }
        return result;
    }

    // Native format (src/coreclr/vm/nativeformatreader.h): unsigned integers in 1 to 5 bytes, the low bits of the first saying how many.
    private static uint Unsigned(ReadOnlySpan<byte> s, ref int p)
    {
        uint b = s[p];
        if ((b & 1) == 0) { p += 1; return b >> 1; }
        if ((b & 2) == 0) { var v = (b >> 2) | ((uint)s[p + 1] << 6); p += 2; return v; }
        if ((b & 4) == 0) { var v = (b >> 3) | ((uint)s[p + 1] << 5) | ((uint)s[p + 2] << 13); p += 3; return v; }
        if ((b & 8) == 0) { var v = (b >> 4) | ((uint)s[p + 1] << 4) | ((uint)s[p + 2] << 12) | ((uint)s[p + 3] << 20); p += 4; return v; }
        if ((b & 16) == 0) { var v = BitConverter.ToUInt32(s.Slice(p + 1, 4)); p += 5; return v; }
        throw new BadImageFormatException("ReadyToRun inlining table: bad integer");
    }

    /// <summary>Every entry of a NativeHashtable at the start of the section (AllEntriesEnumerator): the offset of each entry's data.</summary>
    private ref struct EntryEnumerator
    {
        private readonly ReadOnlySpan<byte> _s;
        private readonly int _buckets;
        private readonly int _indexSize;
        private int _bucket;
        private int _p;
        private int _end;

        public int Current { get; private set; }

        public EntryEnumerator(ReadOnlySpan<byte> s)
        {
            _s = s;
            int header = s[0];
            _buckets = 1 << (header >> 2);
            _indexSize = header & 3;
            if (_indexSize > 2) throw new BadImageFormatException("ReadyToRun inlining table: bad hashtable");
            _bucket = -1;
            _p = 0;
            _end = 0;
            Current = 0;
        }

        public EntryEnumerator GetEnumerator() => this;

        private readonly int Bucket(int b) => _indexSize switch
        {
            0 => _s[1 + b],
            1 => BitConverter.ToUInt16(_s.Slice(1 + 2 * b, 2)),
            _ => (int)BitConverter.ToUInt32(_s.Slice(1 + 4 * b, 4)),
        };

        public bool MoveNext()
        {
            while (_p >= _end)
            {
                _bucket++;
                if (_bucket >= _buckets) return false;
                _p = 1 + Bucket(_bucket);
                _end = 1 + Bucket(_bucket + 1);
            }
            _p++; // the hash code's low byte
            var at = _p;
            var delta = (int)Unsigned(_s, ref _p); // GetRelativeOffset: relative to where the offset is stored
            Current = at + delta;
            return true;
        }
    }

    private static void Add(Dictionary<int, int[]> result, int inlinee, List<int> inliners)
    {
        if (inliners.Count == 0) return;
        result[inlinee] = result.TryGetValue(inlinee, out var known) ? [.. known, .. inliners] : [.. inliners];
    }

    /// <summary>CrossModulePersistentInlineTrackingMapR2R: { count, inlinee index &lt;&lt; 2 | flags, [module], [cross-module inliners], inliner RIDs as deltas }.</summary>
    private static void ReadCrossModule(ReadOnlySpan<byte> s, bool multiModule, Dictionary<int, int[]> result)
    {
        var inliners = new List<int>();
        foreach (var entry in new EntryEnumerator(s))
        {
            var p = entry;
            var size = (int)Unsigned(s, ref p);
            var inlinee = Unsigned(s, ref p); size--;
            bool crossModuleInlinee = (inlinee & 1) != 0, hasCrossModuleInliners = (inlinee & 2) != 0;
            if (crossModuleInlinee) continue; // an IL body of another module
            var foreign = false;
            if (multiModule) { foreign = Unsigned(s, ref p) != 0; size--; }
            if (hasCrossModuleInliners)
            {
                var n = (int)Unsigned(s, ref p); size--;
                for (var i = 0; i < n; i++) { Unsigned(s, ref p); size--; }
            }
            inliners.Clear();
            uint rid = 0;
            while (size > 0)
            {
                var value = Unsigned(s, ref p); size--;
                var other = false;
                if (multiModule)
                {
                    rid += value >> 1;
                    if ((value & 1) != 0) { Unsigned(s, ref p); size--; other = true; }
                }
                else rid += value;
                if (!other) inliners.Add((int)rid);
            }
            if (!foreign) Add(result, (int)(inlinee >> 2), inliners);
        }
    }

    /// <summary>PersistentInlineTrackingMapR2R2: { count, inlinee RID &lt;&lt; 1 | foreign, [module], inliner RID deltas &lt;&lt; 1 | foreign, [module] }.</summary>
    private static void ReadInliningInfo2(ReadOnlySpan<byte> s, Dictionary<int, int[]> result)
    {
        var inliners = new List<int>();
        foreach (var entry in new EntryEnumerator(s))
        {
            var p = entry;
            var size = (int)Unsigned(s, ref p);
            var inlinee = Unsigned(s, ref p); size--;
            var foreign = (inlinee & 1) != 0;
            if (foreign) { Unsigned(s, ref p); size--; }
            inliners.Clear();
            uint rid = 0;
            while (size > 0)
            {
                var value = Unsigned(s, ref p); size--;
                rid += value >> 1;
                if ((value & 1) != 0) { Unsigned(s, ref p); size--; continue; }
                inliners.Add((int)rid);
            }
            if (!foreign) Add(result, (int)(inlinee >> 1), inliners);
        }
    }
}
