using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

// Regression and differential test for:
// 1. HeapToStack Invoke promotion (try/using/foreach) + landingpad PHI cleanup + nursery safety
// 2. HoldsNoReferences / IsReferenceOrContainsReferences for unmanaged structs & open generics
// 3. Static struct field writes (ConstantExpr GEP barrier elision)
// 4. Integer Vector128 Min/Max/Abs/Clamp intrinsics + Sse41 TestZ/TestC/TestNotZAndNotC + BitOperations
// 5. IL feature-switch folding (IsReferenceOrContainsReferences<T>, Vector<T>.IsSupported, Type.GetTypeCode, switch)

static class Program
{
    private sealed class Box
    {
        public int Value;
        public string? Label;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void SetLabel(string label) => Label = label;
    }

    private sealed class CountingDisposable : IDisposable
    {
        public int Value;
        public static int DisposedCount;
        public void Dispose() => DisposedCount += Value;
    }

    private struct StaticPair
    {
        public string? First;
        public string? Second;
    }

    private struct UnmanagedQuad
    {
        public long A;
        public int B;
        public short C;
        public byte D;
    }

    private struct MixedPair
    {
        public int Id;
        public string? Tag;
    }

    private static StaticPair s_pair;
    private static Box? s_escaped;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadBox(Box b) => b.Value * 3 + (b.Label?.Length ?? 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MutateBox(Box b, string label, int delta)
    {
        b.Label = label;
        b.Value += delta;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int MaybeThrow(int x, bool fail)
    {
        if (fail) throw new InvalidOperationException("boom-" + x);
        return x + 1;
    }

    // Multiple non-escaping allocations inside try/catch/finally sharing a landingpad.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TryAllocMulti(bool failFirst, bool failSecond)
    {
        int acc = 0;
        try
        {
            var a = new Box { Value = 10, Label = "alpha" };
            acc += ReadBox(a);
            acc += MaybeThrow(a.Value, failFirst);
            var b = new Box { Value = 20, Label = "beta" };
            acc += ReadBox(b);
            acc += MaybeThrow(b.Value, failSecond);
        }
        catch (InvalidOperationException ex)
        {
            acc += ex.Message.Length * 100;
        }
        finally
        {
            acc += 7;
        }
        return acc;
    }

    // Non-escaping allocations inside a loop with try + using + non-inlined mutation (nursery check).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopTryUsing(int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++)
        {
            using var d = new CountingDisposable { Value = i + 1 };
            try
            {
                var b = new Box();
                // Must be freshly zeroed on every loop iteration.
                if (b.Value != 0 || b.Label is not null) return -999;
                b.Value = i;
                MutateBox(b, "v" + i, 5);
                if (i == 3) MaybeThrow(i, true);
                sum += ReadBox(b);
            }
            catch (InvalidOperationException)
            {
                sum += 1000;
            }
        }
        return sum;
    }

    // Escaping allocation inside try MUST NOT be stack-promoted.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Box TryEscape(int v, string s)
    {
        Box b;
        try
        {
            b = new Box { Value = v, Label = s };
            s_escaped = b;
            MaybeThrow(v, false);
        }
        catch (InvalidOperationException)
        {
            b = new Box { Value = -1 };
        }
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string DescribeType<T>()
    {
        bool hasRef = RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        bool vecSup = Vector<T>.IsSupported;
        TypeCode tc = Type.GetTypeCode(typeof(T));
        string sw = tc switch
        {
            TypeCode.Int32 => "i32",
            TypeCode.String => "str",
            TypeCode.DateTime => "dt",
            TypeCode.DBNull => "dbnull",
            TypeCode.Object => "obj",
            _ => "other:" + tc,
        };
        return $"{hasRef},{vecSup},{tc},{sw}";
    }

    // Non-escaping allocation passed to a non-inlined instance method (nocapture `this` executing csrt_gc_write under --gc-nursery).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TryNocaptureBarrier(int n)
    {
        int total = 0;
        for (int i = 0; i < n; i++)
        {
            try
            {
                var b = new Box { Value = i };
                b.SetLabel("nc" + i);
                total += ReadBox(b);
            }
            catch (InvalidOperationException)
            {
                total--;
            }
        }
        return total;
    }

    private static void TestHeapToStackInvoke()
    {
        Console.WriteLine($"try0={TryAllocMulti(false, false)}");
        Console.WriteLine($"try1={TryAllocMulti(true, false)}");
        Console.WriteLine($"try2={TryAllocMulti(false, true)}");
        CountingDisposable.DisposedCount = 0;
        int loopSum = LoopTryUsing(6);
        Console.WriteLine($"loop={loopSum},disposed={CountingDisposable.DisposedCount}");
        Console.WriteLine($"nc={TryNocaptureBarrier(5)}");
        var esc = TryEscape(42, "kept");
        GC.Collect();
        Console.WriteLine($"esc={esc.Value}:{esc.Label},same={ReferenceEquals(esc, s_escaped)}");
    }

    private static void TestUnmanagedArraysAndStaticBarriers()
    {
        var guids = new Guid[64];
        var halves = new Half[64];
        var i128s = new Int128[32];
        var u128s = new UInt128[32];
        var vecs = new Vector128<int>[32];
        var quads = new UnmanagedQuad[32];
        var mixed = new MixedPair[16];

        for (int i = 0; i < 64; i++)
        {
            guids[i] = new Guid(i, (short)(i + 1), (short)(i + 2), 1, 2, 3, 4, 5, 6, 7, (byte)i);
            halves[i] = (Half)(i * 0.5f);
        }
        for (int i = 0; i < 32; i++)
        {
            i128s[i] = new Int128((ulong)i, (ulong)(i * 17 + 3));
            u128s[i] = new UInt128((ulong)(i + 1), (ulong)(i * 31 + 7));
            vecs[i] = Vector128.Create(i, i + 1, i + 2, i + 3);
            quads[i] = new UnmanagedQuad { A = i * 100L, B = i, C = (short)(i - 10), D = (byte)i };
        }
        for (int i = 0; i < 16; i++)
            mixed[i] = new MixedPair { Id = i, Tag = "m" + i };

        s_pair.First = "first-" + mixed[3].Tag;
        s_pair.Second = "second-" + mixed[7].Tag;

        // Allocate churn to trigger GC and verify arrays + static struct fields survive.
        for (int c = 0; c < 500; c++) _ = new object[8];
        GC.Collect();

        Console.WriteLine($"guid={guids[17]}");
        Console.WriteLine($"half={(float)halves[11]:F1}");
        Console.WriteLine($"i128={i128s[5]},u128={u128s[5]}");
        Console.WriteLine($"vec={vecs[4].GetElement(0)},{vecs[4].GetElement(3)}");
        Console.WriteLine($"quad={quads[9].A},{quads[9].B},{quads[9].C},{quads[9].D}");
        Console.WriteLine($"mixed={mixed[12].Id}:{mixed[12].Tag}");
        Console.WriteLine($"static={s_pair.First}|{s_pair.Second}");
    }

    private static void TestIntegerSimd()
    {
        var sbA = Vector128.Create(sbyte.MinValue, (sbyte)-5, (sbyte)0, (sbyte)5, (sbyte)127, (sbyte)-127, (sbyte)-1, (sbyte)1,
            sbyte.MinValue, (sbyte)42, (sbyte)-42, (sbyte)10, (sbyte)-10, (sbyte)100, (sbyte)-100, (sbyte)0);
        var sbB = Vector128.Create((sbyte)0, (sbyte)-10, (sbyte)1, (sbyte)3, (sbyte)126, (sbyte)-128, (sbyte)1, (sbyte)-1,
            (sbyte)127, (sbyte)40, (sbyte)-40, (sbyte)20, (sbyte)-20, (sbyte)50, (sbyte)-50, (sbyte)-1);
        var sbMin = Vector128.Min(sbA, sbB);
        var sbMax = Vector128.Max(sbA, sbB);
        var sbAbs = Vector128.Abs(sbA);
        var sbClamp = Vector128.Clamp(sbA, Vector128.Create((sbyte)-50), Vector128.Create((sbyte)50));
        Console.WriteLine($"sb: min={sbMin.GetElement(0)},{sbMin.GetElement(5)} max={sbMax.GetElement(0)},{sbMax.GetElement(4)} abs={sbAbs.GetElement(0)},{sbAbs.GetElement(1)},{sbAbs.GetElement(5)} clamp={sbClamp.GetElement(0)},{sbClamp.GetElement(4)},{sbClamp.GetElement(9)}");

        var bA = Vector128.Create((byte)0, (byte)1, (byte)128, (byte)255, (byte)50, (byte)200, (byte)10, (byte)250,
            (byte)0, (byte)1, (byte)2, (byte)3, (byte)4, (byte)5, (byte)6, (byte)7);
        var bB = Vector128.Create((byte)1, (byte)0, (byte)127, (byte)254, (byte)100, (byte)100, (byte)20, (byte)200,
            (byte)7, (byte)6, (byte)5, (byte)4, (byte)3, (byte)2, (byte)1, (byte)0);
        var bMin = Vector128.Min(bA, bB);
        var bMax = Vector128.Max(bA, bB);
        var bAbs = Vector128.Abs(bA);
        var bClamp = Vector128.Clamp(bA, Vector128.Create((byte)20), Vector128.Create((byte)200));
        Console.WriteLine($"b: min={bMin.GetElement(2)},{bMin.GetElement(3)} max={bMax.GetElement(2)},{bMax.GetElement(3)} abs={bAbs.GetElement(3)} clamp={bClamp.GetElement(0)},{bClamp.GetElement(3)},{bClamp.GetElement(4)}");

        var iA = Vector128.Create(int.MinValue, -100, 0, int.MaxValue);
        var iB = Vector128.Create(-1, 50, -1, 100);
        var iMin = Vector128.Min(iA, iB);
        var iMax = Vector128.Max(iA, iB);
        var iMinN = Vector128.MinNative(iA, iB);
        var iMaxN = Vector128.MaxNative(iA, iB);
        var iMinNum = Vector128.MinNumber(iA, iB);
        var iMaxNum = Vector128.MaxNumber(iA, iB);
        var iAbs = Vector128.Abs(iA);
        var iClamp = Vector128.Clamp(iA, Vector128.Create(-50), Vector128.Create(50));
        var iClampN = Vector128.ClampNative(iA, Vector128.Create(-50), Vector128.Create(50));
        Console.WriteLine($"i32: min={iMin.GetElement(0)},{iMin.GetElement(1)},{iMin.GetElement(2)},{iMin.GetElement(3)}");
        Console.WriteLine($"i32: max={iMax.GetElement(0)},{iMax.GetElement(1)},{iMax.GetElement(2)},{iMax.GetElement(3)}");
        Console.WriteLine($"i32: native={iMinN.Equals(iMin)},{iMaxN.Equals(iMax)},{iMinNum.Equals(iMin)},{iMaxNum.Equals(iMax)},{iClampN.Equals(iClamp)}");
        Console.WriteLine($"i32: abs={iAbs.GetElement(0)},{iAbs.GetElement(1)},{iAbs.GetElement(2)},{iAbs.GetElement(3)}");
        Console.WriteLine($"i32: clamp={iClamp.GetElement(0)},{iClamp.GetElement(1)},{iClamp.GetElement(2)},{iClamp.GetElement(3)}");

        var uA = Vector128.Create(0u, 10u, 0x80000000u, uint.MaxValue);
        var uB = Vector128.Create(1u, 5u, 0x7FFFFFFFu, 100u);
        var uMin = Vector128.Min(uA, uB);
        var uMax = Vector128.Max(uA, uB);
        var uClamp = Vector128.Clamp(uA, Vector128.Create(5u), Vector128.Create(0x90000000u));
        Console.WriteLine($"u32: min={uMin.GetElement(0)},{uMin.GetElement(2)},{uMin.GetElement(3)} max={uMax.GetElement(0)},{uMax.GetElement(2)},{uMax.GetElement(3)} clamp={uClamp.GetElement(0)},{uClamp.GetElement(2)},{uClamp.GetElement(3)}");

        var lA = Vector128.Create(long.MinValue, 42L);
        var lB = Vector128.Create(-1L, -42L);
        var lAbs = Vector128.Abs(lA);
        var lMin = Vector128.Min(lA, lB);
        var lMax = Vector128.Max(lA, lB);
        Console.WriteLine($"i64: min={lMin.GetElement(0)},{lMin.GetElement(1)} max={lMax.GetElement(0)},{lMax.GetElement(1)} abs={lAbs.GetElement(0)},{lAbs.GetElement(1)}");

        var ulA = Vector128.Create(ulong.MaxValue, 0UL);
        var ulB = Vector128.Create(1UL, 10UL);
        Console.WriteLine($"u64: min={Vector128.Min(ulA, ulB).GetElement(0)},{Vector128.Min(ulA, ulB).GetElement(1)} max={Vector128.Max(ulA, ulB).GetElement(0)},{Vector128.Max(ulA, ulB).GetElement(1)}");
    }

    private static (bool Z, bool C, bool NZC) PTest(Vector128<byte> left, Vector128<byte> right)
    {
        if (Sse41.IsSupported)
            return (Sse41.TestZ(left, right), Sse41.TestC(left, right), Sse41.TestNotZAndNotC(left, right));
        bool z = (left & right).Equals(Vector128<byte>.Zero);
        bool c = (~left & right).Equals(Vector128<byte>.Zero);
        return (z, c, !z && !c);
    }

    private static void TestSse41AndBitOps()
    {
        var zero = Vector128<byte>.Zero;
        var ones = Vector128<byte>.AllBitsSet;
        var low = Vector128.Create((byte)0x0F);
        var high = Vector128.Create((byte)0xF0);
        var mid = Vector128.Create((byte)0x3C);

        // Asymmetric inputs verify TestC(left, right) tests (~left & right) == 0, not (~right & left).
        var cases = new (string Name, Vector128<byte> L, Vector128<byte> R)[]
        {
            ("zero,zero", zero, zero),
            ("low,high", low, high),
            ("ones,low", ones, low),
            ("low,ones", low, ones),
            ("low,mid", low, mid),
            ("low,low", low, low),
        };
        foreach (var (name, l, r) in cases)
        {
            var (z, c, nzc) = PTest(l, r);
            Console.WriteLine($"ptest[{name}]={z},{c},{nzc}");
        }

        // Cross-arch BitOperations (exercises X86Base.BitScanForward/Reverse on x64).
        uint[] u32s = [0u, 1u, 2u, 0x80u, 0x80000000u, uint.MaxValue];
        foreach (var v in u32s)
            Console.WriteLine($"bo32[{v:X}]={BitOperations.TrailingZeroCount(v)},{BitOperations.Log2(v)}");
        ulong[] u64s = [0UL, 1UL, 1UL << 33, 1UL << 63, ulong.MaxValue];
        foreach (var v in u64s)
            Console.WriteLine($"bo64[{v:X}]={BitOperations.TrailingZeroCount(v)},{BitOperations.Log2(v)}");
    }

    private static void TestFeatureSwitchesAndCollections()
    {
        Console.WriteLine($"t[int]={DescribeType<int>()}");
        Console.WriteLine($"t[Guid]={DescribeType<Guid>()}");
        Console.WriteLine($"t[Half]={DescribeType<Half>()}");
        Console.WriteLine($"t[Int128]={DescribeType<Int128>()}");
        Console.WriteLine($"t[V128]={DescribeType<Vector128<int>>()}");
        Console.WriteLine($"t[string]={DescribeType<string>()}");
        Console.WriteLine($"t[object]={DescribeType<object>()}");
        Console.WriteLine($"t[DBNull]={DescribeType<DBNull>()}");
        Console.WriteLine($"t[DateTime]={DescribeType<DateTime>()}");
        Console.WriteLine($"t[KvpII]={DescribeType<KeyValuePair<int, int>>()}");
        Console.WriteLine($"t[KvpIS]={DescribeType<KeyValuePair<int, string>>()}");
        Console.WriteLine($"t[MemI]={DescribeType<Memory<int>>()}");
        Console.WriteLine($"spanRef={RuntimeHelpers.IsReferenceOrContainsReferences<Span<int>>()}");

        var cdInt = new ConcurrentDictionary<string, int>();
        cdInt["a"] = 10;
        cdInt["b"] = 20;
        var cdStr = new ConcurrentDictionary<int, string>();
        cdStr[1] = "one";
        cdStr[2] = "two";
        var list = new List<Guid> { Guid.Empty, new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11) };
        Console.WriteLine($"cd={cdInt["a"] + cdInt["b"]},{cdStr[1]}+{cdStr[2]},list={list.Count},{list[1]}");
    }

    public static void Main()
    {
        TestHeapToStackInvoke();
        TestUnmanagedArraysAndStaticBarriers();
        TestIntegerSimd();
        TestSse41AndBitOps();
        TestFeatureSwitchesAndCollections();
    }
}
