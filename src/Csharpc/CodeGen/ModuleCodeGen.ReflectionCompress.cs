using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Csharpc.Llvm;

namespace Csharpc.CodeGen;

/// <summary>
/// Compresses large <c>csrt_ReflectionTable</c>, <c>csrt_DelegateMethodTable</c>, and
/// <c>csrt_VirtualDelegateMethodTable</c> payloads into a deduplicated pointer pool plus a single
/// RFC 1951 DEFLATE-compressed blob of column-major <c>uint32_t</c> record arrays and NUL-terminated UTF-8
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

    private sealed class ReflectionBlobEncoder(ModuleCodeGen m)
    {
        private readonly nint _nullHandle = LlvmContext.Null(m.Llvm.Ptr).Handle;
        private readonly Dictionary<nint, uint> _ptrIndex = new();
        private readonly Dictionary<string, uint> _nameOffsets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, uint> _attrSlices = new(StringComparer.Ordinal);
        private readonly Dictionary<string, uint> _paramSlices = new(StringComparer.Ordinal);
        private readonly Dictionary<MethodRecordData, uint> _methodIndexByObj = new(ReferenceEqualityComparer.Instance);

        public readonly List<LLVMValueRef> Ptrs = [];
        public readonly MemoryStream Names = new();
        public readonly List<(uint Type, uint Create, uint Data)> FlatAttrs = [];
        public readonly List<(uint Name, uint Type, uint DefaultValue, uint Attrs, uint AttrCount, uint Flags)> FlatParams = [];
        public readonly List<(uint Name, uint Decl, uint Ret, uint Invoke, uint Params, uint Attrs, uint ParamCount,
            uint AttrCount, uint MethodAttrs, uint Flags, uint Fn, uint Id, uint OpenFn, uint RetAttrs, uint RetAttrCount, uint ImplAttrs)> FlatMethods = [];

        public uint PtrIdx(LLVMValueRef v)
        {
            if (v.IsNull || v.Handle == _nullHandle) return 0u;
            if (_ptrIndex.TryGetValue(v.Handle, out var idx)) return idx;
            Ptrs.Add(v);
            return _ptrIndex[v.Handle] = (uint)Ptrs.Count; // 1-based; 0 is NULL
        }

        public bool TryStrOff(LLVMValueRef v, out uint off)
        {
            if (v.IsNull || v.Handle == _nullHandle) { off = 0u; return true; }
            if (!m._cStringText.TryGetValue(v.Handle, out var text)) { off = 0u; return false; }
            if (_nameOffsets.TryGetValue(text, out off)) return true;
            var utf8 = Encoding.UTF8.GetBytes(text);
            off = checked((uint)Names.Length + 1u); // 1-based; 0 is NULL
            Names.Write(utf8, 0, utf8.Length);
            Names.WriteByte(0);
            _nameOffsets[text] = off;
            return true;
        }

        public uint AddAttrs(List<AttributeRecordData> list)
        {
            if (list.Count == 0) return 0u;
            var key = new StringBuilder(list.Count * 24);
            var rows = new (uint Type, uint Create, uint Data)[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var a = list[i];
                var t = PtrIdx(Checked(a.Type, "attribute type"));
                var c = PtrIdx(Checked(a.Create, "attribute factory"));
                var d = m._attributeDataUsed ? PtrIdx(Checked(a.Data, "attribute data")) : 0u;
                rows[i] = (t, c, d);
                key.Append(t).Append(',').Append(c).Append(',').Append(d).Append(';');
            }
            var k = key.ToString();
            if (_attrSlices.TryGetValue(k, out var existing)) return existing;
            var start = (uint)FlatAttrs.Count + 1u;
            FlatAttrs.AddRange(rows);
            return _attrSlices[k] = start;
        }

        private bool TryAddParams(List<ParameterRecordData> list, out uint start)
        {
            if (list.Count == 0) { start = 0u; return true; }
            var key = new StringBuilder(list.Count * 32);
            var rows = new (uint Name, uint Type, uint DefaultValue, uint Attrs, uint AttrCount, uint Flags)[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (!TryStrOff(p.Name, out var nameOff)) { start = 0u; return false; }
                var type = PtrIdx(p.Type);
                var def = PtrIdx(p.DefaultValue);
                var attrs = AddAttrs(p.Attributes);
                var attrCount = (uint)AttributeCountValue(p.Attributes);
                rows[i] = (nameOff, type, def, attrs, attrCount, p.Flags);
                key.Append(nameOff).Append(',').Append(type).Append(',').Append(def)
                    .Append(',').Append(attrs).Append(',').Append(attrCount).Append(',').Append(p.Flags).Append(';');
            }
            var k = key.ToString();
            if (_paramSlices.TryGetValue(k, out start)) return true;
            start = (uint)FlatParams.Count + 1u;
            FlatParams.AddRange(rows);
            _paramSlices[k] = start;
            return true;
        }

        public bool TryEncodeMethod(MethodRecordData r, out (uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint) row)
        {
            foreach (var (value, what) in new[] { (r.Name, "name"), (r.Declaring, "declaring type"), (r.ReturnType, "return type"), (r.Invoke, "invoker") })
                if (value.IsNull) throw new InvalidOperationException($"reflection record of '{r.Method}' has no {what}");
            foreach (var p in r.Parameters)
                if (p.Name.IsNull || p.Type.IsNull || p.DefaultValue.IsNull) throw new InvalidOperationException($"reflection record of '{r.Method}' has an incomplete parameter");
            if (!TryStrOff(r.Name, out var nameOff) || !TryAddParams(r.Parameters, out var paramStart))
            {
                row = default;
                return false;
            }
            m.MarkAddressSignificant(r.Function);
            m.MarkAddressSignificant(r.OpenFunction);
            row = (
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
                PtrIdx(m.MemberIdentity(r.Method)),
                PtrIdx(r.OpenFunction),
                AddAttrs(r.ReturnAttributes),
                (uint)AttributeCountValue(r.ReturnAttributes),
                (uint)r.Method.OriginalDefinition.MethodImplementationFlags);
            return true;
        }

        public bool TryAddMethodSlice(List<MethodRecordData> list, out uint start)
        {
            if (list.Count == 0) { start = 0u; return true; }
            start = (uint)FlatMethods.Count + 1u;
            for (var i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (!TryEncodeMethod(r, out var row)) return false;
                var idx = (uint)FlatMethods.Count + 1u;
                FlatMethods.Add(row);
                _methodIndexByObj.TryAdd(r, idx);
            }
            return true;
        }

        public bool TryGetOrAddMethod(MethodRecordData? r, out uint idx)
        {
            if (r is null) { idx = 0u; return true; }
            if (_methodIndexByObj.TryGetValue(r, out idx)) return true;
            if (!TryEncodeMethod(r, out var row)) { idx = 0u; return false; }
            idx = (uint)FlatMethods.Count + 1u;
            FlatMethods.Add(row);
            _methodIndexByObj[r] = idx;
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
            WriteCol(raw, ref pos, FlatMethods, r => r.Name);
            WriteCol(raw, ref pos, FlatMethods, r => r.Decl);
            WriteCol(raw, ref pos, FlatMethods, r => r.Ret);
            WriteCol(raw, ref pos, FlatMethods, r => r.Invoke);
            WriteCol(raw, ref pos, FlatMethods, r => r.Params);
            WriteCol(raw, ref pos, FlatMethods, r => r.Attrs);
            WriteCol(raw, ref pos, FlatMethods, r => r.ParamCount);
            WriteCol(raw, ref pos, FlatMethods, r => r.AttrCount);
            WriteCol(raw, ref pos, FlatMethods, r => r.MethodAttrs);
            WriteCol(raw, ref pos, FlatMethods, r => r.Flags);
            WriteCol(raw, ref pos, FlatMethods, r => r.Fn);
            WriteCol(raw, ref pos, FlatMethods, r => r.Id);
            WriteCol(raw, ref pos, FlatMethods, r => r.OpenFn);
            WriteCol(raw, ref pos, FlatMethods, r => r.RetAttrs);
            WriteCol(raw, ref pos, FlatMethods, r => r.RetAttrCount);
            WriteCol(raw, ref pos, FlatMethods, r => r.ImplAttrs);

            WriteCol(raw, ref pos, FlatParams, r => r.Name);
            WriteCol(raw, ref pos, FlatParams, r => r.Type);
            WriteCol(raw, ref pos, FlatParams, r => r.DefaultValue);
            WriteCol(raw, ref pos, FlatParams, r => r.Attrs);
            WriteCol(raw, ref pos, FlatParams, r => r.AttrCount);
            WriteCol(raw, ref pos, FlatParams, r => r.Flags);

            WriteCol(raw, ref pos, FlatAttrs, r => r.Type);
            WriteCol(raw, ref pos, FlatAttrs, r => r.Create);
            WriteCol(raw, ref pos, FlatAttrs, r => r.Data);

            if (Names.Length > 0)
            {
                Buffer.BlockCopy(Names.GetBuffer(), 0, raw, pos, (int)Names.Length);
                pos += (int)Names.Length;
            }
        }

        public LLVMValueRef EmitCompressedGlobal(string prefix, byte[] raw)
        {
            var compressed = new MemoryStream();
            using (var deflate = new DeflateStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(raw, 0, raw.Length);

            var ptrsGlobal = m.ConstTable(prefix + ".ptrs", m.Llvm.Ptr, Ptrs);
            var blobInit = m.Llvm.ConstBytes(compressed.ToArray());
            var blobGlobal = m.Module.AddGlobal(prefix + ".blob", Native.LLVMTypeOf(blobInit), blobInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(blobGlobal, 2);

            var compInit = m.Llvm.ConstStruct(
                ptrsGlobal,
                blobGlobal,
                m.Llvm.ConstUInt(m.Llvm.I32, checked((uint)compressed.Length)),
                m.Llvm.ConstUInt(m.Llvm.I32, checked((uint)raw.Length)),
                m.Llvm.ConstUInt(m.Llvm.I32, checked((uint)Ptrs.Count)),
                m.Llvm.ConstUInt(m.Llvm.I32, 0u));
            var compGlobal = m.Module.AddGlobal(prefix + ".compressed", Native.LLVMTypeOf(compInit), compInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(compGlobal, 2);
            return compGlobal;
        }
    }

    private bool TryEmitCompressedReflectionTable(List<ReflectionEntry> kept)
    {
        if (kept.Count == 0 || _mtNameRegister.IsNull) return false;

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
        if (estimatedBytes <= ReflectionCompressThresholdBytes) return false;

        var enc = new ReflectionBlobEncoder(this);
        var flatProps = new List<(uint Name, uint Type, uint Getter, uint Setter, uint Attrs, uint AttrCount, uint Flags)>();
        var flatFields = new List<(uint Name, uint Decl, uint Type, uint Get, uint Set, uint Attrs, uint AttrCount, uint FieldAttrs)>();
        var flatEvents = new List<(uint Name, uint Decl, uint Type, uint Add, uint Remove, uint Raise, uint Attrs, uint AttrCount, uint Flags, uint EventAttrs)>();
        var flatEntries = new List<(uint Mt, uint Ctors, uint Methods, uint Attrs, uint Props, uint CtorCount, uint MethodCount,
            uint AttrCount, uint Described, uint PropCount, uint FieldCount, uint Fields, uint Events, uint EventCount,
            uint InhAttrs, uint InhAttrCount, uint InhKnown)>(kept.Count);

        foreach (var e in kept)
        {
            var mt = enc.PtrIdx(Checked(e.Mt, "method table of " + e.Type));
            if (!enc.TryAddMethodSlice(e.Constructors, out var ctorStart)) return false;
            if (!enc.TryAddMethodSlice(e.Methods, out var methodStart)) return false;
            var ownAttrs = enc.AddAttrs(e.Attributes);

            uint propStart = 0u;
            if (e.Properties.Count > 0)
            {
                propStart = (uint)flatProps.Count + 1u;
                foreach (var p in e.Properties)
                {
                    if (!enc.TryStrOff(p.Name, out var nameOff)
                        || !enc.TryGetOrAddMethod(p.Getter, out var getterIdx)
                        || !enc.TryGetOrAddMethod(p.Setter, out var setterIdx))
                        return false;
                    flatProps.Add((nameOff, enc.PtrIdx(Checked(p.Type, "property type")), getterIdx, setterIdx,
                        enc.AddAttrs(p.Attributes), (uint)AttributeCountValue(p.Attributes), p.Flags));
                }
            }

            uint fieldStart = 0u;
            if (e.Fields.Count > 0)
            {
                fieldStart = (uint)flatFields.Count + 1u;
                foreach (var f in e.Fields)
                {
                    if (!enc.TryStrOff(f.Name, out var nameOff)) return false;
                    flatFields.Add((nameOff, enc.PtrIdx(Checked(f.Declaring, "field declaring type")),
                        enc.PtrIdx(Checked(f.Type, "field type")), enc.PtrIdx(f.Get), enc.PtrIdx(f.Set),
                        enc.AddAttrs(f.Attributes), (uint)AttributeCountValue(f.Attributes), f.FieldAttributes));
                }
            }

            uint eventStart = 0u;
            if (e.Events.Count > 0)
            {
                eventStart = (uint)flatEvents.Count + 1u;
                foreach (var ev in e.Events)
                {
                    if (!enc.TryStrOff(ev.Name, out var nameOff)
                        || !enc.TryGetOrAddMethod(ev.Add, out var addIdx)
                        || !enc.TryGetOrAddMethod(ev.Remove, out var removeIdx)
                        || !enc.TryGetOrAddMethod(ev.Raise, out var raiseIdx))
                        return false;
                    flatEvents.Add((nameOff, enc.PtrIdx(Checked(ev.Declaring, "event declaring type")),
                        enc.PtrIdx(Checked(ev.Type, "event handler type")), addIdx, removeIdx, raiseIdx,
                        enc.AddAttrs(ev.Attributes), (uint)AttributeCountValue(ev.Attributes), ev.Flags, ev.EventAttributes));
                }
            }

            var inhAttrs = enc.AddAttrs(e.InheritedAttributes ?? []);
            flatEntries.Add((
                mt, ctorStart, methodStart, ownAttrs, propStart,
                (uint)e.Constructors.Count, (uint)e.Methods.Count, (uint)AttributeCountValue(e.Attributes),
                e.Described, (uint)e.Properties.Count, (uint)e.Fields.Count, fieldStart,
                eventStart, (uint)e.Events.Count,
                inhAttrs, (uint)(e.InheritedAttributes?.Count ?? 0), e.InheritedAttributes is null ? 0u : 1u));
        }

        var wordCount = (long)flatEntries.Count * 17
            + (long)enc.FlatMethods.Count * 16
            + (long)enc.FlatParams.Count * 6
            + (long)flatProps.Count * 7
            + (long)flatFields.Count * 8
            + (long)flatEvents.Count * 10
            + (long)enc.FlatAttrs.Count * 3;
        var raw = new byte[checked((int)(32 + wordCount * 4 + enc.Names.Length))];
        var pos = 0;

        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEntries.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatMethods.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatParams.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatProps.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatFields.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEvents.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatAttrs.Count);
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

        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Decl);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Ret);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Invoke);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Params);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.ParamCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.MethodAttrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Flags);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Fn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.Id);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.OpenFn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.RetAttrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.RetAttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatMethods, r => r.ImplAttrs);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatParams, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatParams, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatParams, r => r.DefaultValue);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatParams, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatParams, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatParams, r => r.Flags);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.Getter);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.Setter);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatProps, r => r.Flags);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.Decl);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.Get);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.Set);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatFields, r => r.FieldAttrs);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Name);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Decl);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Add);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Remove);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Raise);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Attrs);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.AttrCount);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.Flags);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEvents, r => r.EventAttrs);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatAttrs, r => r.Type);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatAttrs, r => r.Create);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, enc.FlatAttrs, r => r.Data);

        if (enc.Names.Length > 0)
            Buffer.BlockCopy(enc.Names.GetBuffer(), 0, raw, pos, (int)enc.Names.Length);

        var compGlobal = enc.EmitCompressedGlobal("csharpc.reflection", raw);
        Native.LLVMSetInitializer(_reflectionTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, -(long)flatEntries.Count), compGlobal));
        EnableReflectionCompression();
        return true;
    }

    private bool TryEmitCompressedDelegateMethodTable()
    {
        if (_delegateMethods.Count == 0 || _mtNameRegister.IsNull) return false;
        long estimatedBytes = (long)_delegateMethods.Count * 120;
        foreach (var (_, record) in _delegateMethods.Values)
            estimatedBytes += (long)record.Parameters.Count * 40 + (long)record.Attributes.Count * 24;
        if (estimatedBytes <= DelegateMethodCompressThresholdBytes) return false;

        var enc = new ReflectionBlobEncoder(this);
        var flatEntries = new List<(uint Fn, uint Method)>(_delegateMethods.Count);
        foreach (var (fn, record) in _delegateMethods.Values)
        {
            if (!enc.TryGetOrAddMethod(record, out var methodIdx)) return false;
            var fnIdx = enc.PtrIdx(Checked(Module.GetFunction(fn), "delegate function of " + record.Method));
            flatEntries.Add((fnIdx, methodIdx));
        }

        var wordCount = (long)flatEntries.Count * 2
            + (long)enc.FlatMethods.Count * 16
            + (long)enc.FlatParams.Count * 6
            + (long)enc.FlatAttrs.Count * 3;
        var raw = new byte[checked((int)(20 + wordCount * 4 + enc.Names.Length))];
        var pos = 0;

        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEntries.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatMethods.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatParams.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatAttrs.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.Names.Length);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Fn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Method);
        enc.WriteMethodsParamsAttrsNames(raw, ref pos);

        var compGlobal = enc.EmitCompressedGlobal("csharpc.delegatemethods", raw);
        Native.LLVMSetInitializer(_delegateMethodTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, -(long)flatEntries.Count), compGlobal));
        EnableReflectionCompression();
        return true;
    }

    private bool TryEmitCompressedVirtualDelegateMethodTable()
    {
        if (_virtualDelegateMethods.Count == 0 || _mtNameRegister.IsNull) return false;
        long estimatedBytes = (long)_virtualDelegateMethods.Count * 40;
        var uniqueRecords = new HashSet<MethodRecordData>(ReferenceEqualityComparer.Instance);
        foreach (var (_, _, record) in _virtualDelegateMethods.Values)
            if (uniqueRecords.Add(record))
                estimatedBytes += 104 + (long)record.Parameters.Count * 40 + (long)record.Attributes.Count * 24;
        if (estimatedBytes <= DelegateMethodCompressThresholdBytes) return false;

        var enc = new ReflectionBlobEncoder(this);
        var flatEntries = new List<(uint TargetMt, uint Fn, uint Method)>(_virtualDelegateMethods.Count);
        foreach (var (targetMt, fn, record) in _virtualDelegateMethods.Values)
        {
            if (!enc.TryGetOrAddMethod(record, out var methodIdx)) return false;
            var mtIdx = enc.PtrIdx(targetMt);
            var fnIdx = enc.PtrIdx(Checked(Module.GetFunction(fn), "virtual delegate function of " + record.Method));
            flatEntries.Add((mtIdx, fnIdx, methodIdx));
        }

        var wordCount = (long)flatEntries.Count * 3
            + (long)enc.FlatMethods.Count * 16
            + (long)enc.FlatParams.Count * 6
            + (long)enc.FlatAttrs.Count * 3;
        var raw = new byte[checked((int)(20 + wordCount * 4 + enc.Names.Length))];
        var pos = 0;

        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)flatEntries.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatMethods.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatParams.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.FlatAttrs.Count);
        ReflectionBlobEncoder.WriteU32(raw, ref pos, (uint)enc.Names.Length);

        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.TargetMt);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Fn);
        ReflectionBlobEncoder.WriteCol(raw, ref pos, flatEntries, r => r.Method);
        enc.WriteMethodsParamsAttrsNames(raw, ref pos);

        var compGlobal = enc.EmitCompressedGlobal("csharpc.virtualdelegatemethods", raw);
        Native.LLVMSetInitializer(_virtualDelegateMethodTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, -(long)flatEntries.Count), compGlobal));
        EnableReflectionCompression();
        return true;
    }
}
