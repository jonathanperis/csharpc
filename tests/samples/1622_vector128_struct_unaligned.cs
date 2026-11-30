// A user struct holding Vector128<float> fields, read, written and copied whole at addresses that are 4- but not 16-byte aligned: through
// Unsafe.As on a byte array element, a span over the same bytes (MemoryMarshal.CreateSpan), and a stackalloc'd buffer. .NET accesses vectors unaligned;
// csharpc loaded and stored such a struct as 16-byte aligned (an aligned MOVAPS at -O0: a crash).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

struct Pair
{
    public Vector128<float> A;
    public Vector128<float> B;
    public float Tag;
}

static class Program
{
    static string S(Vector128<float> v) => $"<{v[0]} {v[1]} {v[2]} {v[3]}>";
    static string S(in Pair p) => $"{S(p.A)} {S(p.B)} {p.Tag}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Pair Twice(Pair p) => new Pair { A = p.A + p.A, B = p.B * 2, Tag = p.Tag * 2 };

    static void Main()
    {
        var bytes = new byte[4 + 3 * Unsafe.SizeOf<Pair>() + 16];
        for (int offset = 4; offset <= 12; offset += 4)
        {
            ref Pair p = ref Unsafe.As<byte, Pair>(ref bytes[offset]);
            p = new Pair { A = Vector128.Create(1f, 2, 3, 4), B = Vector128.Create(0.5f), Tag = offset };
            p.B = p.B + p.A;
            Pair copy = p;
            p = Twice(copy);
            Console.WriteLine(offset + ": " + S(p) + " | " + S(copy));
        }

        Span<Pair> pairs = MemoryMarshal.CreateSpan(ref Unsafe.As<byte, Pair>(ref bytes[4]), 3);
        pairs[1] = pairs[0];
        pairs[1].A = Vector128.Create(9f, 8, 7, 6);
        Console.WriteLine(S(pairs[0]) + " | " + S(pairs[1]) + " | " + Unsafe.SizeOf<Pair>());

        Span<byte> stack = stackalloc byte[4 + Unsafe.SizeOf<Pair>() + 16];
        stack.Clear();
        ref Pair q = ref Unsafe.As<byte, Pair>(ref stack[4]);
        q = Twice(pairs[1]);
        q.A = q.A * q.B;
        Console.WriteLine(S(q) + " " + BitConverter.ToSingle(stack.Slice(4, 4)));

        ref Vector128<float> v0 = ref Unsafe.As<byte, Vector128<float>>(ref bytes[4]);
        Unsafe.Add(ref v0, 2) = v0 - Unsafe.Add(ref v0, 1);
        Console.WriteLine(S(Unsafe.Add(ref v0, 2)) + " " + S(Unsafe.Add(ref v0, 3)));
    }
}
