#:property AllowUnsafeBlocks=true
// UnmanagedMemoryStream's reads and writes copy with CoreLib's SpanHelpers.Memmove, which hands copies above a threshold (a few KiB) to
// the C library's memmove through a runtime QCall (SpanHelpers.memmove). csharpc compiled that QCall as a stub, so a large read or
// write aborted with "the runtime entry point 'memmove' is not supported by csharpc yet".
using System;
using System.IO;
using System.Runtime.InteropServices;

unsafe
{
    const int Size = 100_000;
    byte* native = (byte*)NativeMemory.Alloc(Size);
    for (int i = 0; i < Size; i++) native[i] = (byte)(i * 7);

    using (var stream = new UnmanagedMemoryStream(native, Size, Size, FileAccess.ReadWrite))
    {
        var buffer = new byte[Size];
        Console.WriteLine(stream.Read(buffer, 0, Size) + " " + buffer[0] + " " + buffer[12_345] + " " + buffer[Size - 1]);

        // Overlapping ranges of one block: memmove's semantics, not memcpy's.
        stream.Position = 1;
        stream.Write(new ReadOnlySpan<byte>(native, Size - 1));
        Console.WriteLine(stream.Position + " " + native[0] + " " + native[1] + " " + native[12_346] + " " + native[Size - 1]);

        for (int i = 0; i < buffer.Length; i++) buffer[i] = (byte)(255 - buffer[i]);
        stream.Position = 0;
        stream.Write(buffer, 0, Size);
        long sum = 0;
        for (int i = 0; i < Size; i++) sum += native[i];
        Console.WriteLine(stream.Length + " " + sum);

        // Small copies stay below the threshold.
        stream.Position = 10;
        var small = new byte[16];
        Console.WriteLine(stream.Read(small, 0, small.Length) + " " + small[0] + " " + small[15]);
    }
    NativeMemory.Free(native);
}
