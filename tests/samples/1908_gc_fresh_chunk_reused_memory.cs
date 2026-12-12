#:property AllowUnsafeBlocks=true
// A heap chunk the collector takes from memory the program freed before must read as zero. On WASI the
// chunks come from wasi-libc's allocator, which hands back the bytes of a freed native buffer as they were;
// slots of the chunk's first bitmap word are claimed (counted as allocated) before they are handed out, so a
// conservative root pointing at one made marking read the stale bytes as a method table, and the collector
// trapped (out-of-bounds access). The root here is a static field, which the collector scans conservatively.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe static class Program
{
    static nint s_probe;

    static int Main()
    {
        const int Size = 4 << 20;
        byte* block = (byte*)NativeMemory.Alloc(Size);
        new Span<byte>(block, Size).Fill(0xC0);
        // Reading the whole block keeps the fill: stores right before a free are otherwise dead.
        long sum = 0;
        for (int i = 0; i < Size; i += 64) sum += block[i];
        Console.WriteLine(sum);
        NativeMemory.Free(block);

        // A size class nothing else uses yet: its first object starts a fresh chunk.
        var keep = new List<byte[]>();
        nint previous = 0;
        for (int i = 0; i < 4; i++)
        {
            var o = new byte[1500];
            keep.Add(o);
            nint p = (nint)Unsafe.AsPointer(ref o[0]);
            // The slot after the last object: claimed with the others, not handed out.
            if (previous != 0 && p > previous && p - previous < 2048) s_probe = p + (p - previous);
            previous = p;
        }
        GC.Collect();
        s_probe = 0;
        Console.WriteLine(keep.Count + " " + keep[3].Length);
        return 0;
    }
}
