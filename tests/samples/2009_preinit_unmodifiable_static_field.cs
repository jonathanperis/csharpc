using System;
using System.Runtime.CompilerServices;

// Compile-time .cctor preinitialization for effectively-readonly static fields and negative soundness cases:
// - unmodifiable non-readonly static field read via a [NoInlining] helper into a preinited type
// - transitive preinit chain
// - static field modified in another method or via ref (ldsflda) must invalidate dependent preinit
// - throwing .cctor must fall back cleanly to TypeInitializationException
class Program
{
    static class UnmodifiedSource
    {
        public static int Value = 42;
    }

    class Helper
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Grab() => UnmodifiedSource.Value;
    }

    static class PreinitedFromHelper
    {
        public static int Value = new Helper().Grab();
    }

    static class ChainA { public static int X = 10; }
    static class ChainB { public static int Y = ChainA.X + 5; }
    static class ChainC { public static int Z = ChainB.Y * 2; }

    static class MutatedSource
    {
        public static int Value = 1;
    }

    static class DependentOnMutated
    {
        public static int Snapshot = MutatedSource.Value;
    }

    static class RefMutatedSource
    {
        public static int Value = 2;
    }

    static class DependentOnRefMutated
    {
        public static int Snapshot = RefMutatedSource.Value;
    }

    static class ThrowingInit
    {
        public static int Value = Fail();
        static int Fail() => throw new InvalidOperationException("boom");
    }

    static class LiteralEquality
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string LitA() => "same-lit";

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string LitB() => "same-lit";

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string LitOther() => "other-lit";

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool BranchEq()
        {
            if ((object)LitA() != (object)LitB()) return false;
            return (object)LitA() == (object)LitB();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool BranchNeq()
        {
            if ((object)LitA() == (object)LitOther()) return false;
            return true;
        }

        public static bool EqResult = BranchEq();
        public static bool NeqResult = BranchNeq();
    }

    static class NativeIntOps
    {
        public static volatile nint MinI32Runtime = int.MinValue;
        public static volatile nint ZeroRuntime = 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        static nint PureId(nint v) => v;

        public static nint NegMinI32 = -PureId(int.MinValue);
        public static nint NotZero = ~PureId(0);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static nint RuntimeNeg(nint v) => -v;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static nint RuntimeNot(nint v) => ~v;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Bump(ref int slot, int next) => slot = next;

    static int Main()
    {
        Console.WriteLine($"preinited={PreinitedFromHelper.Value}");
        Console.WriteLine($"chain={ChainA.X},{ChainB.Y},{ChainC.Z}");

        // Direct static write before DependentOnMutated initializes must invalidate preinit.
        MutatedSource.Value = 99;
        Console.WriteLine($"mutated={DependentOnMutated.Snapshot}");

        // Static field address-take (ldsflda) before DependentOnRefMutated initializes must invalidate preinit.
        Bump(ref RefMutatedSource.Value, 123);
        Console.WriteLine($"ref-mutated={DependentOnRefMutated.Snapshot}");

        // Throwing .cctor must still throw TypeInitializationException wrapping InvalidOperationException.
        try
        {
            _ = ThrowingInit.Value;
            Console.WriteLine("throw=none");
        }
        catch (TypeInitializationException ex)
        {
            Console.WriteLine($"throw={ex.InnerException?.GetType().Name}:{ex.InnerException?.Message}");
        }

        Console.WriteLine($"lit-eq={LiteralEquality.EqResult},{LiteralEquality.NeqResult}");
        bool nintOk = NativeIntOps.NegMinI32 == NativeIntOps.RuntimeNeg(NativeIntOps.MinI32Runtime)
            && NativeIntOps.NotZero == NativeIntOps.RuntimeNot(NativeIntOps.ZeroRuntime);
        Console.WriteLine($"nint={nintOk}");
        return 0;
    }
}
