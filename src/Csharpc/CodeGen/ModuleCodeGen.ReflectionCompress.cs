using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Csharpc.Llvm;

namespace Csharpc.CodeGen;

/// <summary>
/// Compresses large <c>csrt_ReflectionTable</c>, <c>csrt_DelegateMethodTable</c>, and
/// <c>csrt_VirtualDelegateMethodTable</c> payloads into a single shared deduplicated pointer pool plus
/// RFC 1951 DEFLATE-compressed blobs of column-major <c>uint32_t</c> record arrays and NUL-terminated UTF-8
/// member/parameter names, lazily inflated once in <c>src/runtime/type.c</c>.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int ReflectionCompressThresholdBytes = 8192;
    private const int DelegateMethodCompressThresholdBytes = 4096;
    private bool _reflectionCompressionEnabled;

    private void EnableReflectionCompression()
    {
        if (_reflectionCompressionEnabled) return;
        _reflectionCompressionEnabled = true;
        using var rb = new IrBuilder(Llvm);
        rb.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_mtNameRegister)));
        var enable = Runtime("csrt_reflection_enable_compression", Llvm.Void);
        rb.Call(enable.Type, enable.Fn, []);
    }

    /// <summary>Shared deduplicated pointer pool across all compressed reflection and delegate-method tables.</summary>
    private sealed class ReflectionPointerPool(ModuleCodeGen m)
    {
        private readonly nint _nullHandle = LlvmContext.Null(m.Llvm.Ptr).Handle;
        private readonly Dictionary<nint, uint> _ptrIndex = new();
        public readonly List<LLVMValueRef> Ptrs = [];

        public uint PtrIdx(LLVMValueRef v)
        {
            if (v.IsNull || v.Handle == _nullHandle) return 0u;
            if (_ptrIndex.TryGetValue(v.Handle, out var idx)) return idx;
            Ptrs.Add(v);
            return _ptrIndex[v.Handle] = (uint)Ptrs.Count; // 1-based; 0 is NULL
        }

        public void Truncate(int count)
        {
            for (var i = Ptrs.Count - 1; i >= count; i--)
            {
                _ptrIndex.Remove(Ptrs[i].Handle);
                Ptrs.RemoveAt(i);
            }
        }

        public LLVMValueRef EmitGlobal() => m.ConstTable("csharpc.reflection.ptrs", m.Llvm.Ptr, Ptrs);
    }

    private readonly record struct AttrRow(uint Type, uint Create, uint Data);
    private readonly record struct ParamRow(uint Name, uint Type, uint DefaultValue, uint Attrs, uint AttrCount, uint Flags);
    private readonly record struct MethodRow(
        uint Name, uint Decl, uint Ret, uint Invoke, uint Params, uint Attrs, uint ParamCount,
        uint AttrCount, uint MethodAttrs, uint Flags, uint Fn, uint Id, uint OpenFn, uint RetAttrs, uint RetAttrCount, uint ImplAttrs);
    private readonly record struct PropRow(uint Name, uint Type, uint Getter, uint Setter, uint Attrs, uint AttrCount, uint Flags);
    private readonly record struct FieldRow(uint Name, uint Decl, uint Type, uint Get, uint Set, uint Attrs, uint AttrCount, uint FieldAttrs);
    private readonly record struct EventRow(uint Name, uint Decl, uint Type, uint Add, uint Remove, uint Raise, uint Attrs, uint AttrCount, uint Flags, uint EventAttrs);

    /// <summary>
    /// Flat row array with value-based single-row interning, exact-slice deduplication, and contiguous
    /// subslice/suffix reuse. Adding longer slices first lets inherited base-class tails reuse derived slices
    /// at zero cost while preserving exact RuntimeType member order.
    /// </summary>
    private sealed class FlatSliceTable<TRow> where TRow : struct, IEquatable<TRow>
    {
        private const int MaxCandidateScan = 64;
        private readonly Dictionary<TRow, int> _firstPos = new();
        private readonly Dictionary<TRow, List<int>> _positions = new();
        private readonly Dictionary<SliceKey, uint> _exactSlices = new();

        public readonly List<TRow> Rows = [];

        private readonly struct SliceKey(TRow[] items, int hash) : IEquatable<SliceKey>
        {
            public readonly TRow[] Items = items;
            private readonly int _hash = hash;

            public static SliceKey Create(TRow[] items)
            {
                var h = new HashCode();
                h.Add(items.Length);
                for (var i = 0; i < items.Length; i++) h.Add(items[i]);
                return new SliceKey(items, h.ToHashCode());
            }

            public bool Equals(SliceKey other)
            {
                if (_hash != other._hash || Items.Length != other.Items.Length) return false;
                for (var i = 0; i < Items.Length; i++)
                    if (!Items[i].Equals(other.Items[i])) return false;
                return true;
            }

            public override bool Equals(object? obj) => obj is SliceKey other && Equals(other);
            public override int GetHashCode() => _hash;
        }

        private void IndexRow(TRow row, int pos)
        {
            _firstPos.TryAdd(row, pos);
            if (!_positions.TryGetValue(row, out var list))
                _positions[row] = [pos];
            else if (list.Count < MaxCandidateScan)
                list.Add(pos);
        }

        public uint AddSingle(TRow row)
        {
            if (_firstPos.TryGetValue(row, out var pos)) return (uint)pos + 1u;
            pos = Rows.Count;
            Rows.Add(row);
            IndexRow(row, pos);
            return (uint)pos + 1u;
        }

        public uint AddSlice(TRow[] items)
        {
            if (items.Length == 0) return 0u;
            if (items.Length == 1) return AddSingle(items[0]);
            var key = SliceKey.Create(items);
            if (_exactSlices.TryGetValue(key, out var existing)) return existing;

            // Subslice/suffix reuse: if this slice already appears contiguously in Rows (e.g. a base type's
            // member list at the tail of a derived type's list), point directly into it.
            if (_positions.TryGetValue(items[0], out var candidates))
            {
                var len = items.Length;
                var last = items[len - 1];
                for (var c = 0; c < candidates.Count; c++)
                {
                    var pos = candidates[c];
                    if (pos + len > Rows.Count || !Rows[pos + len - 1].Equals(last)) continue;
                    var match = true;
                    for (var i = 1; i < len - 1; i++)
                        if (!Rows[pos + i].Equals(items[i])) { match = false; break; }
                    if (match) return _exactSlices[key] = (uint)pos + 1u;
                }
            }

            var start0 = Rows.Count;
            for (var i = 0; i < items.Length; i++)
            {
                Rows.Add(items[i]);
                IndexRow(items[i], start0 + i);
            }
            return _exactSlices[key] = (uint)start0 + 1u;
        }

        /// <summary>Assigns 1-based slice starts for all entries, placing longer slices first to maximize suffix reuse.</summary>
        public uint[] AddSlicesLongestFirst(IReadOnlyList<TRow[]> slices)
        {
            var starts = new uint[slices.Count];
            var order = new List<int>(slices.Count);
            for (var i = 0; i < slices.Count; i++)
                if (slices[i].Length > 0) order.Add(i);
            order.Sort((a, b) =>
            {
                var cmp = slices[b].Length.CompareTo(slices[a].Length);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            foreach (var idx in order)
                starts[idx] = AddSlice(slices[idx]);
            return starts;
        }
    }

    private sealed class ReflectionBlobEncoder(ModuleCodeGen m, ReflectionPointerPool ptrs)
    {
        private readonly Dictionary<string, uint> _nameOffsets = new(StringComparer.Ordinal);
        private readonly Dictionary<MethodRecordData, MethodRow> _encodedMethods = new(ReferenceEqualityComparer.Instance);

        public readonly MemoryStream Names = new();
        public readonly FlatSliceTable<AttrRow> FlatAttrs = new();
        public readonly FlatSliceTable<ParamRow> FlatParams = new();
        public readonly FlatSliceTable<MethodRow> FlatMethods = new();

        public uint PtrIdx(LLVMValueRef v) => ptrs.PtrIdx(v);

        public bool TryStrOff(LLVMValueRef v, out uint off)
        {
            if (v.IsNull || v.Handle == LlvmContext.Null(m.Llvm.Ptr).Handle) { off = 0u; return true; }
            if (!m._cStringText.TryGetValue(v.Handle, out var text)) { off = 0u; return false; }
            if (_nameOffsets.TryGetValue(text, out off)) return true;
            off = checked((uint)Names.Length + 1u); // 1-based; 0 is NULL
            var byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount <= 256)
            {
                Span<byte> buf = stackalloc byte[byteCount];
                Encoding.UTF8.GetBytes(text.AsSpan(), buf);
                Names.Write(buf);
            }
            else
            {
                var utf8 = Encoding.UTF8.GetBytes(text);
                Names.Write(utf8, 0, utf8.Length);
            }
            Names.WriteByte(0);
            _nameOffsets[text] = off;
            return true;
        }

        public uint AddAttrs(List<AttributeRecordData> list)
        {
            if (list.Count == 0) return 0u;
            var rows = new AttrRow[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var a = list[i];
                var t = PtrIdx(Checked(a.Type, "attribute type"));
                var c = PtrIdx(Checked(a.Create, "attribute factory"));
                var d = m._attributeDataUsed ? PtrIdx(Checked(a.Data, "attribute data")) : 0u;
                rows[i] = new AttrRow(t, c, d);
            }
            return FlatAttrs.AddSlice(rows);
        }

        private bool TryAddParams(List<ParameterRecordData> list, out uint start)
        {
            if (list.Count == 0) { start = 0u; return true; }
            var rows = new ParamRow[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (!TryStrOff(p.Name, out var nameOff)) { start = 0u; return false; }
                rows[i] = new ParamRow(nameOff, PtrIdx(p.Type), PtrIdx(p.DefaultValue),
                    AddAttrs(p.Attributes), (uint)AttributeCountValue(p.Attributes), p.Flags);
            }
            start = FlatParams.AddSlice(rows);
            return true;
        }

        public bool TryEncodeMethod(MethodRecordData r, out MethodRow row)
        {
            if (_encodedMethods.TryGetValue(r, out row)) return true;
            if (r.Name.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)r.Method ?? r.SyntheticKey}' has no name");
            if (r.Declaring.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)r.Method ?? r.SyntheticKey}' has no declaring type");
            if (r.ReturnType.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)r.Method ?? r.SyntheticKey}' has no return type");
            if (r.Invoke.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)r.Method ?? r.SyntheticKey}' has no invoker");
            foreach (var p in r.Parameters)
                if (p.Name.IsNull || p.Type.IsNull || p.DefaultValue.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)r.Method ?? r.SyntheticKey}' has an incomplete parameter");
            if (!TryStrOff(r.Name, out var nameOff) || !TryAddParams(r.Parameters, out var paramStart))
            {
                row = default;
                return false;
            }
            m.MarkAddressSignificant(r.Function);
            m.MarkAddressSignificant(r.OpenFunction);
            row = new MethodRow(
                nameOff,
                PtrIdx(r.Declaring),
                PtrIdx(r.ReturnType),
                PtrIdx(r.Invoke),
                paramStart,
                AddAttrs(r.Attributes),
                (uint)r.Parameters.Count,
                (uint)AttributeCountValue(r.Attributes),
                r.MethodAttributes,
                r.Flags,
                PtrIdx(r.Function),
                r.Method is not null ? m.MemberIdentityId(r.Method) : m.NextSyntheticIdentityId(r.SyntheticKey!),
                PtrIdx(r.OpenFunction),
                AddAttrs(r.ReturnAttributes),
                (uint)AttributeCountValue(r.ReturnAttributes),
                r.ImplFlags);
            _encodedMethods[r] = row;
            return true;
        }

        public bool TryEncodeMethodList(List<MethodRecordData> list, out MethodRow[] rows)
        {
            if (list.Count == 0) { rows = []; return true; }
            rows = new MethodRow[list.Count];
            for (var i = 0; i < list.Count; i++)
                if (!TryEncodeMethod(list[i], out rows[i])) return false;
            return true;
        }

        public bool TryGetOrAddMethod(MethodRecordData? r, out uint idx)
        {
            if (r is null) { idx = 0u; return true; }
            if (!TryEncodeMethod(r, out var row)) { idx = 0u; return false; }
            idx = FlatMethods.AddSingle(row);
            return true;
        }

        public static void WriteU32(byte[] raw, ref int pos, uint v)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(pos, 4), v);
            pos += 4;
        }

        public static void WriteCol<T>(byte[] raw, ref int pos, List<T> list, Func<T, uint> sel)
        {
            foreach (var item in list) WriteU32(raw, ref pos, sel(item));
        }

        public void WriteMethodsParamsAttrsNames(byte[] raw, ref int pos)
        {
            var methods = FlatMethods.Rows;
            WriteCol(raw, ref pos, methods, r => r.Name);
            WriteCol(raw, ref pos, methods, r => r.Decl);
            WriteCol(raw, ref pos, methods, r => r.Ret);
            WriteCol(raw, ref pos, methods, r => r.Invoke);
            WriteCol(raw, ref pos, methods, r => r.Params);
            WriteCol(raw, ref pos, methods, r => r.Attrs);
            WriteCol(raw, ref pos, methods, r => r.ParamCount);
            WriteCol(raw, ref pos, methods, r => r.AttrCount);
            WriteCol(raw, ref pos, methods, r => r.MethodAttrs);
            WriteCol(raw, ref pos, methods, r => r.Flags);
            WriteCol(raw, ref pos, methods, r => r.Fn);
            WriteCol(raw, ref pos, methods, r => r.Id);
            WriteCol(raw, ref pos, methods, r => r.OpenFn);
            WriteCol(raw, ref pos, methods, r => r.RetAttrs);
            WriteCol(raw, ref pos, methods, r => r.RetAttrCount);
            WriteCol(raw, ref pos, methods, r => r.ImplAttrs);

            var parameters = FlatParams.Rows;
            WriteCol(raw, ref pos, parameters, r => r.Name);
            WriteCol(raw, ref pos, parameters, r => r.Type);
            WriteCol(raw, ref pos, parameters, r => r.DefaultValue);
            WriteCol(raw, ref pos, parameters, r => r.Attrs);
            WriteCol(raw, ref pos, parameters, r => r.AttrCount);
            WriteCol(raw, ref pos, parameters, r => r.Flags);

            var attrs = FlatAttrs.Rows;
            WriteCol(raw, ref pos, attrs, r => r.Type);
            WriteCol(raw, ref pos, attrs, r => r.Create);
            WriteCol(raw, ref pos, attrs, r => r.Data);

            if (Names.Length > 0)
            {
                Buffer.BlockCopy(Names.GetBuffer(), 0, raw, pos, (int)Names.Length);
                pos += (int)Names.Length;
            }
        }
    }

    private void EmitCompressedReflectionTables(ReflectionPointerPool sharedPtrs,
        List<(LLVMValueRef TableGlobal, long EntryCount, string Prefix, byte[] Raw)> tables)
    {
        var ptrsGlobal = sharedPtrs.EmitGlobal();
        var ptrCount = checked((uint)sharedPtrs.Ptrs.Count);
        foreach (var (tableGlobal, entryCount, prefix, raw) in tables)
        {
            var compressed = new MemoryStream();
            using (var deflate = new DeflateStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(raw, 0, raw.Length);

            var blobInit = Llvm.ConstBytes(compressed.ToArray());
            var blobGlobal = Module.AddGlobal(prefix + ".blob", Native.LLVMTypeOf(blobInit), blobInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(blobGlobal, 2);

            var compInit = Llvm.ConstStruct(
                ptrsGlobal,
                blobGlobal,
                Llvm.ConstUInt(Llvm.I32, checked((uint)compressed.Length)),
                Llvm.ConstUInt(Llvm.I32, checked((uint)raw.Length)),
                Llvm.ConstUInt(Llvm.I32, ptrCount),
                Llvm.ConstUInt(Llvm.I32, 0u));
            var compGlobal = Module.AddGlobal(prefix + ".compressed", Native.LLVMTypeOf(compInit), compInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(compGlobal, 2);
            Native.LLVMSetInitializer(tableGlobal, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, -entryCount), compGlobal));
        }
        EnableReflectionCompression();
    }

    private byte[]? TryPrepareCompressedReflectionTable(List<ReflectionEntry> kept, ReflectionPointerPool sharedPtrs)
    {
        if (kept.Count == 0 || _mtNameRegister.IsNull) return null;

        long estimatedBytes = (long)kept.Count * 112;
        foreach (var e in kept)
        {
            estimatedBytes += (long)(e.Constructors.Count + e.Methods.Count) * 104
                + (long)e.Properties.Count * 48
                + (long)e.Fields.Count * 56
                + (long)e.Events.Count * 72
                + (long)e.Attributes.Count * 24
                + (long)(e.InheritedAttributes?.Count ?? 0) * 24;
            foreach (var p in e.Properties)
            {
                if (p.Getter is not null) estimatedBytes += 104;
                if (p.Setter is not null) estimatedBytes += 104;
            }
            foreach (var ev in e.Events)
            {
                if (ev.Add is not null) estimatedBytes += 104;
                if (ev.Remove is not null) estimatedBytes += 104;
                if (ev.Raise is not null) estimatedBytes += 104;
            }
        }
        if (estimatedBytes <= ReflectionCompressThresholdBytes) return null;

        var savedPtrCount = sharedPtrs.Ptrs.Count;
        var enc = new ReflectionBlobEncoder(this, sharedPtrs);

        // Pass 1: encode every constructor/method slice so FlatMethods can place longer slices first,
        // letting base-class method lists share derived-class suffixes and interning identical rows.
        var methodSlices = new MethodRow[kept.Count * 2][];
        for (var i = 0; i < kept.Count; i++)
        {
            var e = kept[i];
            if (!enc.TryEncodeMethodList(e.Constructors, out methodSlices[i * 2])
                || !enc.TryEncodeMethodList(e.Methods, out methodSlices[i * 2 + 1]))
            {
                sharedPtrs.Truncate(savedPtrCount);
                return null;
            }
        }
        var methodStarts = enc.FlatMethods.AddSlicesLongestFirst(methodSlices);

        // Pass 2: encode property, field, and event slices (property/event accessors intern directly into FlatMethods).
        var propSlices = new PropRow[kept.Count][];
        var fieldSlices = new FieldRow[kept.Count][];
        var eventSlices = new EventRow[kept.Count][];
        var entryMts = new uint[kept.Count];
        var entryOwnAttrs = new uint[kept.Count];
        var entryInhAttrs = new uint[kept.Count];

        for (var i = 0; i < kept.Count; i++)
        {
            var e = kept[i];
            entryMts[i] = enc.PtrIdx(Checked(e.Mt, "method table of " + e.Type));
            entryOwnAttrs[i] = enc.AddAttrs(e.Attributes);

            if (e.Properties.Count > 0)
            {
                var rows = new PropRow[e.Properties.Count];
                for (var j = 0; j < e.Properties.Count; j++)
                {
                    var p = e.Properties[j];
                    if (!enc.TryStrOff(p.Name, out var nameOff)
                        || !enc.TryGetOrAddMethod(p.Getter, out var getterIdx)
                        || !enc.TryGetOrAddMethod(p.Setter, out var setterIdx))
                    {
                        sharedPtrs.Truncate(savedPtrCount);
                        return null;
                    }
                    rows[j] = new PropRow(nameOff, enc.PtrIdx(Checked(p.Type, "property type")), getterIdx, setterIdx,
                        enc.AddAttrs(p.Attributes), (uint)AttributeCountValue(p.Attributes), p.Flags);
                }
                propSlices[i] = rows;
            }
            else propSlices[i] = [];

            if (e.Fields.Count > 0)
            {
                var rows = new FieldRow[e.Fields.Count];
                for (var j = 0; j < e.Fields.Count; j++)
                {
                    var f = e.Fields[j];
                    if (!enc.TryStrOff(f.Name, out var nameOff))
                    {
                        sharedPtrs.Truncate(savedPtrCount);
                        return null;
                    }
                    rows[j] = new FieldRow(nameOff, enc.PtrIdx(Checked(f.Declaring, "field declaring type")),
                        enc.PtrIdx(Checked(f.Type, "field type")), enc.PtrIdx(f.Get), enc.PtrIdx(f.Set),
                        enc.AddAttrs(f.Attributes), (uint)AttributeCountValue(f.Attributes), f.FieldAttributes);
                }
                fieldSlices[i] = rows;
            }
            else fieldSlices[i] = [];

            if (e.Events.Count > 0)
            {
                var rows = new EventRow[e.Events.Count];
                for (var j = 0; j < e.Events.Count; j++)
                {
                    var ev = e.Events[j];
                    if (!enc.TryStrOff(ev.Name, out var nameOff)
                        || !enc.TryGetOrAddMethod(ev.Add, out var addIdx)
                        || !enc.TryGetOrAddMethod(ev.Remove, out var removeIdx)
                        || !enc.TryGetOrAddMethod(ev.Raise, out var raiseIdx))
                    {
                        sharedPtrs.Truncate(savedPtrCount);
                        return null;
                    }
                    rows[j] = new EventRow(nameOff, enc.PtrIdx(Checked(ev.Declaring, "event declaring type")),
                        enc.PtrIdx(Checked(ev.Type, "event handler type")), addIdx, removeIdx, raiseIdx,
                        enc.AddAttrs(ev.Attributes), (uint)AttributeCountValue(ev.Attributes), ev.Flags, ev.EventAttributes);
                }
                eventSlices[i] = rows;
            }
            else eventSlices[i] = [];

            entryInhAttrs[i] = enc.AddAttrs(e.InheritedAttributes ?? []);
        }

        var flatProps = new FlatSliceTable<PropRow>();
        var flatFields = new FlatSliceTable<FieldRow>();
        var flatEvents = new FlatSliceTable<EventRow>();
        var propStarts = flatProps.AddSlicesLongestFirst(propSlices);
        var fieldStarts = flatFields.AddSlicesLongestFirst(fieldSlices);
        var eventStarts = flatEvents.AddSlicesLongestFirst(eventSlices);

        var flatEntries = new List<(uint Mt, uint Ctors, uint Methods, uint Attrs, uint Props, uint CtorCount, uint MethodCount,
            uint AttrCount, uint Described, uint PropCount, uint FieldCount, uint Fields, uint Events, uint EventCount,
            uint InhAttrs, uint InhAttrCount, uint InhKnown)>(kept.Count);
        for (var i = 0; i < kept.Count; i++)
        {
            var e = kept[i];
            flatEntries.Add((
                entryMts[i], methodStarts[i * 2], methodStarts[i * 2 + 1], entryOwnAttrs[i], propStarts[i],
                (uint)e.Constructors.Count, (uint)e.Methods.Count, (uint)AttributeCountValue(e.Attributes),
                e.Described, (uint)e.Properties.Count, (uint)e.Fields.Count, fieldStarts[i],
                eventStarts[i], (uint)e.Events.Count,
                entryInhAttrs[i], (uint)(e.InheritedAttributes?.Count ?? 0), e.InheritedAttributes is null ? 0u : 1u));
        }

        var wordCount = (long)flatEntries.Count * 17
            + (long)enc.FlatMethods.Rows.Count * 16
            + (long)enc.FlatParams.Rows.Count * 6
            + (long)flatProps.Rows.Count * 7
            + (long)flatFields.Rows.Count * 8
            + (long)flatEvents.Rows.Count * 10
            + (long)enc.FlatAttrs.Rows.Count * 3;
        var raw = new byte[checked((int)(32 + wordCount * 4 + enc.Names.Length))];
        var pos = 0;

        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEntries.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatMethods.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatParams.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatProps.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatFields.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEvents.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatAttrs.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.Names.Length);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Mt);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Ctors);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Methods);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Props);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.CtorCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.MethodCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Described);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.PropCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.FieldCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Fields);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Events);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.EventCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.InhAttrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.InhAttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.InhKnown);

        var methods = enc.FlatMethods.Rows;
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Decl);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Ret);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Invoke);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Params);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.ParamCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.MethodAttrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Flags);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Fn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.Id);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.OpenFn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.RetAttrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.RetAttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, methods, r => r.ImplAttrs);

        var parameters = enc.FlatParams.Rows;
        ReflectionBlobEncoder.WriteCol(raw, ref pos, parameters, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, parameters, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, parameters, r => r.DefaultValue);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, parameters, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, parameters, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, parameters, r => r.Flags);

        var props = flatProps.Rows;
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.Getter);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.Setter);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, props, r => r.Flags);

        var fields = flatFields.Rows;
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.Decl);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.Get);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.Set);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, fields, r => r.FieldAttrs);

        var events = flatEvents.Rows;
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Decl);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Add);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Remove);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Raise);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.Flags);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, events, r => r.EventAttrs);

        var attrs = enc.FlatAttrs.Rows;
        ReflectionBlobEncoder.WriteCol(raw, ref pos, attrs, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, attrs, r => r.Create);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, attrs, r => r.Data);

        if (enc.Names.Length > 0)
            Buffer.BlockCopy(enc.Names.GetBuffer(), 0, raw, pos, (int)enc.Names.Length);

        return raw;
    }

    private byte[]? TryPrepareCompressedDelegateMethodTable(ReflectionPointerPool sharedPtrs)
    {
        if (_delegateMethods.Count == 0 || _mtNameRegister.IsNull) return null;
        long estimatedBytes = (long)_delegateMethods.Count * 120;
        foreach (var (_, record) in _delegateMethods.Values)
            estimatedBytes += (long)record.Parameters.Count * 40 + (long)record.Attributes.Count * 24;
        if (estimatedBytes <= DelegateMethodCompressThresholdBytes) return null;

        var savedPtrCount = sharedPtrs.Ptrs.Count;
        var enc = new ReflectionBlobEncoder(this, sharedPtrs);
        var flatEntries = new List<(uint Fn, uint Method)>(_delegateMethods.Count);
        foreach (var (fn, record) in _delegateMethods.Values)
        {
            if (!enc.TryGetOrAddMethod(record, out var methodIdx))
            {
                sharedPtrs.Truncate(savedPtrCount);
                return null;
            }
            var fnIdx = enc.PtrIdx(Checked(Module.GetFunction(fn), "delegate function of " + record.Method));
            flatEntries.Add((fnIdx, methodIdx));
        }

        var wordCount = (long)flatEntries.Count * 2
            + (long)enc.FlatMethods.Rows.Count * 16
            + (long)enc.FlatParams.Rows.Count * 6
            + (long)enc.FlatAttrs.Rows.Count * 3;
        var raw = new byte[checked((int)(20 + wordCount * 4 + enc.Names.Length))];
        var pos = 0;

        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEntries.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatMethods.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatParams.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatAttrs.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.Names.Length);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Fn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Method);
        enc.WriteMethodsParamsAttrsNames(raw, ref pos);

        return raw;
    }

    private byte[]? TryPrepareCompressedVirtualDelegateMethodTable(ReflectionPointerPool sharedPtrs)
    {
        if (_virtualDelegateMethods.Count == 0 || _mtNameRegister.IsNull) return null;
        long estimatedBytes = (long)_virtualDelegateMethods.Count * 40;
        var uniqueRecords = new HashSet<MethodRecordData>(ReferenceEqualityComparer.Instance);
        foreach (var (_, _, record) in _virtualDelegateMethods.Values)
            if (uniqueRecords.Add(record))
                estimatedBytes += 104 + (long)record.Parameters.Count * 40 + (long)record.Attributes.Count * 24;
        if (estimatedBytes <= DelegateMethodCompressThresholdBytes) return null;

        var savedPtrCount = sharedPtrs.Ptrs.Count;
        var enc = new ReflectionBlobEncoder(this, sharedPtrs);
        var flatEntries = new List<(uint TargetMt, uint Fn, uint Method)>(_virtualDelegateMethods.Count);
        foreach (var (targetMt, fn, record) in _virtualDelegateMethods.Values)
        {
            if (!enc.TryGetOrAddMethod(record, out var methodIdx))
            {
                sharedPtrs.Truncate(savedPtrCount);
                return null;
            }
            var mtIdx = enc.PtrIdx(targetMt);
            var fnIdx = enc.PtrIdx(Checked(Module.GetFunction(fn), "virtual delegate function of " + record.Method));
            flatEntries.Add((mtIdx, fnIdx, methodIdx));
        }

        var wordCount = (long)flatEntries.Count * 3
            + (long)enc.FlatMethods.Rows.Count * 16
            + (long)enc.FlatParams.Rows.Count * 6
            + (long)enc.FlatAttrs.Rows.Count * 3;
        var raw = new byte[checked((int)(20 + wordCount * 4 + enc.Names.Length))];
        var pos = 0;

        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEntries.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatMethods.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatParams.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatAttrs.Rows.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.Names.Length);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.TargetMt);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Fn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Method);
        enc.WriteMethodsParamsAttrsNames(raw, ref pos);

        return raw;
    }
}
