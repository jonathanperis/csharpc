using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

var hasStackSwitch = AppContext.TryGetSwitch("System.Diagnostics.StackTrace.IsSupported", out var stackSupported);
var hasArpSwitch = AppContext.TryGetSwitch("System.Threading.Thread.EnableAutoreleasePool", out var arpSupported);
Console.WriteLine($"stack_switch={hasStackSwitch}:{stackSupported}");
Console.WriteLine($"arp_switch={hasArpSwitch}:{arpSupported}");

try
{
    ThrowBoom();
}
catch (InvalidOperationException ex)
{
    Console.WriteLine($"has_trace={ex.StackTrace != null}");
    Console.WriteLine($"trace_has_method={(ex.StackTrace ?? "").Contains("ThrowBoom")}");
    Console.WriteLine($"tostr_has_at={ex.ToString().Contains("   at ")}");
}

float a = 1f + (1f / (1 << 23));
float c = -(1f + (1f / (1 << 22)));
Console.WriteLine($"fma_est={float.MultiplyAddEstimate(a, a, c)}");
Console.WriteLine($"aes={Aes.IsSupported}");
Console.WriteLine($"pclmul={Pclmulqdq.IsSupported}");
Console.WriteLine($"sse42={Sse42.IsSupported}");
Console.WriteLine($"popcnt={Popcnt.IsSupported}");
Console.WriteLine($"v256={Vector256.IsHardwareAccelerated} v512={Vector512.IsHardwareAccelerated} vecB={Vector<byte>.Count} avx={Avx.IsSupported} avx2={Avx2.IsSupported} avx512f={Avx512F.IsSupported} avx512bw={Avx512BW.IsSupported} avx512vl={Avx512F.VL.IsSupported} bmi1={Bmi1.IsSupported} bmi2={Bmi2.IsSupported} lzcnt={Lzcnt.IsSupported}");
Console.WriteLine($"work={RunWork()}");

[MethodImpl(MethodImplOptions.NoInlining)]
static void ThrowBoom() => throw new InvalidOperationException("boom");

static int MixStep(int x, int y)
{
    int acc = x * 31 + y;
    for (int i = 0; i < 6; i++)
        acc = (acc * 16777619) ^ (acc >> 5) ^ (y + i);
    return acc & 0xffff;
}

static int RunWork()
{
    int sum = 0;
    sum += MixStep(1, 2);
    sum += MixStep(3, 4);
    sum += MixStep(5, 6);
    sum += MixStep(7, 8);
    sum += MixStep(9, 10);
    sum += MixStep(11, 12);
    sum += MixStep(13, 14);
    sum += MixStep(15, 16);
    return sum;
}

public static class NativeExports
{
    [UnmanagedCallersOnly(EntryPoint = "props_custom_entry")]
    public static int PropsCustomEntry(int value) => value + 42;
}
