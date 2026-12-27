using System.IO.Compression;
using System.Text;
using Csharpc.Llvm;

namespace Csharpc.CodeGen;

/// <summary>
/// Chunked RFC 1951 DEFLATE UTF-8 pool for <c>csrt_MethodTable.name</c>: type names (&gt;= 12 chars)
/// are encoded as integer pool indices (<c>CSRT_MT_COMPRESSED_NAME</c> in <c>mt-&gt;flags</c>, zero link-time
/// relocations) and packed into 16 KiB DEFLATE chunks in <c>.rodata</c>. Short names and small binaries
/// below <see cref="MtNameWarmupBytes"/> stay direct C-strings so tiny binaries carry neither pool tables nor inflater.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int MtNameMinLength = 12;
    private const int MtNameWarmupBytes = 4096;
    private const int MtNameChunkTarget = 16384;
    private const int MtNameMaxChunks = 131071;
    private const uint CsrtMtCompressedName = 1u << 20;

    private readonly Dictionary<string, int> _mtNameIds = new(StringComparer.Ordinal);
    private readonly List<string> _mtNames = [];
    private int _mtNameWarmupBytes;
    private LLVMValueRef _mtNameRegister;
    private bool _threadAllocTrackingEnabled;
    private bool _threadAllocTrackingEmitted;

    internal void EnableThreadAllocTracking()
    {
        _threadAllocTrackingEnabled = true;
        if (_threadAllocTrackingEmitted || _mtNameRegister.IsNull) return;
        _threadAllocTrackingEmitted = true;
        using var rb = new IrBuilder(Llvm);
        rb.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_mtNameRegister)));
        var enable = Runtime("csrt_gc_enable_thread_alloc_tracking", Llvm.Void);
        rb.Call(enable.Type, enable.Fn, []);
    }

    /// <summary>
    /// Returns the <c>(nameField, flagBit)</c> pair for a <c>csrt_MethodTable</c>: a plain C-string for short names,
    /// already-emitted C-strings, or small binaries below <see cref="MtNameWarmupBytes"/> (so tiny binaries never pull
    /// in the pool or inflater), or a relocation-free integer index paired with <c>CSRT_MT_COMPRESSED_NAME</c>.
    /// When <paramref name="preferRelroFree"/> is true and the pool is already active, even short or already-emitted
    /// names are pooled so pointer-free metadata MethodTables stay in <c>.rodata</c> with zero relocations.
    /// </summary>
    internal (LLVMValueRef Name, uint Flag) MtNameField(string name, bool preferRelroFree = false)
    {
        if (_mtNames.Count >= 1_000_000)
            return (CString(name), 0u);
        if (preferRelroFree)
        {
            if (_mtNameWarmupBytes < MtNameWarmupBytes)
            {
                if (name.Length >= MtNameMinLength && !_globals.ContainsKey("c:" + name))
                    _mtNameWarmupBytes += name.Length + 1;
                return (CString(name), 0u);
            }
        }
        else
        {
            if (name.Length < MtNameMinLength)
                return (CString(name), 0u);
            if (_globals.TryGetValue("c:" + name, out var existing))
                return (existing, 0u);
            if (_mtNameWarmupBytes < MtNameWarmupBytes)
            {
                _mtNameWarmupBytes += name.Length + 1;
                return (CString(name), 0u);
            }
        }
        if (!_mtNameIds.TryGetValue(name, out var id))
        {
            id = _mtNames.Count;
            _mtNames.Add(name);
            _mtNameIds[name] = id;
        }
        return (Native.LLVMConstIntToPtr(Llvm.ConstUInt(Types.NativeInt, (ulong)id), Llvm.Ptr), CsrtMtCompressedName);
    }

    /// <summary>Compresses all pooled <c>MethodTable.name</c> entries into 16 KiB DEFLATE chunks and registers the pool at startup.</summary>
    private void FinishMtNames()
    {
        if (_mtNames.Count == 0) return;
        if (_mtNameRegister.IsNull)
        {
            if (Errors.Count > 0) return;
            throw new InvalidOperationException("MethodTable name pool emitted without a native runtime initializer.");
        }

        var chunkRaw = new MemoryStream(MtNameChunkTarget);
        var compData = new MemoryStream();
        var chunks = new List<(uint CompOffset, uint CompSize, uint UncompSize)>();
        var entries = new uint[_mtNames.Count];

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
        for (var id = 0; id < _mtNames.Count; id++)
        {
            var text = _mtNames[id];
            var utf8Len = Encoding.UTF8.GetByteCount(text);
            var byteLen = utf8Len + 1;
            var dedicated = byteLen > MtNameChunkTarget;
            if (dedicated) FlushChunk();
            else if (chunkRaw.Length > 0 && (chunkRaw.Length + byteLen > MtNameChunkTarget || chunkRaw.Length > 0x7FFF))
                FlushChunk();
            if (chunks.Count >= MtNameMaxChunks)
                throw new InvalidOperationException("MethodTable name pool exceeded maximum chunk count.");
            var chunkIdx = (uint)chunks.Count;
            var offset = (uint)chunkRaw.Length;
            if (utf8Len <= stackBuf.Length)
            {
                var buf = stackBuf[..utf8Len];
                Encoding.UTF8.GetBytes(text.AsSpan(), buf);
                chunkRaw.Write(buf);
            }
            else
            {
                var utf8 = Encoding.UTF8.GetBytes(text);
                chunkRaw.Write(utf8, 0, utf8.Length);
            }
            chunkRaw.WriteByte(0);
            entries[id] = (chunkIdx << 15) | offset;
            if (dedicated) FlushChunk();
        }
        FlushChunk();

        if (compData.Length == 0) compData.WriteByte(0);
        var dataInit = Llvm.ConstBytes(compData.ToArray());
        var dataGlobal = Module.AddGlobal("csharpc.mtnames.data", Native.LLVMTypeOf(dataInit), dataInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(dataGlobal, 2);

        var chunkType = Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.I32);
        var chunkVals = chunks.Select(c => LlvmContext.ConstNamedStruct(chunkType,
            Llvm.ConstUInt(Llvm.I32, c.CompOffset), Llvm.ConstUInt(Llvm.I32, c.CompSize), Llvm.ConstUInt(Llvm.I32, c.UncompSize))).ToArray();
        var chunksInit = LlvmContext.ConstArray(chunkType, chunkVals);
        var chunksGlobal = Module.AddGlobal("csharpc.mtnames.chunks", Native.LLVMTypeOf(chunksInit), chunksInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(chunksGlobal, 2);

        var entriesInit = LlvmContext.ConstArray(Llvm.I32, [.. entries.Select(e => Llvm.ConstUInt(Llvm.I32, e))]);
        var entriesGlobal = Module.AddGlobal("csharpc.mtnames.entries", Native.LLVMTypeOf(entriesInit), entriesInit, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(entriesGlobal, 2);

        var chunkCacheType = LlvmContext.Array(Llvm.Ptr, (ulong)chunks.Count);
        var chunkCacheGlobal = Module.AddGlobal("csharpc.mtnames.chunks_cache", chunkCacheType, LlvmContext.Null(chunkCacheType), constant: false, linkage: LLVMLinkage.Private);
        Native.LLVMSetAlignment(chunkCacheGlobal, (uint)Types.PointerSize);

        var poolInit = Llvm.ConstStruct(
            dataGlobal, chunksGlobal, entriesGlobal, chunkCacheGlobal,
            Llvm.ConstUInt(Llvm.I32, (uint)_mtNames.Count),
            Llvm.ConstUInt(Llvm.I32, (uint)chunks.Count));
        var poolGlobal = Module.AddGlobal("csharpc.mtnames", Native.LLVMTypeOf(poolInit), poolInit, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(poolGlobal, (uint)Types.PointerSize);

        using var b = new IrBuilder(Llvm);
        b.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_mtNameRegister)));
        var register = Runtime("csrt_mt_name_init", Llvm.Void, Llvm.Ptr);
        b.Call(register.Type, register.Fn, [poolGlobal]);
    }
}
