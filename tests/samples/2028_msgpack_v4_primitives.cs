using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

enum ESByte : sbyte { A = -1 }
enum EByte : byte { A = 1 }
enum EShort : short { A = -2 }
enum EUShort : ushort { A = 2 }
enum EInt : int { A = -3 }
enum EUInt : uint { A = 3 }
enum ELong : long { A = -4 }
enum EULong : ulong { A = 4 }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte DynByte(int i) => (byte)(i * 3 + 7);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int DynInt(int i) => i * 10 - 50;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static TypeCode BoxedTypeCode(Enum e) => e.GetTypeCode();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CheckBytes256(Vector256<byte> v)
    {
        ref byte b = ref Unsafe.As<Vector256<byte>, byte>(ref v);
        int sum = 0;
        for (int i = 0; i < 32; i++)
            sum = unchecked(sum * 31 + Unsafe.Add(ref b, i));
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CheckBytes(Vector512<byte> v)
    {
        ref byte b = ref Unsafe.As<Vector512<byte>, byte>(ref v);
        int sum = 0;
        for (int i = 0; i < 64; i++)
            sum = unchecked(sum * 31 + Unsafe.Add(ref b, i));
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CheckInts(Vector512<int> v)
    {
        ref int p = ref Unsafe.As<Vector512<int>, int>(ref v);
        int sum = 0;
        for (int i = 0; i < 16; i++)
            sum = unchecked(sum * 17 + Unsafe.Add(ref p, i));
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long CheckLongs(Vector512<long> v)
    {
        ref long p = ref Unsafe.As<Vector512<long>, long>(ref v);
        long sum = 0;
        for (int i = 0; i < 8; i++)
            sum = unchecked(sum * 13 + Unsafe.Add(ref p, i));
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double CheckDoubles(Vector512<double> v)
    {
        ref double p = ref Unsafe.As<Vector512<double>, double>(ref v);
        double sum = 0;
        for (int i = 0; i < 8; i++)
            sum += Unsafe.Add(ref p, i);
        return sum;
    }

    static int _sideEffects;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static EByte NextByteEnum() { _sideEffects++; return EByte.A; }

    static void Main()
    {
        // 1. RuntimeHelpers.RunModuleConstructor
        RuntimeHelpers.RunModuleConstructor(typeof(Program).Module.ModuleHandle);
        Console.WriteLine("modcctor-ok");
        try
        {
            RuntimeHelpers.RunModuleConstructor(ModuleHandle.EmptyHandle);
            Console.WriteLine("modcctor-no-throw");
        }
        catch (ArgumentException e)
        {
            Console.WriteLine($"{e.GetType().FullName}|{e.Message}|{e.ParamName}");
        }

        // 2. Vector512.Create (constant 64-byte, non-constant 64-byte, splat, int, long, double)
        var cBytes = Vector512.Create(
            (byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
            16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
            32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47,
            48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63);
        var dBytes = Vector512.Create(
            DynByte(0), DynByte(1), DynByte(2), DynByte(3), DynByte(4), DynByte(5), DynByte(6), DynByte(7),
            DynByte(8), DynByte(9), DynByte(10), DynByte(11), DynByte(12), DynByte(13), DynByte(14), DynByte(15),
            DynByte(16), DynByte(17), DynByte(18), DynByte(19), DynByte(20), DynByte(21), DynByte(22), DynByte(23),
            DynByte(24), DynByte(25), DynByte(26), DynByte(27), DynByte(28), DynByte(29), DynByte(30), DynByte(31),
            DynByte(32), DynByte(33), DynByte(34), DynByte(35), DynByte(36), DynByte(37), DynByte(38), DynByte(39),
            DynByte(40), DynByte(41), DynByte(42), DynByte(43), DynByte(44), DynByte(45), DynByte(46), DynByte(47),
            DynByte(48), DynByte(49), DynByte(50), DynByte(51), DynByte(52), DynByte(53), DynByte(54), DynByte(55),
            DynByte(56), DynByte(57), DynByte(58), DynByte(59), DynByte(60), DynByte(61), DynByte(62), DynByte(63));
        var splatConstByte = Vector512.Create((byte)42);
        var splatDynByte = Vector512.Create(DynByte(5));
        var splatConstInt = Vector512.Create(123456);
        var splatDynInt = Vector512.Create(DynInt(7));
        var cInts = Vector512.Create(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
        var cLongs = Vector512.Create(10L, -20L, 30L, -40L, 50L, -60L, 70L, -80L);
        var cDoubles = Vector512.Create(1.5, 2.5, 3.5, 4.5, 5.5, 6.5, 7.5, 8.5);
        Console.WriteLine($"v512-b:{CheckBytes(cBytes)}|{CheckBytes(dBytes)}|{CheckBytes(splatConstByte)}|{CheckBytes(splatDynByte)}");
        Console.WriteLine($"v512-n:{CheckInts(splatConstInt)}|{CheckInts(splatDynInt)}|{CheckInts(cInts)}|{CheckLongs(cLongs)}|{CheckDoubles(cDoubles)}");

        var cBytes256 = Vector256.Create(
            (byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
            16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);
        var splatConstByte256 = Vector256.Create((byte)19);
        var splatDynByte256 = Vector256.Create(DynByte(3));
        Console.WriteLine($"v256-b:{CheckBytes256(cBytes256)}|{CheckBytes256(splatConstByte256)}|{CheckBytes256(splatDynByte256)}");

        // 3. Enum.GetTypeCode (direct, side effect, boxed, null)
        Console.WriteLine($"enum-d:{ESByte.A.GetTypeCode()}|{EByte.A.GetTypeCode()}|{EShort.A.GetTypeCode()}|{EUShort.A.GetTypeCode()}|{EInt.A.GetTypeCode()}|{EUInt.A.GetTypeCode()}|{ELong.A.GetTypeCode()}|{EULong.A.GetTypeCode()}");
        Console.WriteLine($"enum-se:{NextByteEnum().GetTypeCode()}|{_sideEffects}");
        Console.WriteLine($"enum-b:{BoxedTypeCode(ESByte.A)}|{BoxedTypeCode(EByte.A)}|{BoxedTypeCode(EShort.A)}|{BoxedTypeCode(EUShort.A)}|{BoxedTypeCode(EInt.A)}|{BoxedTypeCode(EUInt.A)}|{BoxedTypeCode(ELong.A)}|{BoxedTypeCode(EULong.A)}");
        try
        {
            Console.WriteLine(BoxedTypeCode(null!));
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("enum-null-ok");
        }
        try
        {
            EByte? nb = null;
            Console.WriteLine(((Enum)(object)nb!).GetTypeCode());
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("enum-nullable-null-ok");
        }
    }
}
