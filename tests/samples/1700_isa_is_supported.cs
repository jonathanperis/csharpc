// The hardware-intrinsic classes' IsSupported and Vector*.IsHardwareAccelerated, as NativeAOT's default x64 target answers them (#434):
// x86-64-v2 fixed at compile time, Aes/Pclmulqdq, Gfni and X86Serialize tested at run time (checked here against CPUID, which differs
// between machines), everything AVX-encoded unsupported. Recorded from the PublishAot build (the JIT reports the host CPU's full set).
using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

static class Program
{
    static void P(string name, bool value) => Console.WriteLine(name + ": " + value);

    static void Main()
    {
        if (!X86Base.IsSupported)
        {
            Console.WriteLine("not x86-64");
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
        P("Wasm.PackedSimd", System.Runtime.Intrinsics.Wasm.PackedSimd.IsSupported);
        P("X86.Avx", System.Runtime.Intrinsics.X86.Avx.IsSupported);
        P("X86.Avx.X64", System.Runtime.Intrinsics.X86.Avx.X64.IsSupported);
        P("X86.Avx10v1", System.Runtime.Intrinsics.X86.Avx10v1.IsSupported);
        P("X86.Avx10v1.V512", System.Runtime.Intrinsics.X86.Avx10v1.V512.IsSupported);
        P("X86.Avx10v1.V512.X64", System.Runtime.Intrinsics.X86.Avx10v1.V512.X64.IsSupported);
        P("X86.Avx10v1.X64", System.Runtime.Intrinsics.X86.Avx10v1.X64.IsSupported);
        P("X86.Avx10v2", System.Runtime.Intrinsics.X86.Avx10v2.IsSupported);
        P("X86.Avx10v2.V512", System.Runtime.Intrinsics.X86.Avx10v2.V512.IsSupported);
        P("X86.Avx10v2.V512.X64", System.Runtime.Intrinsics.X86.Avx10v2.V512.X64.IsSupported);
        P("X86.Avx10v2.X64", System.Runtime.Intrinsics.X86.Avx10v2.X64.IsSupported);
        P("X86.Avx2", System.Runtime.Intrinsics.X86.Avx2.IsSupported);
        P("X86.Avx2.X64", System.Runtime.Intrinsics.X86.Avx2.X64.IsSupported);
        P("X86.Avx512BW", System.Runtime.Intrinsics.X86.Avx512BW.IsSupported);
        P("X86.Avx512BW.VL", System.Runtime.Intrinsics.X86.Avx512BW.VL.IsSupported);
        P("X86.Avx512BW.X64", System.Runtime.Intrinsics.X86.Avx512BW.X64.IsSupported);
        P("X86.Avx512Bmm", System.Runtime.Intrinsics.X86.Avx512Bmm.IsSupported);
        P("X86.Avx512Bmm.X64", System.Runtime.Intrinsics.X86.Avx512Bmm.X64.IsSupported);
        P("X86.Avx512CD", System.Runtime.Intrinsics.X86.Avx512CD.IsSupported);
        P("X86.Avx512CD.VL", System.Runtime.Intrinsics.X86.Avx512CD.VL.IsSupported);
        P("X86.Avx512CD.X64", System.Runtime.Intrinsics.X86.Avx512CD.X64.IsSupported);
        P("X86.Avx512DQ", System.Runtime.Intrinsics.X86.Avx512DQ.IsSupported);
        P("X86.Avx512DQ.VL", System.Runtime.Intrinsics.X86.Avx512DQ.VL.IsSupported);
        P("X86.Avx512DQ.X64", System.Runtime.Intrinsics.X86.Avx512DQ.X64.IsSupported);
        P("X86.Avx512F", System.Runtime.Intrinsics.X86.Avx512F.IsSupported);
        P("X86.Avx512F.VL", System.Runtime.Intrinsics.X86.Avx512F.VL.IsSupported);
        P("X86.Avx512F.X64", System.Runtime.Intrinsics.X86.Avx512F.X64.IsSupported);
        P("X86.Avx512Vbmi", System.Runtime.Intrinsics.X86.Avx512Vbmi.IsSupported);
        P("X86.Avx512Vbmi.VL", System.Runtime.Intrinsics.X86.Avx512Vbmi.VL.IsSupported);
        P("X86.Avx512Vbmi.X64", System.Runtime.Intrinsics.X86.Avx512Vbmi.X64.IsSupported);
        P("X86.Avx512Vbmi2", System.Runtime.Intrinsics.X86.Avx512Vbmi2.IsSupported);
        P("X86.Avx512Vbmi2.VL", System.Runtime.Intrinsics.X86.Avx512Vbmi2.VL.IsSupported);
        P("X86.Avx512Vbmi2.X64", System.Runtime.Intrinsics.X86.Avx512Vbmi2.X64.IsSupported);
        P("X86.AvxVnni", System.Runtime.Intrinsics.X86.AvxVnni.IsSupported);
        P("X86.AvxVnni.V512", System.Runtime.Intrinsics.X86.AvxVnni.V512.IsSupported);
        P("X86.AvxVnni.X64", System.Runtime.Intrinsics.X86.AvxVnni.X64.IsSupported);
        P("X86.AvxVnniInt16", System.Runtime.Intrinsics.X86.AvxVnniInt16.IsSupported);
        P("X86.AvxVnniInt16.V512", System.Runtime.Intrinsics.X86.AvxVnniInt16.V512.IsSupported);
        P("X86.AvxVnniInt16.X64", System.Runtime.Intrinsics.X86.AvxVnniInt16.X64.IsSupported);
        P("X86.AvxVnniInt8", System.Runtime.Intrinsics.X86.AvxVnniInt8.IsSupported);
        P("X86.AvxVnniInt8.V512", System.Runtime.Intrinsics.X86.AvxVnniInt8.V512.IsSupported);
        P("X86.AvxVnniInt8.X64", System.Runtime.Intrinsics.X86.AvxVnniInt8.X64.IsSupported);
        P("X86.Bmi1", System.Runtime.Intrinsics.X86.Bmi1.IsSupported);
        P("X86.Bmi1.X64", System.Runtime.Intrinsics.X86.Bmi1.X64.IsSupported);
        P("X86.Bmi2", System.Runtime.Intrinsics.X86.Bmi2.IsSupported);
        P("X86.Bmi2.X64", System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported);
        P("X86.Fma", System.Runtime.Intrinsics.X86.Fma.IsSupported);
        P("X86.Fma.X64", System.Runtime.Intrinsics.X86.Fma.X64.IsSupported);
        P("X86.Gfni.V256", System.Runtime.Intrinsics.X86.Gfni.V256.IsSupported);
        P("X86.Gfni.V512", System.Runtime.Intrinsics.X86.Gfni.V512.IsSupported);
        P("X86.Lzcnt", System.Runtime.Intrinsics.X86.Lzcnt.IsSupported);
        P("X86.Lzcnt.X64", System.Runtime.Intrinsics.X86.Lzcnt.X64.IsSupported);
        P("X86.Pclmulqdq.V256", System.Runtime.Intrinsics.X86.Pclmulqdq.V256.IsSupported);
        P("X86.Pclmulqdq.V512", System.Runtime.Intrinsics.X86.Pclmulqdq.V512.IsSupported);
        P("X86.Popcnt", System.Runtime.Intrinsics.X86.Popcnt.IsSupported);
        P("X86.Popcnt.X64", System.Runtime.Intrinsics.X86.Popcnt.X64.IsSupported);
        P("X86.Sse", System.Runtime.Intrinsics.X86.Sse.IsSupported);
        P("X86.Sse.X64", System.Runtime.Intrinsics.X86.Sse.X64.IsSupported);
        P("X86.Sse2", System.Runtime.Intrinsics.X86.Sse2.IsSupported);
        P("X86.Sse2.X64", System.Runtime.Intrinsics.X86.Sse2.X64.IsSupported);
        P("X86.Sse3", System.Runtime.Intrinsics.X86.Sse3.IsSupported);
        P("X86.Sse3.X64", System.Runtime.Intrinsics.X86.Sse3.X64.IsSupported);
        P("X86.Sse41", System.Runtime.Intrinsics.X86.Sse41.IsSupported);
        P("X86.Sse41.X64", System.Runtime.Intrinsics.X86.Sse41.X64.IsSupported);
        P("X86.Sse42", System.Runtime.Intrinsics.X86.Sse42.IsSupported);
        P("X86.Sse42.X64", System.Runtime.Intrinsics.X86.Sse42.X64.IsSupported);
        P("X86.Ssse3", System.Runtime.Intrinsics.X86.Ssse3.IsSupported);
        P("X86.Ssse3.X64", System.Runtime.Intrinsics.X86.Ssse3.X64.IsSupported);
        P("X86.X86Base", System.Runtime.Intrinsics.X86.X86Base.IsSupported);
        P("X86.X86Base.X64", System.Runtime.Intrinsics.X86.X86Base.X64.IsSupported);
        var leaf1 = X86Base.CpuId(1, 0);
        var maxLeaf = X86Base.CpuId(0, 0).Eax;
        var leaf7 = maxLeaf >= 7 ? X86Base.CpuId(7, 0) : default;
        bool aes = (leaf1.Ecx & (1 << 25)) != 0 && (leaf1.Ecx & (1 << 1)) != 0;
        bool gfni = (leaf7.Ecx & (1 << 8)) != 0;
        bool serialize = (leaf7.Edx & (1 << 14)) != 0;
        P("X86.Aes matches CPUID", Aes.IsSupported == aes && Aes.X64.IsSupported == aes);
        P("X86.Pclmulqdq matches CPUID", Pclmulqdq.IsSupported == aes && Pclmulqdq.X64.IsSupported == aes);
        P("X86.Gfni matches CPUID", Gfni.IsSupported == gfni && Gfni.X64.IsSupported == gfni);
        P("X86.X86Serialize matches CPUID", X86Serialize.IsSupported == serialize && X86Serialize.X64.IsSupported == serialize);
    }
}
