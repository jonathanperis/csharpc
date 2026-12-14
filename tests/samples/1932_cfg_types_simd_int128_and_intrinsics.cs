#:property AllowUnsafeBlocks=true
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;

static class Program
{
    [Flags]
    enum FlagsA : int { None = 0, A = 1, B = 2 }

    [Flags]
    enum FlagsB : int { None = 0, X = 1 }

    [Flags]
    enum FlagsLong : long { None = 0, L = 1 }

    interface IWithDim
    {
        int Value { get; }
        string Greet() => $"dim:{Value}";
        string ToString();
    }

    interface IWithDimOverride : IWithDim
    {
        string IWithDim.Greet() => $"dim2:{Value}";
    }

    struct DimStruct : IWithDim
    {
        public int Value { get; set; }
    }

    struct DimStructOverride : IWithDimOverride
    {
        public int Value { get; set; }
        public override string ToString() => $"custom:{Value}";
    }

    class NonAlignedVec
    {
        public int Pad;
        public Vector4 V;
        public Quaternion Q;
        public Plane P;
    }

    class Outer<T>
    {
        public class Inner<U>
        {
            public T? A;
            public U? B;
            public string Describe() => $"{A}:{B}";
        }
    }

    struct BoxedVec
    {
        public Vector128<int> V;
        public override bool Equals(object? o) => o is BoxedVec other && V.Equals(other.V);
        public override int GetHashCode() => V.GetElement(0);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SmallPair
    {
        public int X;
        public int Y;
    }

    [return: MarshalAs(UnmanagedType.I1)]
    delegate bool StructI1Callback(SmallPair p, [MarshalAs(UnmanagedType.I1)] bool flag);

