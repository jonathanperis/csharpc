// Regression test for wasm32 EH lowering (landing-pad PHI edge removal, nonnull/noundef/returned
// attribute stripping on throwing functions), conservative GC root spilling across Pointer/Span/
// PtrToInt-derived values, and 32-bit size_t array allocation overflow in new_array.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

record struct B64(long A, long B, long C, long D, long E, long F, long G, long H);
record struct B512(B64 A, B64 B, B64 C, B64 D, B64 E, B64 F, B64 G, B64 H);
record struct B4K(B512 A, B512 B, B512 C, B512 D, B512 E, B512 F, B512 G, B512 H);
record struct Block16K(B4K A, B4K B, B4K C, B4K D);

class Animal { public virtual string Kind => "animal"; }
class Dog : Animal { public override string Kind => "dog"; }
class Cat : Animal { public override string Kind => "cat"; }

static class WasmSoundnessTest
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int NonThrowingLeaf(int x) => x * 3 + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Dog CastToDog(object o) => (Dog)o;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int UnboxInt(object? o) => (int)o!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IEnumerable<Animal> CastCovariant(object o) => (IEnumerable<Animal>)o;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int TryWithNonThrowingAndThrowingInvokes(bool fail)
    {
        // Mixes a non-throwing call and a throwing call in the same try block so the landing pad
        // receives state across multiple paths, exercising non-throwing invoke PHI edge removal.
        int acc = 0;
        try
        {
            acc = NonThrowingLeaf(10);
            if (fail)
            {
                acc += CastToDog(new Cat()).Kind.Length;
            }
            else
            {
                acc += CastToDog(new Dog()).Kind.Length;
            }
        }
        catch (InvalidCastException)
        {
            acc += 100;
        }
        finally
        {
            acc += 1;
        }
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Span<byte> MakeSpan(int seed)
    {
        var arr = new byte[32];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = (byte)((seed * 17 + i * 5) & 0xFF);
        return arr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AllocateGarbageAndCollect(int round)
    {
        var keep = new byte[64][];
        for (int i = 0; i < keep.Length; i++)
        {
            var b = new byte[256];
            b[0] = (byte)(round ^ i);
            b[255] = (byte)(round + i);
            keep[i] = b;
        }
        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CopySpanAcrossGc(ref Span<byte> src, ref Span<byte> dst, int round)
    {
        // Load a Span<byte> ({ ptr, i32 } on wasm32) into a local, trigger GC, then store it back.
        Span<byte> local = src;
        AllocateGarbageAndCollect(round);
        dst = local;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ReadSpanAndInteriorRefAcrossGc(int round)
    {
        Span<byte> s = MakeSpan(round);
        Span<byte> copied = default;
        CopySpanAcrossGc(ref s, ref copied, round);

        // Hold an interior reference derived via offset arithmetic across a GC cycle.
        ref byte mid = ref Unsafe.Add(ref MemoryMarshal.GetReference(copied), 13);
        AllocateGarbageAndCollect(round + 1);
        return copied[0] + mid + copied[31];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int AllocateNegative(int n) => new int[n].Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int AllocateOverMax(int n) => new byte[n].Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int AllocateWrapStruct(int n) => new Block16K[n].Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int AllocateWrapInt(int n) => new int[n].Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int AllocateWrapLong(int n) => new long[n].Length;

    public static void Main()
    {
        // 1. EH propagation through castclass (noundef + returned), unbox (nonnull), variant casts,
        //    and try blocks mixing non-throwing and throwing invokes.
        Console.WriteLine($"try_ok={TryWithNonThrowingAndThrowingInvokes(false)}");
        Console.WriteLine($"try_fail={TryWithNonThrowingAndThrowingInvokes(true)}");

        try { _ = UnboxInt("not-an-int"); Console.WriteLine("unbox_bad=NO_THROW"); }
        catch (InvalidCastException) { Console.WriteLine("unbox_bad=InvalidCastException"); }

        try { _ = UnboxInt(null); Console.WriteLine("unbox_null=NO_THROW"); }
        catch (NullReferenceException) { Console.WriteLine("unbox_null=NullReferenceException"); }

        Console.WriteLine($"unbox_ok={UnboxInt(42)}");

        var dogs = new List<Dog> { new Dog() };
        Console.WriteLine($"cov_ok={CastCovariant(dogs) is IEnumerable<Animal>}");
        try { _ = CastCovariant(new List<int>()); Console.WriteLine("cov_bad=NO_THROW"); }
        catch (InvalidCastException) { Console.WriteLine("cov_bad=InvalidCastException"); }

        // 2. Span<T> and interior reference liveness across GC.
        long spanSum = 0;
        for (int r = 0; r < 40; r++)
            spanSum += ReadSpanAndInteriorRefAcrossGc(r);
        Console.WriteLine($"span_sum={spanSum}");

        // 3. Array allocation overflow checks (including 32-bit size_t wrap).
        try { _ = AllocateNegative(-1); Console.WriteLine("neg=NO_THROW"); }
        catch (OverflowException) { Console.WriteLine("neg=OverflowException"); }

        try { _ = AllocateOverMax(0x7FFFFFC8); Console.WriteLine("over_max=NO_THROW"); }
        catch (Exception e) { Console.WriteLine($"over_max={e.GetType().Name}"); }

        // On 32-bit targets (wasm32), verify arrays whose byte size wraps 32-bit size_t
        // (on 64-bit targets these do not wrap size_t and macOS ARM64 calloc can lazily reserve 16 TiB).
        if (IntPtr.Size == 4)
        {
            try { var len = AllocateWrapStruct(0x40000001); Console.WriteLine($"BUG wrap_struct={len}"); }
            catch (Exception e) { if (e.GetType().Name != "OutOfMemoryException") Console.WriteLine($"BUG wrap_struct={e.GetType().Name}"); }

            try { var len = AllocateWrapInt(0x40000001); Console.WriteLine($"BUG wrap_int={len}"); }
            catch (Exception e) { if (e.GetType().Name != "OutOfMemoryException") Console.WriteLine($"BUG wrap_int={e.GetType().Name}"); }

            try { var len = AllocateWrapLong(0x20000001); Console.WriteLine($"BUG wrap_long={len}"); }
            catch (Exception e) { if (e.GetType().Name != "OutOfMemoryException") Console.WriteLine($"BUG wrap_long={e.GetType().Name}"); }
        }
    }
}
