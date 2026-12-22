using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoOptimization)]
    static bool FixedTimeEqualBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    static string CheckStackAlloc(int n)
    {
        try
        {
            Span<int> s = stackalloc int[n];
            int sum = 0;
            for (int i = 0; i < s.Length; i++) sum += s[i];
            return $"len={s.Length} sum={sum}";
        }
        catch (OverflowException)
        {
            return "OverflowException";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ReadNullableRef(in int? value) => Nullable.GetValueRefOrDefaultRef(in value);

    static void Main()
    {
        BaseRec b = new BaseRec(1);
        DerivedRec d = new DerivedRec(2, "ok");
        BaseRec poly = d;
        BoxRec<int> box = new BoxRec<int>(42);
        Console.WriteLine($"{b.Contract.Name} {b.Contract == typeof(BaseRec)} {b.Contract == typeof(DerivedRec)}");
        Console.WriteLine($"{d.Contract.Name} {d.Contract == typeof(DerivedRec)} {poly.Contract == typeof(DerivedRec)} {poly.Contract == typeof(BaseRec)}");
        Console.WriteLine($"{box.Contract.Name} {box.Contract == typeof(BoxRec<int>)}");

        Console.WriteLine($"{FixedTimeEqualBytes([1, 2, 3], [1, 2, 3])} {FixedTimeEqualBytes([1, 2, 3], [1, 2, 4])}");

        Console.WriteLine($"{CheckStackAlloc(0)} | {CheckStackAlloc(4)}");

        int? empty = null;
        int? seven = 7;
        Console.WriteLine($"{ReadNullableRef(in empty)} {ReadNullableRef(in seven)}");

        try
        {
            _ = new Vector<int>(ReadOnlySpan<int>.Empty);
            Console.WriteLine("vec:no-throw");
        }
        catch (ArgumentOutOfRangeException)
        {
            Console.WriteLine("vec:ArgumentOutOfRangeException");
        }

        Console.WriteLine($"{Marshal.SizeOf<ExplicitPair>()} {Marshal.OffsetOf<ExplicitPair>(nameof(ExplicitPair.B))}");
    }
}

record BaseRec(int X)
{
    public Type Contract => EqualityContract;
}

record DerivedRec(int X, string Y) : BaseRec(X);

record BoxRec<T>(T Value)
{
    public Type Contract => EqualityContract;
}

[StructLayout(LayoutKind.Explicit)]
struct ExplicitPair
{
    [FieldOffset(0)] public int A;
    [FieldOffset(8)] public long B;
}
