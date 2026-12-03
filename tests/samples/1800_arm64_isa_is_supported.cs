#pragma warning disable SYSLIB5003
// The Arm instruction-set classes' IsSupported and Vector*.IsHardwareAccelerated, as NativeAOT's default arm64 target answers them: AdvSimd and
// ArmBase fixed at compile time (Crc32, Dp and Rdm too on macOS), Crc32, Dp, Rdm, Aes, Sha1 and Sha256 tested at run time, Sve and the rest
// unsupported. The oracle on arm64 is the PublishAot build made on the same machine (the JIT reports the host CPU's full set).
using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

static class Program
{
    static void P(string name, bool value) => Console.WriteLine(name + ": " + value);

    static void Main()
    {
        if (!ArmBase.IsSupported)
        {
            Console.WriteLine("not arm64");
            return;
        }
        P("Vector64.IsHardwareAccelerated", Vector64.IsHardwareAccelerated);
        P("Vector128.IsHardwareAccelerated", Vector128.IsHardwareAccelerated);
        P("Vector256.IsHardwareAccelerated", Vector256.IsHardwareAccelerated);
        P("Vector512.IsHardwareAccelerated", Vector512.IsHardwareAccelerated);
        P("Vector.IsHardwareAccelerated", Vector.IsHardwareAccelerated);
        Console.WriteLine("Vector<byte>.Count: " + Vector<byte>.Count);
        P("Arm.AdvSimd", System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported);
        P("Arm.AdvSimd.Arm64", System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported);
        P("Arm.Aes", System.Runtime.Intrinsics.Arm.Aes.IsSupported);
        P("Arm.Aes.Arm64", System.Runtime.Intrinsics.Arm.Aes.Arm64.IsSupported);
        P("Arm.ArmBase", System.Runtime.Intrinsics.Arm.ArmBase.IsSupported);
        P("Arm.ArmBase.Arm64", System.Runtime.Intrinsics.Arm.ArmBase.Arm64.IsSupported);
        P("Arm.Crc32", System.Runtime.Intrinsics.Arm.Crc32.IsSupported);
        P("Arm.Crc32.Arm64", System.Runtime.Intrinsics.Arm.Crc32.Arm64.IsSupported);
        P("Arm.Dp", System.Runtime.Intrinsics.Arm.Dp.IsSupported);
        P("Arm.Dp.Arm64", System.Runtime.Intrinsics.Arm.Dp.Arm64.IsSupported);
        P("Arm.Rdm", System.Runtime.Intrinsics.Arm.Rdm.IsSupported);
        P("Arm.Rdm.Arm64", System.Runtime.Intrinsics.Arm.Rdm.Arm64.IsSupported);
        P("Arm.Sha1", System.Runtime.Intrinsics.Arm.Sha1.IsSupported);
        P("Arm.Sha1.Arm64", System.Runtime.Intrinsics.Arm.Sha1.Arm64.IsSupported);
        P("Arm.Sha256", System.Runtime.Intrinsics.Arm.Sha256.IsSupported);
        P("Arm.Sha256.Arm64", System.Runtime.Intrinsics.Arm.Sha256.Arm64.IsSupported);
        P("Arm.Sha3", System.Runtime.Intrinsics.Arm.Sha3.IsSupported);
        P("Arm.Sha3.Arm64", System.Runtime.Intrinsics.Arm.Sha3.Arm64.IsSupported);
        P("Arm.Sm4", System.Runtime.Intrinsics.Arm.Sm4.IsSupported);
        P("Arm.Sm4.Arm64", System.Runtime.Intrinsics.Arm.Sm4.Arm64.IsSupported);
        P("Arm.Sve", System.Runtime.Intrinsics.Arm.Sve.IsSupported);
        P("Arm.Sve.Arm64", System.Runtime.Intrinsics.Arm.Sve.Arm64.IsSupported);
        P("Arm.Sve2", System.Runtime.Intrinsics.Arm.Sve2.IsSupported);
        P("Arm.Sve2.Arm64", System.Runtime.Intrinsics.Arm.Sve2.Arm64.IsSupported);
        P("X86.Avx", System.Runtime.Intrinsics.X86.Avx.IsSupported);
        P("X86.Avx2", System.Runtime.Intrinsics.X86.Avx2.IsSupported);
        P("X86.Sse", System.Runtime.Intrinsics.X86.Sse.IsSupported);
        P("X86.Sse2", System.Runtime.Intrinsics.X86.Sse2.IsSupported);
        P("X86.Sse42", System.Runtime.Intrinsics.X86.Sse42.IsSupported);
        P("X86.X86Base", System.Runtime.Intrinsics.X86.X86Base.IsSupported);
        P("X86.Popcnt", System.Runtime.Intrinsics.X86.Popcnt.IsSupported);
        P("X86.Aes", System.Runtime.Intrinsics.X86.Aes.IsSupported);
        P("Wasm.PackedSimd", System.Runtime.Intrinsics.Wasm.PackedSimd.IsSupported);

        // what each class supported at run time is for: its instructions, behind its own test
        if (Crc32.IsSupported) Console.WriteLine("crc32: " + Crc32.ComputeCrc32(0xFFFFFFFF, 0x12345678u) + " " + Crc32.ComputeCrc32C(0xFFFFFFFF, (byte)0x31));
        if (Crc32.Arm64.IsSupported) Console.WriteLine("crc32x: " + Crc32.Arm64.ComputeCrc32(0, 0x0123456789ABCDEFul));
        if (Dp.IsSupported) Console.WriteLine("dp: " + Dp.DotProduct(Vector128.Create(1, 2, 3, 4), Vector128.Create((sbyte)-128), Vector128.Create((sbyte)-128)).GetElement(1));
        if (Rdm.IsSupported) Console.WriteLine("rdm: " + Rdm.MultiplyRoundedDoublingAndAddSaturateHigh(Vector128.Create(short.MaxValue), Vector128.Create((short)-32768), Vector128.Create((short)-32768)).GetElement(1));
        if (Aes.IsSupported) Console.WriteLine("aes: " + Aes.MixColumns(Aes.Encrypt(Vector128.Create((byte)1), Vector128.Create((byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17))).GetElement(1));
        if (Sha1.IsSupported) Console.WriteLine("sha1: " + Sha1.ScheduleUpdate1(Vector128.Create(1u, 2, 3, 4), Vector128.Create(5u, 6, 7, 8)).GetElement(1));
        if (Sha256.IsSupported) Console.WriteLine("sha256: " + Sha256.HashUpdate1(Vector128.Create(1u, 2, 3, 4), Vector128.Create(5u, 6, 7, 8), Vector128.Create(9u, 10, 11, 12)).GetElement(1));
    }
}
