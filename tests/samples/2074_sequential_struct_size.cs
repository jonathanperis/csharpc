#:property AllowUnsafeBlocks=true
// Sequential reference-free structs with Size > 0 (e.g. Corvus.Text.Json's InlineBits):
// padding matches .NET 11 Unsafe.SizeOf, Marshal.SizeOf, and enclosing-struct alignment.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe
{
    InlineBits bits = default;
    Span<ulong> words = MemoryMarshal.CreateSpan(ref bits.First, 8);
    for (int i = 0; i < words.Length; i++)
        words[i] = 0x0102030405060700UL + (ulong)i;
    ulong sum = 0;
    for (int i = 0; i < words.Length; i++) sum ^= words[i];
    Console.WriteLine($"InlineBits: {sizeof(InlineBits)} {Unsafe.SizeOf<InlineBits>()} {Marshal.SizeOf<InlineBits>()} {sum:X16} {bits.First:X16}");

    var arr = new InlineBits[2];
    fixed (InlineBits* p = arr)
        Console.WriteLine($"InlineBits stride: {(byte*)&p[1] - (byte*)&p[0]}");
    arr[1] = bits;
    Console.WriteLine($"InlineBits copy: {MemoryMarshal.CreateSpan(ref arr[1].First, 8)[7]:X16}");

    Console.WriteLine($"SmallerSize: {sizeof(SmallerSize)} {Unsafe.SizeOf<SmallerSize>()} {Marshal.OffsetOf<Wrap<SmallerSize>>("Value")}");
    Console.WriteLine($"InlineBitsWrap: {Marshal.OffsetOf<Wrap<InlineBits>>("Value")} {Unsafe.SizeOf<Wrap<InlineBits>>()}");
    Console.WriteLine($"TwoFields: {sizeof(TwoFields)} {Marshal.OffsetOf<TwoFields>("B")} {Marshal.OffsetOf<Wrap<TwoFields>>("Value")} {Unsafe.SizeOf<Wrap<TwoFields>>()}");
    Console.WriteLine($"EmptySized: {sizeof(EmptySized)} {Marshal.OffsetOf<Wrap<EmptySized>>("Value")} {Unsafe.SizeOf<Wrap<EmptySized>>()}");
    Console.WriteLine($"EmptySize1: {sizeof(EmptySize1)} {Marshal.OffsetOf<Wrap<EmptySize1>>("Value")} {Unsafe.SizeOf<Wrap<EmptySize1>>()}");
    Console.WriteLine($"EmptyPack4Size16: {sizeof(EmptyPack4Size16)} {Marshal.OffsetOf<Wrap<EmptyPack4Size16>>("Value")} {Unsafe.SizeOf<Wrap<EmptyPack4Size16>>()}");
    Console.WriteLine($"PackedSized: {sizeof(PackedSized)} {Marshal.OffsetOf<PackedSized>("B")} {Marshal.OffsetOf<Wrap<PackedSized>>("Value")} {Unsafe.SizeOf<Wrap<PackedSized>>()}");
    Console.WriteLine($"Packed16Sized: {sizeof(Packed16Sized)} {Marshal.OffsetOf<Packed16Sized>("B")} {Marshal.OffsetOf<Wrap<Packed16Sized>>("Value")} {Unsafe.SizeOf<Wrap<Packed16Sized>>()}");
    Console.WriteLine($"EmptyAuto: {Unsafe.SizeOf<EmptyAuto>()} NonEmptyAuto: {Unsafe.SizeOf<NonEmptyAuto>()}");
}

[StructLayout(LayoutKind.Sequential)]
struct Wrap<T> where T : struct { public byte Tag; public T Value; }

[StructLayout(LayoutKind.Sequential, Size = 64)]
struct InlineBits { public ulong First; }

[StructLayout(LayoutKind.Sequential, Size = 4)]
struct SmallerSize { public ulong First; }

[StructLayout(LayoutKind.Sequential, Size = 12)]
struct TwoFields { public int A; public byte B; }

[StructLayout(LayoutKind.Sequential, Size = 16)]
struct EmptySized { }

[StructLayout(LayoutKind.Sequential, Size = 1)]
struct EmptySize1 { }

[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 16)]
struct EmptyPack4Size16 { }

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 13)]
struct PackedSized { public byte A; public ulong B; }

[StructLayout(LayoutKind.Sequential, Pack = 16, Size = 13)]
struct Packed16Sized { public byte A; public ulong B; }

[StructLayout(LayoutKind.Auto, Size = 32)]
struct EmptyAuto { }

[StructLayout(LayoutKind.Auto, Size = 32)]
struct NonEmptyAuto { public int X; }
