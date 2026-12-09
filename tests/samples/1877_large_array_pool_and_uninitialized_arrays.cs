// Large (> 1 Mi elements) ArrayPool<T>.Shared per-thread weak reuse, GC.AllocateUninitializedArray<T>
// (no-clear for reference-free primitives, zeroed for references/reference-containing structs), and
// Span<T>.ToArray() for primitive and reference types across repeated large allocations.
using System;
using System.Buffers;
using System.Runtime.InteropServices;

struct RefHolder
{
    public int Tag;
    public string? Text;
}

enum SmallTag : byte { Zero = 0, One = 1, Two = 2 }

static class Program
{
    static void Main()
    {
        // 1. ArrayPool<byte>.Shared over 1 Mi elements (bucket 17: 2 MiB)
        var pool = ArrayPool<byte>.Shared;
        byte[] a = pool.Rent(1_048_592);
        a[0] = 0x5A;
        a[1_048_591] = 0xA5;
        a[^1] = 0x7E;
        Console.WriteLine($"large rent len={a.Length}");
        pool.Return(a);

        byte[] b = pool.Rent(1_048_592);
        Console.WriteLine($"large reuse same={ReferenceEquals(a, b)} head={b[0]:X2} mid={b[1_048_591]:X2} tail={b[^1]:X2}");
        pool.Return(b, clearArray: true);

        byte[] c = pool.Rent(1_048_592);
        Console.WriteLine($"cleared reuse same={ReferenceEquals(b, c)} head={c[0]} mid={c[1_048_591]} tail={c[^1]}");
        pool.Return(c, clearArray: true);

        try
        {
            pool.Return(new byte[1_048_592]);
            Console.WriteLine("wrong length accepted");
        }
        catch (ArgumentException)
        {
            Console.WriteLine("wrong length threw ArgumentException");
        }

        // Small bucket and zero-length remain unchanged.
        byte[] s = pool.Rent(1000);
        s[0] = 33;
        pool.Return(s);
        byte[] s2 = pool.Rent(900);
        Console.WriteLine($"small reuse={ReferenceEquals(s, s2)} len={s2.Length} val={s2[0]} zero={pool.Rent(0).Length}");
        pool.Return(s2, clearArray: true);

        // 2. GC.AllocateUninitializedArray<T>
        byte[] uSmall = GC.AllocateUninitializedArray<byte>(64);
        uSmall.AsSpan().Fill(11);
        byte[] uLarge = GC.AllocateUninitializedArray<byte>(1_048_592, pinned: true);
        for (int i = 0; i < uLarge.Length; i++) uLarge[i] = (byte)(i * 17 + 3);
        Console.WriteLine($"uninit byte type={uLarge.GetType() == typeof(byte[])} len={uLarge.Length} small={uSmall[0]}+{uSmall[63]} sample={uLarge[0]},{uLarge[^1]}");

        var uEnum = GC.AllocateUninitializedArray<SmallTag>(16);
        uEnum[0] = SmallTag.One;
        uEnum[15] = SmallTag.Two;
        Console.WriteLine($"uninit enum type={uEnum.GetType() == typeof(SmallTag[])} vals={uEnum[0]},{uEnum[15]}");

        string[] uRefs = GC.AllocateUninitializedArray<string>(16);
        bool allStringsNull = true;
        for (int i = 0; i < uRefs.Length; i++) allStringsNull &= uRefs[i] is null;
        RefHolder[] uStructs = GC.AllocateUninitializedArray<RefHolder>(8);
        bool allFieldsZeroed = true;
        for (int i = 0; i < uStructs.Length; i++) allFieldsZeroed &= uStructs[i].Tag == 0 && uStructs[i].Text is null;
        Console.WriteLine($"uninit refs zeroed={allStringsNull} structs zeroed={allFieldsZeroed}");

        // 3. Span<T>.ToArray() / ReadOnlySpan<T>.ToArray()
        byte[] copiedLarge = new ReadOnlySpan<byte>(uLarge).ToArray();
        ReadOnlySpan<byte> slice = uLarge.AsSpan(17, 131_100);
        byte[] copiedSlice = slice.ToArray();
        byte[] copiedEmpty = ReadOnlySpan<byte>.Empty.ToArray();
        Span<string> strSpan = new[] { "alpha", "beta" };
        string[] copiedStrings = strSpan.ToArray();
        Console.WriteLine($"toArray large={copiedLarge.Length}:{copiedLarge.GetType() == typeof(byte[])}:{copiedLarge[0]},{copiedLarge[^1]} slice={copiedSlice.Length}:{copiedSlice[0]},{copiedSlice[^1]} empty={copiedEmpty.Length} strs={copiedStrings[0]},{copiedStrings[1]}:{copiedStrings.GetType() == typeof(string[])}");

        // 4. Churn large pooled + uninitialized + ToArray allocations across collections.
        long checksum = 0;
        for (int round = 0; round < 40; round++)
        {
            byte[] rented = pool.Rent(1_048_592);
            Span<byte> work = rented.AsSpan(0, 1_048_592);
            work[0] = (byte)(round + 1);
            work[524_288] = (byte)(round * 3 + 7);
            work[^1] = (byte)(round * 5 + 11);
            byte[] outArr = ((ReadOnlySpan<byte>)work).ToArray();
            byte[] extra = GC.AllocateUninitializedArray<byte>(262_160);
            extra[0] = outArr[0];
            extra[^1] = outArr[^1];
            if (MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)outArr.AsMemory(10, 100), out ArraySegment<byte> seg) && ReferenceEquals(seg.Array, outArr))
                checksum += seg.Count;
            checksum += outArr[0] + outArr[524_288] + outArr[^1] + extra[0] + extra[^1];
            work.Clear();
            pool.Return(rented);
            if (round % 12 == 11) GC.Collect();
        }
        Console.WriteLine($"churn checksum={checksum}");
    }
}
