using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Csharpc.Llvm;

namespace Csharpc.CodeGen;

/// <summary>
/// Compresses large <c>csrt_ReflectionTable</c> payloads into a deduplicated pointer pool plus a single
/// RFC 1951 DEFLATE-compressed blob of column-major <c>uint32_t</c> record arrays and NUL-terminated UTF-8
/// member/parameter names, lazily inflated once in <c>src/runtime/type.c</c>.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int ReflectionCompressThresholdBytes = 8192;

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

        var nullHandle = LlvmContext.Null(Llvm.Ptr).Handle;
        var ptrs = new List<LLVMValueRef>();
        var ptrIndex = new Dictionary<nint, uint>();
        uint PtrIdx(LLVMValueRef v)
        {
            if (v.IsNull || v.Handle == nullHandle) return 0u;
            if (ptrIndex.TryGetValue(v.Handle, out var idx)) return idx;
            ptrs.Add(v);
            return ptrIndex[v.Handle] = (uint)ptrs.Count; // 1-based; 0 is NULL
        }

        var names = new MemoryStream();
        var nameOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        bool TryStrOff(LLVMValueRef v, out uint off)
        {
            if (v.IsNull || v.Handle == nullHandle) { off = 0u; return true; }
            if (!_cStringText.TryGetValue(v.Handle, out var text)) { off = 0u; return false; }
            if (nameOffsets.TryGetValue(text, out off)) return true;
            var utf8 = Encoding.UTF8.GetBytes(text);
            off = checked((uint)names.Length + 1u); // 1-based; 0 is NULL
            names.Write(utf8, 0, utf8.Length);
            names.WriteByte(0);
            nameOffsets[text] = off;
            return true;
        }

        var flatAttrs = new List<(uint Type, uint Create, uint Data)>();
        var attrSlices = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint AddAttrs(List<AttributeRecordData> list)
        {
            if (list.Count == 0) return 0u;
            var key = new StringBuilder(list.Count * 24);
            var rows = new (uint Type, uint Create, uint Data)[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var a = list[i];
                var t = PtrIdx(Checked(a.Type, "attribute type"));
                var c = PtrIdx(Checked(a.Create, "attribute factory"));
                var d = _attributeDataUsed ? PtrIdx(Checked(a.Data, "attribute data")) : 0u;
                rows[i] = (t, c, d);
                key.Append(t).Append(',').Append(c).Append(',').Append(d).Append(';');
            }
            var k = key.ToString();
            if (attrSlices.TryGetValue(k, out var existing)) return existing;
            var start = (uint)flatAttrs.Count + 1u;
            flatAttrs.AddRange(rows);
            return attrSlices[k] = start;
        }

        var flatParams = new List<(uint Name, uint Type, uint DefaultValue, uint Attrs, uint AttrCount, uint Flags)>();
        var paramSlices = new Dictionary<string, uint>(StringComparer.Ordinal);
        bool TryAddParams(List<ParameterRecordData> list, out uint start)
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
            if (paramSlices.TryGetValue(k, out start)) return true;
            start = (uint)flatParams.Count + 1u;
            flatParams.AddRange(rows);
            paramSlices[k] = start;
            return true;
        }

        var flatMethods = new List<(uint Name, uint Decl, uint Ret, uint Invoke, uint Params, uint Attrs, uint ParamCount,
            uint AttrCount, uint MethodAttrs, uint Flags, uint Fn, uint Id, uint OpenFn, uint RetAttrs, uint RetAttrCount, uint ImplAttrs)>();
        var methodIndexByObj = new Dictionary<MethodRecordData, uint>(ReferenceEqualityComparer.Instance);

        bool TryEncodeMethod(MethodRecordData m, out (uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint, uint) row)
        {
            foreach (var (value, what) in new[] { (m.Name, "name"), (m.Declaring, "declaring type"), (m.ReturnType, "return type"), (m.Invoke, "invoker") })
                if (value.IsNull) throw new InvalidOperationException($"reflection record of '{m.Method}' has no {what}");
            foreach (var p in m.Parameters)
                if (p.Name.IsNull || p.Type.IsNull || p.DefaultValue.IsNull) throw new InvalidOperationException($"reflection record of '{m.Method}' has an incomplete parameter");
            if (!TryStrOff(m.Name, out var nameOff) || !TryAddParams(m.Parameters, out var paramStart))
            {
                row = default;
                return false;
            }
            MarkAddressSignificant(m.Function);
            MarkAddressSignificant(m.OpenFunction);
            row = (
                nameOff,
                PtrIdx(m.Declaring),
                PtrIdx(m.ReturnType),
                PtrIdx(m.Invoke),
                paramStart,
                AddAttrs(m.Attributes),
                (uint)m.Parameters.Count,
                (uint)AttributeCountValue(m.Attributes),
                m.MethodAttributes,
                m.Flags,
                PtrIdx(m.Function),
                PtrIdx(MemberIdentity(m.Method)),
                PtrIdx(m.OpenFunction),
                AddAttrs(m.ReturnAttributes),
                (uint)AttributeCountValue(m.ReturnAttributes),
                (uint)m.Method.OriginalDefinition.MethodImplementationFlags);
            return true;
        }

        bool TryAddMethodSlice(List<MethodRecordData> list, out uint start)
        {
            if (list.Count == 0) { start = 0u; return true; }
            start = (uint)flatMethods.Count + 1u;
            for (var i = 0; i < list.Count; i++)
            {
                var m = list[i];
                if (!TryEncodeMethod(m, out var row)) return false;
                var idx = (uint)flatMethods.Count + 1u;
                flatMethods.Add(row);
                methodIndexByObj.TryAdd(m, idx);
            }
            return true;
        }

        bool TryGetOrAddAccessor(MethodRecordData? m, out uint idx)
        {
            if (m is null) { idx = 0u; return true; }
            if (methodIndexByObj.TryGetValue(m, out idx)) return true;
            if (!TryEncodeMethod(m, out var row)) { idx = 0u; return false; }
            idx = (uint)flatMethods.Count + 1u;
            flatMethods.Add(row);
            methodIndexByObj[m] = idx;
            return true;
        }

        var flatProps = new List<(uint Name, uint Type, uint Getter, uint Setter, uint Attrs, uint AttrCount, uint Flags)>();
        var flatFields = new List<(uint Name, uint Decl, uint Type, uint Get, uint Set, uint Attrs, uint AttrCount, uint FieldAttrs)>();
        var flatEvents = new List<(uint Name, uint Decl, uint Type, uint Add, uint Remove, uint Raise, uint Attrs, uint AttrCount, uint Flags, uint EventAttrs)>();
        var flatEntries = new List<(uint Mt, uint Ctors, uint Methods, uint Attrs, uint Props, uint CtorCount, uint MethodCount,
            uint AttrCount, uint Described, uint PropCount, uint FieldCount, uint Fields, uint Events, uint EventCount,
            uint InhAttrs, uint InhAttrCount, uint InhKnown)>(kept.Count);

        foreach (var e in kept)
        {
            var mt = PtrIdx(Checked(e.Mt, "method table of " + e.Type));
            if (!TryAddMethodSlice(e.Constructors, out var ctorStart)) return false;
            if (!TryAddMethodSlice(e.Methods, out var methodStart)) return false;
            var ownAttrs = AddAttrs(e.Attributes);

            uint propStart = 0u;
            if (e.Properties.Count > 0)
            {
                propStart = (uint)flatProps.Count + 1u;
                foreach (var p in e.Properties)
                {
                    if (!TryStrOff(p.Name, out var nameOff)
                        || !TryGetOrAddAccessor(p.Getter, out var getterIdx)
                        || !TryGetOrAddAccessor(p.Setter, out var setterIdx))
                        return false;
                    flatProps.Add((nameOff, PtrIdx(Checked(p.Type, "property type")), getterIdx, setterIdx,
                        AddAttrs(p.Attributes), (uint)AttributeCountValue(p.Attributes), p.Flags));
                }
            }

            uint fieldStart = 0u;
            if (e.Fields.Count > 0)
            {
                fieldStart = (uint)flatFields.Count + 1u;
                foreach (var f in e.Fields)
                {
                    if (!TryStrOff(f.Name, out var nameOff)) return false;
                    flatFields.Add((nameOff, PtrIdx(Checked(f.Declaring, "field declaring type")),
                        PtrIdx(Checked(f.Type, "field type")), PtrIdx(f.Get), PtrIdx(f.Set),
                        AddAttrs(f.Attributes), (uint)AttributeCountValue(f.Attributes), f.FieldAttributes));
                }
            }

            uint eventStart = 0u;
            if (e.Events.Count > 0)
            {
                eventStart = (uint)flatEvents.Count + 1u;
                foreach (var ev in e.Events)
                {
                    if (!TryStrOff(ev.Name, out var nameOff)
                        || !TryGetOrAddAccessor(ev.Add, out var addIdx)
                        || !TryGetOrAddAccessor(ev.Remove, out var removeIdx)
                        || !TryGetOrAddAccessor(ev.Raise, out var raiseIdx))
                        return false;
                    flatEvents.Add((nameOff, PtrIdx(Checked(ev.Declaring, "event declaring type")),
                        PtrIdx(Checked(ev.Type, "event handler type")), addIdx, removeIdx, raiseIdx,
                        AddAttrs(ev.Attributes), (uint)AttributeCountValue(ev.Attributes), ev.Flags, ev.EventAttributes));
                }
            }

            var inhAttrs = AddAttrs(e.InheritedAttributes ?? []);
            flatEntries.Add((
                mt, ctorStart, methodStart, ownAttrs, propStart,
                (uint)e.Constructors.Count, (uint)e.Methods.Count, (uint)AttributeCountValue(e.Attributes),
                e.Described, (uint)e.Properties.Count, (uint)e.Fields.Count, fieldStart,
                eventStart, (uint)e.Events.Count,
                inhAttrs, (uint)(e.InheritedAttributes?.Count ?? 0), e.InheritedAttributes is null ? 0u : 1u));
        }

        var wordCount = (long)flatEntries.Count * 17
            + (long)flatMethods.Count * 16
            + (long)flatParams.Count * 6
            + (long)flatProps.Count * 7
            + (long)flatFields.Count * 8
            + (long)flatEvents.Count * 10
            + (long)flatAttrs.Count * 3;
        var rawSize = checked((int)(32 + wordCount * 4 + names.Length));
        var raw = new byte[rawSize];
        var pos = 0;

        void WriteU32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(pos, 4), v); pos += 4; }
        WriteU32((uint)flatEntries.Count);
        WriteU32((uint)flatMethods.Count);
        WriteU32((uint)flatParams.Count);
        WriteU32((uint)flatProps.Count);
        WriteU32((uint)flatFields.Count);
        WriteU32((uint)flatEvents.Count);
        WriteU32((uint)flatAttrs.Count);
        WriteU32((uint)names.Length);

        void WriteCol<T>(List<T> list, Func<T, uint> sel) { foreach (var item in list) WriteU32(sel(item)); }

        WriteCol(flatEntries, r => r.Mt);
        WriteCol(flatEntries, r => r.Ctors);
        WriteCol(flatEntries, r => r.Methods);
        WriteCol(flatEntries, r => r.Attrs);
        WriteCol(flatEntries, r => r.Props);
        WriteCol(flatEntries, r => r.CtorCount);
        WriteCol(flatEntries, r => r.MethodCount);
        WriteCol(flatEntries, r => r.AttrCount);
        WriteCol(flatEntries, r => r.Described);
        WriteCol(flatEntries, r => r.PropCount);
        WriteCol(flatEntries, r => r.FieldCount);
        WriteCol(flatEntries, r => r.Fields);
        WriteCol(flatEntries, r => r.Events);
        WriteCol(flatEntries, r => r.EventCount);
        WriteCol(flatEntries, r => r.InhAttrs);
        WriteCol(flatEntries, r => r.InhAttrCount);
        WriteCol(flatEntries, r => r.InhKnown);

        WriteCol(flatMethods, r => r.Name);
        WriteCol(flatMethods, r => r.Decl);
        WriteCol(flatMethods, r => r.Ret);
        WriteCol(flatMethods, r => r.Invoke);
        WriteCol(flatMethods, r => r.Params);
        WriteCol(flatMethods, r => r.Attrs);
        WriteCol(flatMethods, r => r.ParamCount);
        WriteCol(flatMethods, r => r.AttrCount);
        WriteCol(flatMethods, r => r.MethodAttrs);
        WriteCol(flatMethods, r => r.Flags);
        WriteCol(flatMethods, r => r.Fn);
        WriteCol(flatMethods, r => r.Id);
        WriteCol(flatMethods, r => r.OpenFn);
        WriteCol(flatMethods, r => r.RetAttrs);
        WriteCol(flatMethods, r => r.RetAttrCount);
        WriteCol(flatMethods, r => r.ImplAttrs);

        WriteCol(flatParams, r => r.Name);
        WriteCol(flatParams, r => r.Type);
        WriteCol(flatParams, r => r.DefaultValue);
        WriteCol(flatParams, r => r.Attrs);
        WriteCol(flatParams, r => r.AttrCount);
        WriteCol(flatParams, r => r.Flags);

        WriteCol(flatProps, r => r.Name);
        WriteCol(flatProps, r => r.Type);
        WriteCol(flatProps, r => r.Getter);
        WriteCol(flatProps, r => r.Setter);
        WriteCol(flatProps, r => r.Attrs);
        WriteCol(flatProps, r => r.AttrCount);
        WriteCol(flatProps, r => r.Flags);

        WriteCol(flatFields, r => r.Name);
        WriteCol(flatFields, r => r.Decl);
        WriteCol(flatFields, r => r.Type);
        WriteCol(flatFields, r => r.Get);
        WriteCol(flatFields, r => r.Set);
        WriteCol(flatFields, r => r.Attrs);
        WriteCol(flatFields, r => r.AttrCount);
        WriteCol(flatFields, r => r.FieldAttrs);

        WriteCol(flatEvents, r => r.Name);
        WriteCol(flatEvents, r => r.Decl);
        WriteCol(flatEvents, r => r.Type);
        WriteCol(flatEvents, r => r.Add);
        WriteCol(flatEvents, r => r.Remove);
        WriteCol(flatEvents, r => r.Raise);
        WriteCol(flatEvents, r => r.Attrs);
        WriteCol(flatEvents, r => r.AttrCount);
        WriteCol(flatEvents, r => r.Flags);
        WriteCol(flatEvents, r => r.EventAttrs);

        WriteCol(flatAttrs, r => r.Type);
        WriteCol(flatAttrs, r => r.Create);
        WriteCol(flatAttrs, r => r.Data);

        if (names.Length > 0)
            Buffer.BlockCopy(names.GetBuffer(), 0, raw, pos, (int)names.Length);

        var compressed = new MemoryStream();
        using (var deflate = new DeflateStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(raw, 0, raw.Length);

        var ptrsGlobal = ConstTable("csharpc.reflection.ptrs", Llvm.Ptr, ptrs);
        var blobInit = Llvm.ConstBytes(compressed.ToArray());
        var blobGlobal = Module.AddGlobal("csharpc.reflection.blob", Native.LLVMTypeOf(blobInit), blobInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(blobGlobal, 2);

        var compInit = Llvm.ConstStruct(
            ptrsGlobal,
            blobGlobal,
            Llvm.ConstUInt(Llvm.I32, checked((uint)compressed.Length)),
            Llvm.ConstUInt(Llvm.I32, checked((uint)raw.Length)),
            Llvm.ConstUInt(Llvm.I32, checked((uint)ptrs.Count)),
            Llvm.ConstUInt(Llvm.I32, 0u));
        var compGlobal = Module.AddGlobal("csharpc.reflection.compressed", Native.LLVMTypeOf(compInit), compInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(compGlobal, 2);

        Native.LLVMSetInitializer(_reflectionTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, -(long)flatEntries.Count), compGlobal));

        using var rb = new IrBuilder(Llvm);
        rb.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_mtNameRegister)));
        var enable = Runtime("csrt_reflection_enable_compression", Llvm.Void);
        rb.Call(enable.Type, enable.Fn, []);
        return true;
    }
}
