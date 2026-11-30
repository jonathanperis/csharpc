using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

// #551: RyuJIT holds a float constant as a double, so a signaling-NaN float it knows at compile time comes out quieted
// (7FA00000 -> 7FE00000): a folded Int32BitsToSingle or Unsafe.BitCast of a constant, and whatever that constant is stored
// into or passed to. A float the program computes at run time keeps its bits, a vector constant keeps its bits (RyuJIT holds
// it as bytes), and doubles keep theirs. NativeAOT always optimizes; the Debug JIT doesn't fold Int32BitsToSingle, so this
// sample is recorded from the PublishAot build.
static class Program
{
    static string B(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
    static string D(double d) => BitConverter.DoubleToInt64Bits(d).ToString("X16");
    [MethodImpl(MethodImplOptions.NoInlining)] static string Bits(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
    [MethodImpl(MethodImplOptions.NoInlining)] static float Make() => BitConverter.Int32BitsToSingle(0x7FA00010);
    [MethodImpl(MethodImplOptions.NoInlining)] static float FromBits(int bits) => BitConverter.Int32BitsToSingle(bits);
    [MethodImpl(MethodImplOptions.NoInlining)] static Vector128<float> Id(Vector128<float> v) => v;

    static readonly float ReadOnlyConstant = BitConverter.Int32BitsToSingle(0x7FA00001);
    static float Field = BitConverter.Int32BitsToSingle(0x7FA00002);
    static readonly float ReadOnlyRunTime = BitConverter.Int32BitsToSingle(int.Parse("2141192195")); // 7FA00003
    struct Box { public float Value; }

    static void Main()
    {
        // Constants: quieted, sign and payload kept.
        float f = BitConverter.Int32BitsToSingle(0x7FA00000);
        Console.WriteLine($"local {B(f)} {Bits(f)} {B(f - 0f)} {B(f * 1f)}");
        Console.WriteLine($"patterns {B(BitConverter.Int32BitsToSingle(unchecked((int)0xFFA00000)))} {B(BitConverter.Int32BitsToSingle(0x7F800001))}"
            + $" {B(BitConverter.UInt32BitsToSingle(0xFFBFFFFFu))} {B(Unsafe.BitCast<int, float>(0x7FA00009))}");
        Console.WriteLine($"quiet kept {B(BitConverter.Int32BitsToSingle(0x7FC00001))} {B(BitConverter.Int32BitsToSingle(unchecked((int)0xFFC00000)))}");
        Console.WriteLine($"round trip {BitConverter.SingleToInt32Bits(BitConverter.Int32BitsToSingle(0x7FA00015)):X8}"
            + $" {Unsafe.BitCast<float, int>(Unsafe.BitCast<int, float>(0x7FA00016)):X8}");
        Console.WriteLine($"statics {B(ReadOnlyConstant)} {B(Field)} {B(Make())}");
        var array = new float[] { BitConverter.Int32BitsToSingle(0x7FA0000A), f };
        var box = new Box { Value = BitConverter.Int32BitsToSingle(0x7FA0000B) };
        Console.WriteLine($"stored {B(array[0])} {B(array[1])} {B(box.Value)}");
        Console.WriteLine($"sign ops {B(-BitConverter.Int32BitsToSingle(0x7FA00011))} {B(MathF.Abs(BitConverter.Int32BitsToSingle(unchecked((int)0xFFA00010))))}"
            + $" {B(MathF.CopySign(BitConverter.Int32BitsToSingle(0x7FA00012), -1f))}");
        var splat = Vector128.Create(BitConverter.Int32BitsToSingle(0x7FA0000C));
        Console.WriteLine($"vector of a constant {B(splat.GetElement(0))} {B(splat.GetElement(3))} {Id(splat).AsInt32().GetElement(1):X8}"
            + $" {Vector128.Create(f, 1f, 2f, 3f).AsInt32().GetElement(0):X8}");

        // Vector constants keep their bits; so do doubles.
        var ints = Vector128.Create(0x7FA0000D).AsSingle();
        Console.WriteLine($"vector constant {ints.AsInt32().GetElement(0):X8} {Id(ints).AsInt32().GetElement(2):X8}"
            + $" {Id(Vector128.Create(0x7FA00001, 1, 2, 3).AsSingle()).AsInt32().GetElement(0):X8}");
        Console.WriteLine($"double {D(BitConverter.Int64BitsToDouble(0x7FF4000000000000))} {D(BitConverter.Int64BitsToDouble(unchecked((long)0xFFF4000000000001UL)))}"
            + $" {D(Unsafe.BitCast<long, double>(0x7FF0000000000001))}");

        // Run-time values keep their bits.
        int runTime = int.Parse("2141192196"); // 7FA00004
        Console.WriteLine($"run time {B(BitConverter.Int32BitsToSingle(runTime))} {B(FromBits(runTime))} {B(ReadOnlyRunTime)}"
            + $" {B(Vector128.Create(runTime).AsSingle().GetElement(0))}");
        Console.WriteLine($"memory {B(BitConverter.ToSingle(BitConverter.GetBytes(0x7FA0000F)))}");
    }
}
