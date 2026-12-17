using System;
using System.Reflection;
using System.Runtime.CompilerServices;

// Compile-time .cctor preinitialization with frozen class instances and negative soundness cases:
// - unmodifiable class & get-only auto-property singletons (including nested frozen object, ToString, GetHashCode, lock, GC)
// - instance field mutation, init property write outside .ctor, GetFields()/SetValue reflection, and inherited base-field
//   mutation all invalidate freezing and run the real .cctor at runtime without faulting on read-only memory
class Program
{
    static int s_cctorTrace;

    class Inner
    {
        public readonly string Tag = "inner";
        public readonly int Code = 7;
    }

    class FrozenPlain
    {
        public object? Field;
        public readonly Inner Child = new Inner();
        public static FrozenPlain Instance = new FrozenPlain();
        static FrozenPlain() => new TempHelper().Touch();
    }

    class FrozenProperty
    {
        public object? Field { get; }
        public static FrozenProperty Instance = new FrozenProperty();
        static FrozenProperty() => new TempHelper().Touch();
    }

    class TempHelper
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Touch() { }
    }

    class MutatedInstance
    {
        public object? Field;
        public static MutatedInstance Instance = new MutatedInstance();
        static MutatedInstance() => s_cctorTrace |= 1;
    }

    class InitOnlyInstance
    {
        public object? Field { get; init; }
        public static InitOnlyInstance Instance = new InitOnlyInstance();
        static InitOnlyInstance() => s_cctorTrace |= 2;
    }

    class ReflectedInstance
    {
        public object? Field;
        public static ReflectedInstance Instance = new ReflectedInstance();
        static ReflectedInstance() => s_cctorTrace |= 4;
    }

    class BaseMutated
    {
        public string? BaseField;
    }

    class DerivedMutated : BaseMutated
    {
        public static DerivedMutated Instance = new DerivedMutated();
        static DerivedMutated() => s_cctorTrace |= 8;
    }

    static class FrozenAlias
    {
        public static FrozenPlain Same = FrozenPlain.Instance;
        public static Inner SameChild = FrozenPlain.Instance.Child;
    }

    class SharedTarget
    {
        public int X = 10;
        public static SharedTarget Instance = new SharedTarget();
    }

    static class MutatesSharedInCctor
    {
        public static int After = Init();
        static int Init()
        {
            SharedTarget.Instance.X = 77;
            return SharedTarget.Instance.X;
        }
    }

    static int Main()
    {
        // Frozen singletons: ToString, nested fields, GetHashCode stability, lock, and GC survival.
        var f1 = FrozenPlain.Instance;
        var f2 = FrozenProperty.Instance;
        int h1 = f1.GetHashCode();
        lock (f1)
        {
            GC.Collect();
            Console.WriteLine($"frozen={f1.GetType().Name}:{f1.Child.Tag}:{f1.Child.Code}:{f1.Field == null}:{h1 == f1.GetHashCode()}");
            Console.WriteLine($"frozen-prop={f2.GetType().Name}:{f2.Field == null}");
        }

        // Negative cases: all four must NOT remain frozen in .rodata and must execute their .cctor.
        MutatedInstance.Instance.Field = "updated";
        Console.WriteLine($"mutated={MutatedInstance.Instance.Field}");

        var withInit = new InitOnlyInstance { Field = "init-val" };
        Console.WriteLine($"init={InitOnlyInstance.Instance.Field == null}:{withInit.Field}");

        var fields = typeof(ReflectedInstance).GetFields(BindingFlags.Public | BindingFlags.Instance);
        fields[0].SetValue(ReflectedInstance.Instance, "via-reflection");
        Console.WriteLine($"reflected={fields.Length}:{ReflectedInstance.Instance.Field}");

        ((BaseMutated)DerivedMutated.Instance).BaseField = "base-updated";
        Console.WriteLine($"derived={DerivedMutated.Instance.BaseField}");

        Console.WriteLine($"alias={ReferenceEquals(FrozenAlias.Same, FrozenPlain.Instance)},{ReferenceEquals(FrozenAlias.SameChild, FrozenPlain.Instance.Child)}");
        var st = SharedTarget.Instance;
        Console.WriteLine($"shared-before={st.X}");
        Console.WriteLine($"mutates-shared={MutatesSharedInCctor.After},{st.X}");

        Console.WriteLine($"trace={s_cctorTrace}");
        return 0;
    }
}
