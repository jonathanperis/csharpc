#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

class CovBase { }
class CovSub : CovBase { }

class AccessorTarget
{
    public int Pick(int x) => x + 10;
    public int Pick(ref int x) { x += 20; return x; }
    public string Pick(int x, bool flag) => flag ? $"T:{x}" : $"F:{x}";
    public int Value;
    public AccessorTarget(int x) { Value = x; }
    public AccessorTarget(ref int x) { Value = x * 2; x += 5; }
}

static class AccessorLib
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Pick")]
    public static extern int PickVal(AccessorTarget t, int x);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Pick")]
    public static extern int PickRef(AccessorTarget t, ref int x);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    public static extern AccessorTarget NewVal(int x);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    public static extern AccessorTarget NewRef(ref int x);
}

static class GenericHelper<T> where T : class
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AssignTernary(bool pickArray, CovBase[] arr, CovBase single, CovBase val)
    {
        (pickArray ? ref arr[0] : ref single) = val;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static T[] CloneArr(T[] arr) => (T[])arr.Clone();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Len(T[] arr) => arr.GetLength(0) + arr.GetUpperBound(0) + arr.GetLowerBound(0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static T ReadPtr(ReadOnlySpan<T> s) => s[^1];
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static IntPtr ZeroPtr() => IntPtr.Zero;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IntPtr NonZeroPtr() => (IntPtr)1;

    static unsafe void Main()
    {
        // 1. Mixed covariant array / non-array ternary lvalue capture (P0-11)
        CovBase[] subArr = new CovSub[1];
        CovBase single = new CovBase();
        GenericHelper<CovBase>.AssignTernary(false, subArr, single, new CovBase());
        Console.WriteLine("cov-non-arr:ok");
        try
        {
            GenericHelper<CovBase>.AssignTernary(true, subArr, single, new CovBase());
            Console.WriteLine("cov-arr:no-throw");
        }
        catch (ArrayTypeMismatchException)
        {
            Console.WriteLine("cov-arr:mismatch");
        }
        // Nested ternary capture in BranchValue / expression
        CovBase[] arr2 = new CovSub[1];
        CovBase s2 = new CovBase();
        bool cond = false;
        ref CovBase target = ref (cond ? ref arr2[0] : ref s2);
        target = new CovBase();
        Console.WriteLine("cov-nested:ok");

        // 2. [UnsafeAccessor] RefKind overload disambiguation (P0-19)
        var acc = AccessorLib.NewVal(7);
        int r = 7;
        var accRef = AccessorLib.NewRef(ref r);
        int p = 3;
        Console.WriteLine($"acc:{acc.Value}|{accRef.Value}|{r}|{AccessorLib.PickVal(acc, 5)}|{AccessorLib.PickRef(acc, ref p)}|{p}");

        // 3. new string(char*/sbyte*, int, int) null pointer oracle parity (P0-21)
        try { _ = new string((char*)null, 0, 1); Console.WriteLine("char-null:ok"); }
        catch (Exception e) { Console.WriteLine($"char-null:{e.GetType().Name}|{(e as ArgumentException)?.ParamName}"); }
        try { _ = new string((sbyte*)null, 0, 1); Console.WriteLine("sbyte-null:ok"); }
        catch (Exception e) { Console.WriteLine($"sbyte-null:{e.GetType().Name}|{(e as ArgumentException)?.ParamName}"); }
        Console.WriteLine($"empty-null:{new string((char*)null, 0, 0).Length}|{new string((sbyte*)null, 0, 0).Length}");

        // 4. Marshal.DestroyStructure null check order (MarshalLayout.cs:423)
        try { Marshal.DestroyStructure(ZeroPtr(), null!); Console.WriteLine("ds0:ok"); }
        catch (Exception e) { Console.WriteLine($"ds0:{e.GetType().Name}|{(e as ArgumentException)?.ParamName}"); }
        try { Marshal.DestroyStructure(NonZeroPtr(), null!); Console.WriteLine("ds1:ok"); }
        catch (Exception e) { Console.WriteLine($"ds1:{e.GetType().Name}|{(e as ArgumentException)?.ParamName}"); }

        // 5. Generic substitution paths (P0-20)
        string[] strs = ["a", "b", "c"];
        var cloned = GenericHelper<string>.CloneArr(strs);
        Console.WriteLine($"gen:{cloned.Length}|{GenericHelper<string>.Len(strs)}|{GenericHelper<string>.ReadPtr(strs)}");

        // 6. Dynamic site key stability (P0-22)
        dynamic d = 21;
        Console.WriteLine($"dyn:{d + 21}");
    }
}
