using System.Security.Cryptography;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// The bitcode of the whole program, shared by the partitions of ParallelCodegen and ParallelOptimize.
/// It stays in the native buffer LLVM wrote it into (a managed copy of a large program's image is
/// another few hundred megabytes on top of the module the partitions are about to parse, and
/// a managed array is limited to 2 GB), and each partition parses it into a context of its own.
/// </summary>
internal sealed unsafe class BitcodeImage : IDisposable
{
    private LLVMMemoryBufferRef _buffer;

    private BitcodeImage(LLVMMemoryBufferRef buffer) => _buffer = buffer;

    public static BitcodeImage Write(LLVMModuleRef module) => new(LLVMWriteBitcodeToMemoryBuffer(module));

    public long Size => (long)LLVMGetBufferSize(_buffer);

    /// <summary>Feeds the raw bitcode bytes directly into <paramref name="hash"/> without allocating a managed copy.</summary>
    public void AppendToHash(IncrementalHash hash)
    {
        var ptr = (byte*)LLVMGetBufferStart(_buffer);
        var remaining = (long)LLVMGetBufferSize(_buffer);
        const int ChunkBytes = 16 << 20;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(remaining, ChunkBytes);
            hash.AppendData(new ReadOnlySpan<byte>(ptr, chunk));
            ptr += chunk;
            remaining -= chunk;
        }
    }

    /// <summary>Parses the whole image into <paramref name="context"/>; <paramref name="what"/> names the step in the error.</summary>
    public LLVMModuleRef Parse(LLVMContextRef context, string what)
    {
        var range = LLVMCreateMemoryBufferWithMemoryRange(LLVMGetBufferStart(_buffer), LLVMGetBufferSize(_buffer), "partition", 0);
        LLVMModuleRef m;
        try
        {
            if (LLVMParseBitcodeInContext2(context, range, out m) != 0)
                throw new InvalidOperationException($"internal compiler error: csharpc could not re-read its own bitcode for {what}");
        }
        finally { LLVMDisposeMemoryBuffer(range); }
        return m;
    }

    /// <summary>
    /// Lazily opens the image into <paramref name="context"/> without parsing function bodies yet.
    /// Partition pruning turns unowned functions into declarations (elim-avail-extern) without ever
    /// deserializing their bitcode blocks; <see cref="MaterializeDefinitions"/> then parses only the
    /// remaining definitions. This <see cref="BitcodeImage"/> must outlive the returned module.
    /// </summary>
    public LLVMModuleRef ParseLazy(LLVMContextRef context, string what)
    {
        var range = LLVMCreateMemoryBufferWithMemoryRange(LLVMGetBufferStart(_buffer), LLVMGetBufferSize(_buffer), "partition", 0);
        // LLVMGetBitcodeModuleInContext2 takes ownership of `range` if and only if it succeeds (returns 0).
        if (LLVMGetBitcodeModuleInContext2(context, range, out var m) != 0)
        {
            LLVMDisposeMemoryBuffer(range);
            throw new InvalidOperationException($"internal compiler error: csharpc could not re-read its own bitcode for {what}");
        }
        return m;
    }

    /// <summary>Materializes every function body still defined in a lazily loaded module.</summary>
    public static void MaterializeDefinitions(LLVMModuleRef m)
    {
        var fpm = LLVMCreateFunctionPassManagerForModule(m);
        try
        {
            LLVMInitializeFunctionPassManager(fpm);
            for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
                if (LLVMIsDeclaration(fn) == 0) LLVMRunFunctionPassManager(fpm, fn);
            LLVMFinalizeFunctionPassManager(fpm);
        }
        finally { LLVMDisposePassManager(fpm); }
    }

    public void Dispose()
    {
        if (_buffer.Handle == 0) return;
        LLVMDisposeMemoryBuffer(_buffer);
        _buffer = default;
    }
}
