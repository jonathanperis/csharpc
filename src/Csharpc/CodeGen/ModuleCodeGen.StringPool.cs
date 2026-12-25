using System.IO.Compression;
using Csharpc.Llvm;

namespace Csharpc.CodeGen;

/// <summary>
/// Chunked RFC 1951 DEFLATE string-literal pool: long literals and cold resource/metadata strings are packed
/// into 16 KiB DEFLATE chunks in <c>.rodata</c> (1 byte/char ASCII or 2 bytes/char UTF-16LE) and materialized
/// lazily into permanent <c>csrt_String</c> objects cached in <c>.bss</c> via lock-free atomics
/// (<c>csrt_str_pool_materialize</c> in <c>src/runtime/csrt.c</c>).
/// Short hot literals remain static <c>.str</c> globals so tiny programs carry neither pool tables nor inflater.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int StringPoolHotMinLength = 24;
    private const int StringPoolColdMinLength = 12;
    /// <summary>Keep cold strings static until enough cold text accumulates (or the pool is already active), so tiny programs don't pull the inflater.</summary>
    private const int StringPoolColdWarmupChars = 1024;
    private const int StringPoolChunkTarget = 16384;
    private const int StringPoolMaxChunks = 65535;

    private readonly Dictionary<string, int> _pooledStringIds = new(StringComparer.Ordinal);
    private readonly List<string> _pooledStrings = [];
    private int _coldStringWarmupChars;
    private LoweredFunction? _strPoolGetter;
    internal LLVMValueRef StringPoolGetterFn => _strPoolGetter is { } g ? g.Fn : default;
    private LLVMValueRef _strPoolGlobal;
    private LLVMValueRef _constantStringsDesc;

    /// <summary>
    /// Emits code to obtain the interned <c>System.String</c> object for <paramref name="value"/>: returns a
    /// static <c>.str</c> global directly for empty/short/already-static strings, or calls the module's lazy
    /// compressed-pool getter (<c>@__csharpc_str</c>) for long or cold strings.
    /// </summary>
    internal LLVMValueRef LoadStringLiteral(IrBuilder b, string value, bool cold = false)
    {
        if (value.Length == 0) return StringLiteral(value);
        if (_strings.TryGetValue(value, out var existing)) return existing;
        if (value.Length < (cold ? StringPoolColdMinLength : StringPoolHotMinLength)) return StringLiteral(value);
        if (cold && _strPoolGetter is null)
        {
            if (_coldStringWarmupChars + value.Length < StringPoolColdWarmupChars)
            {
                _coldStringWarmupChars += value.Length;
                return StringLiteral(value);
            }
        }
        if (!_pooledStringIds.TryGetValue(value, out var id))
        {
            id = _pooledStrings.Count;
            _pooledStrings.Add(value);
            _pooledStringIds[value] = id;
        }
        var getter = EnsureStringPoolGetter();
        return b.Call(getter.Type, getter.Fn, [Llvm.ConstInt(Llvm.I32, id)]);
    }

    private LoweredFunction EnsureStringPoolGetter()
    {
        if (_strPoolGetter is { } existing) return existing;
        var type = Llvm.FunctionType(Llvm.Ptr, Llvm.I32);
        var fn = Module.AddFunction("__csharpc_str", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "nounwind");
        Llvm.AddFunctionAttribute(fn, "noinline");
        Llvm.AddFunctionAttribute(fn, "willreturn");
        Llvm.AddReturnAttribute(fn, "nonnull");
        Llvm.AddReturnAttribute(fn, "noundef");
        _noThrow.Add(fn.Handle);
        var lowered = new LoweredFunction(fn, type);
        _strPoolGetter = lowered;
        return lowered;
    }

    /// <summary>Compresses all pooled strings into 16 KiB DEFLATE chunks and emits the pool tables and getter body.</summary>
    private void FinishStringPool()
    {
        if (_strPoolGetter is not { } getter) return;
        if (Native.LLVMGetFirstUse(getter.Fn) == 0)
        {
            _noThrow.Remove(getter.Fn.Handle);
            Native.LLVMDeleteFunction(getter.Fn);
            _strPoolGetter = null;
            return;
        }

        var chunkRaw = new MemoryStream(StringPoolChunkTarget);
        var compData = new MemoryStream();
        var chunks = new List<(uint CompOffset, uint CompSize, uint UncompSize)>();
        var entries = new (uint Packed, uint Length)[_pooledStrings.Count];
        var overrides = new List<(uint Id, LLVMValueRef Str)>();

        void FlushChunk()
        {
            if (chunkRaw.Length == 0) return;
            var compOffset = (uint)compData.Length;
            using (var deflate = new DeflateStream(compData, CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(chunkRaw.GetBuffer(), 0, (int)chunkRaw.Length);
            var compSize = (uint)compData.Length - compOffset;
            chunks.Add((compOffset, compSize, (uint)chunkRaw.Length));
            chunkRaw.SetLength(0);
        }

        Span<byte> stackBuf = stackalloc byte[256];
        for (var id = 0; id < _pooledStrings.Count; id++)
        {
            var s = _pooledStrings[id];
            // If the same string was also emitted as a static global (e.g. a constant attribute or enum table),
            // preserve ReferenceEquals interning by serving that static global on first lookup.
            if (_strings.TryGetValue(s, out var staticGlobal))
            {
                overrides.Add(((uint)id, staticGlobal));
                continue;
            }
            var isUtf16 = false;
            for (var i = 0; i < s.Length; i++)
                if (s[i] > 0x7F) { isUtf16 = true; break; }
            var byteLen = isUtf16 ? s.Length * 2 : s.Length;
            var dedicated = byteLen > StringPoolChunkTarget;
            if (dedicated) FlushChunk();
            else if (chunkRaw.Length > 0 && (chunkRaw.Length + byteLen > StringPoolChunkTarget || chunkRaw.Length > 0x7FFF))
                FlushChunk();
            if (chunks.Count >= StringPoolMaxChunks)
            {
                overrides.Add(((uint)id, StringLiteral(s)));
                continue;
            }
            var chunkIdx = (uint)chunks.Count;
            var offset = (uint)chunkRaw.Length;
            if (isUtf16)
            {
                chunkRaw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()));
            }
            else if (s.Length <= stackBuf.Length)
            {
                var buf = stackBuf[..s.Length];
                for (var i = 0; i < s.Length; i++) buf[i] = (byte)s[i];
                chunkRaw.Write(buf);
            }
            else
            {
                var buf = new byte[s.Length];
                for (var i = 0; i < s.Length; i++) buf[i] = (byte)s[i];
                chunkRaw.Write(buf);
            }
            entries[id] = ((chunkIdx << 16) | (isUtf16 ? 0x8000u : 0u) | offset, (uint)s.Length);
            if (dedicated) FlushChunk();
        }
        FlushChunk();

        if (compData.Length == 0) compData.WriteByte(0);
        var dataInit = Llvm.ConstBytes(compData.ToArray());
        var dataGlobal = Module.AddGlobal("csharpc.strpool.data", Native.LLVMTypeOf(dataInit), dataInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(dataGlobal, 2);

        LLVMValueRef chunksGlobal;
        if (chunks.Count == 0)
            chunksGlobal = LlvmContext.Null(Llvm.Ptr);
        else
        {
            var chunkType = Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.I32);
            var chunkVals = chunks.Select(c => LlvmContext.ConstNamedStruct(chunkType,
                Llvm.ConstUInt(Llvm.I32, c.CompOffset), Llvm.ConstUInt(Llvm.I32, c.CompSize), Llvm.ConstUInt(Llvm.I32, c.UncompSize))).ToArray();
            var chunksInit = LlvmContext.ConstArray(chunkType, chunkVals);
            chunksGlobal = Module.AddGlobal("csharpc.strpool.chunks", Native.LLVMTypeOf(chunksInit), chunksInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(chunksGlobal, 2);
        }

        var entryType = Llvm.Struct(Llvm.I32, Llvm.I32);
        var entryVals = entries.Select(e => LlvmContext.ConstNamedStruct(entryType,
            Llvm.ConstUInt(Llvm.I32, e.Packed), Llvm.ConstUInt(Llvm.I32, e.Length))).ToArray();
        var entriesInit = LlvmContext.ConstArray(entryType, entryVals);
        var entriesGlobal = Module.AddGlobal("csharpc.strpool.entries", Native.LLVMTypeOf(entriesInit), entriesInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(entriesGlobal, 2);

        LLVMValueRef overridesGlobal;
        if (overrides.Count == 0)
            overridesGlobal = LlvmContext.Null(Llvm.Ptr);
        else
        {
            var overrideType = Llvm.Struct(Llvm.I32, Llvm.Ptr);
            var overrideVals = overrides.Select(o => LlvmContext.ConstNamedStruct(overrideType,
                Llvm.ConstUInt(Llvm.I32, o.Id), o.Str)).ToArray();
            var overridesInit = LlvmContext.ConstArray(overrideType, overrideVals);
            overridesGlobal = Module.AddGlobal("csharpc.strpool.overrides", Native.LLVMTypeOf(overridesInit), overridesInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(overridesGlobal, 2);
        }

        var cacheType = LlvmContext.Array(Llvm.Ptr, (ulong)_pooledStrings.Count);
        var cacheGlobal = Module.AddGlobal("csharpc.strpool.cache", cacheType, LlvmContext.Null(cacheType), constant: false, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(cacheGlobal, (uint)Types.PointerSize);

        LLVMValueRef chunkCacheGlobal;
        if (chunks.Count == 0)
            chunkCacheGlobal = LlvmContext.Null(Llvm.Ptr);
        else
        {
            var chunkCacheType = LlvmContext.Array(Llvm.Ptr, (ulong)chunks.Count);
            chunkCacheGlobal = Module.AddGlobal("csharpc.strpool.chunks_cache", chunkCacheType, LlvmContext.Null(chunkCacheType), constant: false, linkage: LLVMLinkage.Private);
            Native.LLVMSetAlignment(chunkCacheGlobal, (uint)Types.PointerSize);
        }

        var poolInit = Llvm.ConstStruct(
            dataGlobal, chunksGlobal, entriesGlobal, overridesGlobal,
            cacheGlobal, chunkCacheGlobal,
            Llvm.ConstUInt(Llvm.I32, (uint)_pooledStrings.Count),
            Llvm.ConstUInt(Llvm.I32, (uint)chunks.Count),
            Llvm.ConstUInt(Llvm.I32, (uint)overrides.Count));
        var poolGlobal = Module.AddGlobal("csharpc.strpool", Native.LLVMTypeOf(poolInit), poolInit, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(poolGlobal, (uint)Types.PointerSize);
        _strPoolGlobal = poolGlobal;

        var fn = getter.Fn;
        using var b = new IrBuilder(Llvm);
        var entryBb = b.AppendBlock(fn, "entry");
        var slowBb = b.AppendBlock(fn, "slow");
        var doneBb = b.AppendBlock(fn, "done");
        b.PositionAtEnd(entryBb);
        var idParam = fn.Param(0);
        var idx = Types.PointerSize == 8 ? b.Cast(LLVMOpcode.ZExt, idParam, Llvm.I64) : idParam;
        var slot = b.InBoundsGep(Llvm.Ptr, cacheGlobal, [idx], "slot");
        var cached = b.Load(Llvm.Ptr, slot, "str");
        Native.LLVMSetOrdering(cached, LLVMAtomicOrdering.Acquire);
        Native.LLVMSetAlignment(cached, (uint)Types.PointerSize);
        var poolBr = b.CondBr(b.ICmp(LLVMIntPredicate.NE, cached, LlvmContext.Null(Llvm.Ptr)), doneBb, slowBb);
        Native.LLVMSetMetadata(poolBr, ProfMetadataKind, BranchWeightsUnlikely(trueIsCold: false));
        b.PositionAtEnd(slowBb);
        var materialize = Runtime("csrt_str_pool_materialize", Llvm.Ptr, Llvm.Ptr, Llvm.I32);
        var made = b.Call(materialize.Type, materialize.Fn, [poolGlobal, idParam]);
        b.Ret(made);
        b.PositionAtEnd(doneBb);
        b.Ret(cached);
    }

    private LLVMTypeRef ConstantStringsDescType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32);

    /// <summary>
    /// Lazily declares the pay-for-play descriptor listing static <c>.str</c> literals and the
    /// compressed string pool so <c>MemoryMarshal.TryGetString</c> can recover non-GC strings (#1126).
    /// Programs that never call <c>TryGetString</c> emit zero table bytes.
    /// </summary>
    internal LLVMValueRef ConstantStringsDescriptor()
    {
        if (!_constantStringsDesc.IsNull) return _constantStringsDesc;
        _constantStringsDesc = Module.AddGlobal("csharpc.const_strings", ConstantStringsDescType,
            LlvmContext.Null(ConstantStringsDescType), constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(_constantStringsDesc, (uint)Types.PointerSize);
        return _constantStringsDesc;
    }

    private void FinishConstantStringsTable()
    {
        if (_constantStringsDesc.IsNull) return;
        var items = new List<LLVMValueRef>(_strings.Count);
        foreach (var (text, g) in _strings)
        {
            if (text.Length == 0) continue; // csrt_string_empty is checked directly in csrt_find_constant_string.
            Native.LLVMSetUnnamedAddress(g, 0);
            items.Add(g);
        }
        LLVMValueRef staticArrPtr;
        if (items.Count == 0)
        {
            staticArrPtr = LlvmContext.Null(Llvm.Ptr);
        }
        else
        {
            var arrInit = LlvmContext.ConstArray(Llvm.Ptr, [.. items]);
            var arrGlobal = Module.AddGlobal("csharpc.const_strings.items", Native.LLVMTypeOf(arrInit), arrInit,
                constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetAlignment(arrGlobal, (uint)Types.PointerSize);
            staticArrPtr = arrGlobal;
        }
        var poolPtr = _strPoolGlobal.IsNull ? LlvmContext.Null(Llvm.Ptr) : _strPoolGlobal;
        var descInit = LlvmContext.ConstNamedStruct(ConstantStringsDescType,
            staticArrPtr, poolPtr, Llvm.ConstUInt(Llvm.I32, (uint)items.Count));
        Native.LLVMSetInitializer(_constantStringsDesc, descInit);
    }
}
