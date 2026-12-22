using System.Globalization;
using System.Runtime.CompilerServices;

// P0-05: cross-instance write inside a constructor must invalidate preinit of static singletons.
var before = SingletonMut.Shared.Value;
_ = new SingletonMut(SingletonMut.Shared);
var after = SingletonMut.Shared.Value;
Console.WriteLine($"preinit:{before}->{after}");

// P0-07: dynamic overload failure checks named args across all matching overloads, and handles >= 10 operands.
dynamic ov = new OverloadPair();
try
{
    ov.M(x: 1, y: "bad");
}
catch (Exception ex)
{
    Console.WriteLine($"dyn-named:{ex.Message}");
}
try
{
    ov.Cross(x: 1, y: 2);
}
catch (Exception ex)
{
    Console.WriteLine($"dyn-cross:{ex.Message}");
}
try
{
    dynamic d10 = "ten";
    ov.Many(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, d10);
}
catch (Exception ex)
{
    Console.WriteLine($"dyn-11args:{ex.Message}");
}

// P0-21: boxed nint / nuint implement formatting and comparison interfaces (not IConvertible).
object bn = (nint)42;
object bu = (nuint)99;
Span<char> cbuf = stackalloc char[16];
Span<byte> ubuf = stackalloc byte[16];
((ISpanFormattable)bn).TryFormat(cbuf, out int cn, "X", CultureInfo.InvariantCulture);
((IUtf8SpanFormattable)bu).TryFormat(ubuf, out int un, "X", CultureInfo.InvariantCulture);
Console.WriteLine(
    $"nint:{bn is IFormattable}:{bn is ISpanFormattable}:{bn is IUtf8SpanFormattable}:{bn is IComparable}:{bn is IComparable<nint>}:{bn is IEquatable<nint>}:{bn is IConvertible}:" +
    $"{((IFormattable)bn).ToString("X", CultureInfo.InvariantCulture)}:{new string(cbuf[..cn])}:{((IComparable<nint>)bn).CompareTo((nint)40)}");
Console.WriteLine(
    $"nuint:{bu is IFormattable}:{bu is ISpanFormattable}:{bu is IUtf8SpanFormattable}:{bu is IComparable}:{bu is IComparable<nuint>}:{bu is IEquatable<nuint>}:{bu is IConvertible}:" +
    $"{((IFormattable)bu).ToString("X", CultureInfo.InvariantCulture)}:{System.Text.Encoding.UTF8.GetString(ubuf[..un])}:{((IComparable<nuint>)bu).CompareTo((nuint)100)}");

// P0-25: huge array static initializer on an unaccessed beforefieldinit type must stay lazy.
Console.WriteLine($"lazy:{typeof(UnaccessedHuge).Name}");

sealed class SingletonMut
{
    public static readonly SingletonMut Shared = new(10);
    public int Value;

    public SingletonMut(int value) => Value = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public SingletonMut(SingletonMut other)
    {
        other.Value = 99;
        Value = 1;
    }
}

sealed class OverloadPair
{
    public void M(int a, int b) { }
    public void M(int x, long y) { }
    public void Cross(int x, int a) { }
    public void Cross(long b, int y) { }
    public void Many(int a0, int a1, int a2, int a3, int a4, int a5, int a6, int a7, int a8, int a9, int a10) { }
}

sealed class UnaccessedHuge
{
    public static int[] Data = new int[2_000_000_000];
}
