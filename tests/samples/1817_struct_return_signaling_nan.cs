// A struct returned by a call keeps the bits of every floating-point member, signalling NaNs included (#619): on x64 LLVM returns the
// third and fourth floating-point members of a first-class aggregate on the x87 stack, which quiets them. Direct, virtual, interface,
// delegate and generic calls, nested and mixed float/double structs, and a struct returned from a method that throws when asked.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

struct F2 { public float A, B; }
struct F3 { public float A, B, C; }
struct F4 { public float A, B, C, D; }
struct D3 { public double A, B, C; }
struct FD { public float A; public double B; public float C; }
struct Nested { public F2 X; public float Y; public double Z; }
struct WithInt { public float A; public int I; public float B; public float C; }

interface IReturns { F4 Get(F4 v); }
class Returner : IReturns
{
    public virtual F3 Virtual(F3 v) => v;
    [MethodImpl(MethodImplOptions.NoInlining)] public F4 Get(F4 v) => v;
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static T Id<T>(T v) => v;
    [MethodImpl(MethodImplOptions.NoInlining)] static F3 Id3(F3 v) => v;
    [MethodImpl(MethodImplOptions.NoInlining)] static FD MaybeThrow(FD v, bool fail) => fail ? throw new InvalidOperationException("no") : v;

    static string Bits<T>(T v) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in v));
        var text = "";
        for (var i = 0; i < bytes.Length; i += 4) text += (i == 0 ? "" : " ") + BitConverter.ToUInt32(bytes.Slice(i, 4)).ToString("x8");
        return text;
    }

    // Every 4-byte word a signalling NaN's float bits (a double made of two of them is a signalling NaN too).
    static T Make<T>() where T : unmanaged
    {
        T v = default;
        var bytes = MemoryMarshal.AsBytes(new Span<T>(ref v));
        for (var i = 0; i < bytes.Length; i += 4) BitConverter.TryWriteBytes(bytes.Slice(i, 4), 0x7f800001u);
        return v;
    }

    static void Main()
    {
        Console.WriteLine("F2 " + Bits(Id(Make<F2>())));
        Console.WriteLine("F3 " + Bits(Id(Make<F3>())) + " | " + Bits(Id3(Make<F3>())));
        Console.WriteLine("F4 " + Bits(Id(Make<F4>())));
        Console.WriteLine("D3 " + Bits(Id(Make<D3>())));
        Console.WriteLine("FD " + Bits(Id(Make<FD>()).A) + " " + Bits(Id(Make<FD>()).B) + " " + Bits(Id(Make<FD>()).C));
        var nested = Id(Make<Nested>());
        Console.WriteLine("Nested " + Bits(nested.X) + " " + Bits(nested.Y) + " " + Bits(nested.Z));
        var withInt = Make<WithInt>();
        withInt.I = 42;
        var back = Id(withInt);
        Console.WriteLine("WithInt " + Bits(back.A) + " " + back.I + " " + Bits(back.B) + " " + Bits(back.C));
        var r = new Returner();
        Console.WriteLine("virtual " + Bits(r.Virtual(Make<F3>())));
        IReturns i = r;
        Console.WriteLine("interface " + Bits(i.Get(Make<F4>())));
        Func<F3, F3> d = Id3;
        Console.WriteLine("delegate " + Bits(d(Make<F3>())));
        Console.WriteLine("throwing " + Bits(MaybeThrow(Make<FD>(), false).C));
        try { MaybeThrow(Make<FD>(), true); }
        catch (InvalidOperationException e) { Console.WriteLine("caught " + e.Message); }
        var f = Id(new F3 { A = 1.5f, B = -2.25f, C = float.NaN });
        Console.WriteLine($"values {f.A} {f.B} {f.C} {Bits(f)}");
    }
}