    [return: MarshalAs(UnmanagedType.U1)]
    delegate bool StructU1Callback(SmallPair p, [MarshalAs(UnmanagedType.U1)] bool flag);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool Truth(bool v) => v;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<Vector128<int>> AsyncVec(Vector128<int> v)
    {
        await Task.Yield();
        return v + Vector128.Create(1, 2, 3, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<Int128> AsyncInt128(Int128 v)
    {
        await Task.Yield();
        return v + 10;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CheckThrows<TEx>(string name, Action action) where TEx : Exception
    {
        try
        {
            action();
            Console.WriteLine($"{name}: no-throw");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{name}: {ex.GetType() == typeof(TEx)} ({ex.GetType().Name})");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static unsafe void TestStringPtrCtor()
    {
        static void Run(string label, char* ptr, int start, int len)
        {
            try
            {
                var s = new string(ptr, start, len);
                Console.WriteLine($"str.{label}: ok \"{s}\"");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"str.{label}: {ex.GetType().Name}");
            }
        }

        char* nullPtr = null;
        fixed (char* ok = "abcdef")
        {
            Run("valid", ok, 1, 3);
            Run("len0", ok, 2, 0);
            Run("neg_start", ok, -1, 2);
            Run("neg_start_len0", ok, -1, 0);
            Run("neg_len", ok, 0, -1);
            Run("null_len0", nullPtr, 0, 0);
            Run("null_start_len0", nullPtr, 3, 0);
            Run("null_len1", nullPtr, 0, 1);
        }

        int step = 0;
        char* GetPtr() { Console.Write($"p{++step},"); return null; }
        int GetStart() { Console.Write($"s{++step},"); return -1; }
        int GetLen() { Console.Write($"l{++step},"); return -1; }
        try { _ = new string(GetPtr(), GetStart(), GetLen()); }
        catch (Exception ex) { Console.WriteLine($"eval:{ex.GetType().Name}"); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static unsafe void TestReverseThunks()
    {
        StructI1Callback cb1 = (p, flag) => flag && p.X + p.Y == 30;
        var fp1 = Marshal.GetFunctionPointerForDelegate(cb1);
        var back1 = Marshal.GetDelegateForFunctionPointer<StructI1Callback>(fp1);
        Console.WriteLine($"rt.i1: {back1(new SmallPair { X = 10, Y = 20 }, true)} {back1(new SmallPair { X = 10, Y = 20 }, false)}");

        StructU1Callback cb2 = (p, flag) => flag && p.X == 5;
        var fp2 = Marshal.GetFunctionPointerForDelegate(cb2);
        var raw2 = (delegate* unmanaged[Cdecl]<SmallPair, byte, byte>)fp2;
        byte rTrue = raw2(new SmallPair { X = 5, Y = 1 }, 1);
        byte rFalse = raw2(new SmallPair { X = 5, Y = 1 }, 0);
        Console.WriteLine($"rt.u1: {rTrue} {rFalse}");
        GC.KeepAlive(cb1);
        GC.KeepAlive(cb2);
    }

    static void Main()
    {
        // 1. EventArgs non-delegate identity & OutOfMemoryException MT
        object empty = EventArgs.Empty;
        object created = new EventArgs();
        Console.WriteLine($"ev.del: {empty is Delegate} {empty is MulticastDelegate} {created is Delegate}");
        Console.WriteLine($"ev.type: {empty is EventArgs} {empty.GetType() == typeof(EventArgs)} {created.GetType() == typeof(EventArgs)}");
        Console.WriteLine($"ev.eq: {EventArgs.Empty.Equals(EventArgs.Empty)} {EventArgs.Empty.Equals(created)} {EventArgs.Empty.GetHashCode() == EventArgs.Empty.GetHashCode()}");
        Console.WriteLine($"ev.str: {EventArgs.Empty}");
        CheckThrows<OutOfMemoryException>("oom.md", () => _ = new int[100000, 100000]);

        // 2. Boxed ValueTuple / Index / Range identity & boxed struct DIMs + object slots
        object boxedTuple = (a: 10, b: 20);
        var asTuple = boxedTuple as (int x, int y)?;
        var unboxedTuple = ((int x, int y))boxedTuple;
        bool isVt = boxedTuple is ValueTuple<int, int> vt && vt.Item1 == 10 && vt.Item2 == 20;
        Console.WriteLine($"tuple: {asTuple is { x: 10, y: 20 }} {unboxedTuple.x == 10 && unboxedTuple.y == 20} {isVt} {boxedTuple.GetType() == typeof((int, int))} {((object)(p: 10, q: 20)).Equals(boxedTuple)}");
        object boxedIdx = ^3;
        object boxedRng = 1..5;
        Console.WriteLine($"idxrng: {boxedIdx.GetType() == typeof(Index)} {boxedIdx is Index i && i.Equals(^3)} {boxedRng.GetType() == typeof(Range)} {boxedRng is Range r && r.Equals(1..5)}");

        IWithDim dim1 = new DimStruct { Value = 7 };
        IWithDim dim2 = new DimStructOverride { Value = 9 };
        Console.WriteLine($"dim: {dim1.Greet()} {dim1.ToString().EndsWith("DimStruct")} {dim2.Greet()} {dim2.ToString()}");

        // 3. Multi-branch lvalue flow captures, covariant arrays, and Unsafe.NullRef
        int a = 1, b = 2;
        (Truth(true) ? ref a : ref b) = 42;
        (Truth(false) ? ref a : ref b) = 99;
        Console.WriteLine($"lval.assign: {a} {b}");
        ref int ra = ref (Truth(true) ? ref a : ref b);
        ra = 100;
        ref int rb = ref (Truth(false) ? ref a : ref b);
        rb = 200;
        Console.WriteLine($"lval.ref: {a} {b}");

        object[] strArr = new string[1];
        object[] objArr = new object[1];
        strArr[0] = Truth(true) ? "ok" : "alt";
        Console.WriteLine($"cov.rhs: {strArr[0]}");
        CheckThrows<ArrayTypeMismatchException>("cov.tern.assign", () => (Truth(true) ? ref strArr[0] : ref objArr[0]) = "x");
        CheckThrows<ArrayTypeMismatchException>("cov.tern.paren", () => (Truth(true) ? ref (strArr[0]) : ref (objArr[0])) = "x");
        CheckThrows<ArrayTypeMismatchException>("cov.tern.ref", () => { ref object ro = ref (Truth(true) ? ref strArr[0] : ref objArr[0]); _ = ro; });
        ref readonly object rro = ref (Truth(true) ? ref strArr[0] : ref objArr[0]);
        Console.WriteLine($"cov.tern.ro: {rro}");
        object localObj = "init";
        for (int iter = 0; iter < 2; iter++)
        {
            if (iter == 0)
                CheckThrows<ArrayTypeMismatchException>("cov.mix.arr", () => (Truth(true) ? ref strArr[0] : ref localObj) = "y");
            else
            {
                (Truth(false) ? ref strArr[0] : ref localObj) = 123;
                Console.WriteLine($"cov.mix.loc: {localObj}");
            }
        }

        int[] heapInt = [100];
        ref int nullRef = ref Unsafe.NullRef<int>();
        Console.WriteLine($"nullref.init: {Unsafe.IsNullRef(ref nullRef)}");
        nullRef = ref heapInt[0];
        Console.WriteLine($"nullref.set: {Unsafe.IsNullRef(ref nullRef)} {nullRef}");
        nullRef = ref Unsafe.NullRef<int>();
        Console.WriteLine($"nullref.reset: {Unsafe.IsNullRef(ref nullRef)}");

        // 4. Alignment: non-16-aligned Vector4/Quaternion/Plane, Box/Unbox, Task<Vector128>, MD array of Vector128, GetArrayDataReference
        var nv = new NonAlignedVec
        {
            Pad = 1,
            V = new Vector4(1f, 2f, 3f, 4f),
            Q = new Quaternion(1f, 2f, 3f, 4f),
            P = new Plane(1f, 0f, 0f, 5f),
        };
        var vsum = nv.V + nv.V;
        Console.WriteLine($"vec4: {vsum.X},{vsum.Y},{vsum.Z},{vsum.W} qdot={Quaternion.Dot(nv.Q, nv.Q)} pdot={Plane.Dot(nv.P, nv.V)}");

        var v128 = Vector128.Create(10, 20, 30, 40);
        object boxedV128 = new BoxedVec { V = v128 };
        var unboxedV128 = ((BoxedVec)boxedV128).V;
        Console.WriteLine($"box.v128: {unboxedV128.GetElement(0)},{unboxedV128.GetElement(1)},{unboxedV128.GetElement(2)},{unboxedV128.GetElement(3)}");

        Int128 big = (Int128)9876543210L * 1000000L;
        object boxedI128 = big;
        Console.WriteLine($"box.i128: {(Int128)boxedI128 == big}");

        var t1 = Task.FromResult(v128).GetAwaiter().GetResult();
        var t2 = AsyncVec(v128).GetAwaiter().GetResult();
        var tcs = new TaskCompletionSource<Vector128<int>>();
        tcs.SetResult(Vector128.Create(5, 6, 7, 8));
        var t3 = tcs.Task.GetAwaiter().GetResult();
        var t4 = AsyncInt128(big).GetAwaiter().GetResult();
        Console.WriteLine($"task.v128: {t1.GetElement(3)} {t2.GetElement(0)},{t2.GetElement(3)} {t3.GetElement(2)} {t4 == big + 10}");

        var md = new Vector128<int>[2, 2, 2];
        for (int i0 = 0; i0 < 2; i0++)
            for (int i1 = 0; i1 < 2; i1++)
                for (int i2 = 0; i2 < 2; i2++)
                    md[i0, i1, i2] = Vector128.Create(i0, i1, i2, i0 * 4 + i1 * 2 + i2);
        Console.WriteLine($"md.v128: {md[0, 0, 0].GetElement(3)} {md[1, 1, 1].GetElement(0)},{md[1, 1, 1].GetElement(3)}");

        var arrV = new[] { Vector128.Create(7, 8, 9, 10), Vector128.Create(11, 12, 13, 14) };
        ref var dataRef = ref MemoryMarshal.GetArrayDataReference(arrV);
        Console.WriteLine($"gadr.v128: {dataRef.GetElement(0)},{dataRef.GetElement(3)}");

        // 5. Int128 / UInt128 checked binary operators
        CheckThrows<OverflowException>("i128.add", () => { Int128 x = Int128.MaxValue; _ = checked(x + Int128.One); });
        CheckThrows<OverflowException>("i128.sub", () => { Int128 x = Int128.MinValue; _ = checked(x - Int128.One); });
        CheckThrows<OverflowException>("i128.mul", () => { Int128 x = Int128.MaxValue; _ = checked(x * (Int128)2); });
        CheckThrows<OverflowException>("i128.mul.min_m1", () => { Int128 x = Int128.MinValue; _ = checked(x * (Int128)(-1)); });
        CheckThrows<OverflowException>("i128.mul.2p127", () => { Int128 a1 = -(Int128.One << 64), b1 = -(Int128.One << 63); _ = checked(a1 * b1); });
        CheckThrows<OverflowException>("i128.div", () => { Int128 x = Int128.MinValue; _ = checked(x / (Int128)(-1)); });
        CheckThrows<OverflowException>("u128.add", () => { UInt128 x = UInt128.MaxValue; _ = checked(x + UInt128.One); });
        CheckThrows<OverflowException>("u128.sub", () => { UInt128 x = UInt128.Zero; _ = checked(x - UInt128.One); });
        CheckThrows<OverflowException>("u128.mul", () => { UInt128 x = UInt128.MaxValue; _ = checked(x * (UInt128)2); });
        CheckThrows<OverflowException>("u128.mul.hi", () => { UInt128 x = UInt128.One << 64; _ = checked(x * x); });
        Console.WriteLine($"i128.ok: {checked((Int128)100 + (Int128)23)} {checked((UInt128)50 * (UInt128)3)} {unchecked(Int128.MaxValue + Int128.One) == Int128.MinValue} {checked(Int128.MinValue * Int128.One) == Int128.MinValue} {checked((-(Int128.One << 64)) * (Int128.One << 63)) == Int128.MinValue} {checked(Int128.MinValue * Int128.Zero) == Int128.Zero} {checked((Int128)(-7) * (Int128)6) == -42}");

        // 6. Enum.HasFlag & new string(char*, int, int)
        Console.WriteLine($"enum.same: {FlagsA.A.HasFlag(FlagsA.A)} {FlagsA.A.HasFlag(FlagsA.B)}");
        CheckThrows<ArgumentException>("enum.diff32", () => _ = FlagsA.A.HasFlag(FlagsB.X));
        CheckThrows<ArgumentException>("enum.diff64", () => _ = FlagsA.A.HasFlag(FlagsLong.L));
        TestStringPtrCtor();

        // 7. DynamicErasure nested generics
        var nested1 = new Outer<int>.Inner<dynamic> { A = 7, B = "hi" };
        var nested2 = new Outer<dynamic>.Inner<int> { A = "yo", B = 9 };
        Console.WriteLine($"dyn: {nested1.Describe()} {nested2.Describe()} {typeof(Outer<int>.Inner<dynamic>) == typeof(Outer<int>.Inner<object>)} {typeof(Outer<dynamic>.Inner<int>) == typeof(Outer<object>.Inner<int>)}");

        // 8. Reverse thunks with struct + [MarshalAs(I1/VariantBool)] bool
        TestReverseThunks();
    }
}
