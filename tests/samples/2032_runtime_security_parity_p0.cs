// Regression sample for Wave A13 runtime security & parity fixes:
// - Enum.ToObject sign-extension for boxed signed enums (RT-52)
// - Array.CreateInstance zero-dim & overflow ordering matching .NET 11 (RT-51)
// - [Flags] enum formatting with > 64 defined members (RT-53)
// - Task.Delay(-2, ct) throws ArgumentOutOfRangeException even when canceled (RT-54)
// - Type cache identity and Stopwatch/string hash sanity
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

enum SByteEnum : sbyte { Neg = -1 }
enum ShortEnum : short { Neg = -1 }
enum IntEnum : int { Neg = -1 }
enum ByteEnum : byte { Hi = 255 }
enum LongEnum : long { X = 0 }
enum ULongEnum : ulong { X = 0 }

[Flags]
enum BigFlags : ulong
{
    None = 0,
    B01 = 1UL << 0, B02 = 1UL << 1, B03 = 1UL << 2, B04 = 1UL << 3,
    B05 = 1UL << 4, B06 = 1UL << 5, B07 = 1UL << 6, B08 = 1UL << 7,
    B09 = 1UL << 8, B10 = 1UL << 9, B11 = 1UL << 10, B12 = 1UL << 11,
    B13 = 1UL << 12, B14 = 1UL << 13, B15 = 1UL << 14, B16 = 1UL << 15,
    B17 = 1UL << 16, B18 = 1UL << 17, B19 = 1UL << 18, B20 = 1UL << 19,
    B21 = 1UL << 20, B22 = 1UL << 21, B23 = 1UL << 22, B24 = 1UL << 23,
    B25 = 1UL << 24, B26 = 1UL << 25, B27 = 1UL << 26, B28 = 1UL << 27,
    B29 = 1UL << 28, B30 = 1UL << 29, B31 = 1UL << 30, B32 = 1UL << 31,
    B33 = 1UL << 32, B34 = 1UL << 33, B35 = 1UL << 34, B36 = 1UL << 35,
    B37 = 1UL << 36, B38 = 1UL << 37, B39 = 1UL << 38, B40 = 1UL << 39,
    B41 = 1UL << 40, B42 = 1UL << 41, B43 = 1UL << 42, B44 = 1UL << 43,
    B45 = 1UL << 44, B46 = 1UL << 45, B47 = 1UL << 46, B48 = 1UL << 47,
    B49 = 1UL << 48, B50 = 1UL << 49, B51 = 1UL << 50, B52 = 1UL << 51,
    B53 = 1UL << 52, B54 = 1UL << 53, B55 = 1UL << 54, B56 = 1UL << 55,
    B57 = 1UL << 56, B58 = 1UL << 57, B59 = 1UL << 58, B60 = 1UL << 59,
    B61 = 1UL << 60, B62 = 1UL << 61, B63 = 1UL << 62, B64 = 1UL << 63,
    A01 = B01, A02 = B02, A03 = B03, A04 = B04,
}

static class Program
{
    static void Main()
    {
        Console.WriteLine("sbyte->long=" + (long)(LongEnum)Enum.ToObject(typeof(LongEnum), (SByteEnum)(-1)));
        Console.WriteLine("sbyte->ulong=" + (ulong)(ULongEnum)Enum.ToObject(typeof(ULongEnum), (SByteEnum)(-1)));
        Console.WriteLine("short->long=" + (long)(LongEnum)Enum.ToObject(typeof(LongEnum), (ShortEnum)(-1)));
        Console.WriteLine("int->long=" + (long)(LongEnum)Enum.ToObject(typeof(LongEnum), (IntEnum)(-1)));
        Console.WriteLine("byte->long=" + (long)(LongEnum)Enum.ToObject(typeof(LongEnum), (ByteEnum)255));

        GC.KeepAlive(typeof(int[,,]));
        var md0 = Array.CreateInstance(typeof(int), [100000, 0, 100000]);
        Console.WriteLine($"md0={md0.Rank},{md0.Length}");
        try
        {
            Array.CreateInstance(typeof(int), [100000, 100000, 0]);
            Console.WriteLine("mdOom=NONE");
        }
        catch (OutOfMemoryException)
        {
            Console.WriteLine("mdOom=OOM");
        }

        BigFlags bf = BigFlags.B01 | BigFlags.B63 | BigFlags.B64;
        Console.WriteLine("flagsG=" + bf.ToString());
        Console.WriteLine("flagsF=" + bf.ToString("F"));

        using var cts = new CancellationTokenSource();
        CheckDelay(() => _ = Task.Delay(-2, cts.Token), "delay");
        cts.Cancel();
        CheckDelay(() => _ = Task.Delay(-2, cts.Token), "delayCanceled");

        Console.WriteLine("typeEq=" + ReferenceEquals(typeof(BigFlags), typeof(BigFlags)));
        var sw = new Stopwatch();
        sw.Reset();
        Console.WriteLine("swRun=" + sw.IsRunning);
    }

    static void CheckDelay(Action action, string label)
    {
        try
        {
            action();
            Console.WriteLine(label + "=NONE");
        }
        catch (ArgumentOutOfRangeException e)
        {
            Console.WriteLine($"{label}={e.ParamName}|{e.Message}");
        }
    }
}
