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
        return 0;
    }
}
