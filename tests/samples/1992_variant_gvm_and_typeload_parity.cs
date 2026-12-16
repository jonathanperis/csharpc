// Variant generic interface virtual method dispatch, oversized [InlineArray]
// array creation TypeLoadException, Assembly.Load binder parity, and invokable
// method parameter type activation (RuntimeHelpers.Box / Array.CreateInstance).
#nullable disable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

class Program
{
    // 1. Covariant and contravariant generic interface virtual methods.
    interface ICov<out T>
    {
        string Call<U>();
    }

    class CovImpl : ICov<string>
    {
        public string Call<U>() => $"CovImpl<{typeof(U).Name}>";
    }

    interface IContra<in T>
    {
        string Show<U>(T x);
    }

    class Base { }
    class Derived : Base { }

    struct DualImpl : IContra<object>, IContra<Derived>
    {
        public string Show<U>(object x) => $"Object<{typeof(U).Name}>";
        public string Show<U>(Derived x) => $"Derived<{typeof(U).Name}>";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string DispatchCov<T>(ICov<T> target) => target.Call<int>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string DispatchContra<T>(IContra<T> target, T value) => target.Show<string>(value);

    // 2. Oversized value-type (> 65535 bytes) array creation throws TypeLoadException.
    struct S4<T> { public T A, B, C, D; }
    struct S16<T> { public S4<T> A, B, C, D; }
    struct S64<T> { public S16<T> A, B, C, D; }
    struct S256<T> { public S64<T> A, B, C, D; }
    struct S1024<T> { public S256<T> A, B, C, D; }
    struct S4096<T> { public S1024<T> A, B, C, D; }
    struct S16384<T> { public S4096<T> A, B, C, D; }
    struct Huge<T> { public S16384<T> A, B, C, D; }

    public static Array CreateHuge<T>() => new Huge<T>[1];

    // 3. Method parameter types activated for reflection/boxing/Array.CreateInstance.
    public struct ParamBox { public int V; }
    public struct TwoInts { public int A; public int B; }
    public class ParamElem { }
    public static int SignatureProbe(ParamBox box, ParamElem[] elems) => box.V + elems.Length;

    // 4. Dynamic RuntimeHelpers.RunClassConstructor(type.TypeHandle) for types with and without .cctor.
    class NoCctor { }
    class WithCctor
    {
        public static int Runs;
        static WithCctor() => Runs++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RunCctorDynamic(Type t) => RuntimeHelpers.RunClassConstructor(t.TypeHandle);

    struct InitElem
    {
        public int V;
        public InitElem() => V = 77;
    }

    static void Main()
    {
        // Variant generic interface virtual methods
        ICov<object> cov = new CovImpl();
        Console.WriteLine(DispatchCov(cov));

        IContra<Base> contraBase = new DualImpl();
        IContra<Derived> contraDerived = new DualImpl();
        Console.WriteLine(DispatchContra(contraBase, new Base()));
        Console.WriteLine(DispatchContra(contraDerived, new Derived()));

        // Oversized InlineArray array creation via reflection MakeGenericMethod
        try
        {
            typeof(Program).GetMethod(nameof(CreateHuge)).MakeGenericMethod(typeof(object)).Invoke(null, null);
            Console.WriteLine("huge-ref: no exception");
        }
        catch (TargetInvocationException ex)
        {
            Console.WriteLine($"huge-ref: {ex.InnerException?.GetType().Name}");
        }

        // Oversized InlineArray direct call
        try
        {
            _ = CreateHuge<int>();
            Console.WriteLine("huge-direct: no exception");
        }
        catch (TypeLoadException)
        {
            Console.WriteLine("huge-direct: TypeLoadException");
        }

        // Assembly.Load with System.Private.CoreLib and mismatched public key token
        var core = Assembly.Load("System.Private.CoreLib");
        Console.WriteLine($"core={core.GetName().Name}");
        var console = Assembly.Load("System.Console, PublicKeyToken=0000000000000000");
        Console.WriteLine($"console={console.GetName().Name} same={console == typeof(Console).Assembly}");

        // Signature parameter type activation
        var probe = typeof(Program).GetMethod(nameof(SignatureProbe));
        var pTypes = probe.GetParameters();
        var boxed = RuntimeHelpers.GetUninitializedObject(pTypes[0].ParameterType);
        var arr = Array.CreateInstance(pTypes[1].ParameterType.GetElementType(), 2);
        Console.WriteLine($"probe={probe.Invoke(null, [boxed, arr])}");

        // RuntimeHelpers.Box on Nullable<T> where alignof(T) < sizeof(T) (TwoInts: size 8 align 4, Guid: size 16 align 4)
        TwoInts? someTwo = new TwoInts { A = 11, B = 22 };
        TwoInts? noTwo = null;
        var boxedTwo = (TwoInts)RuntimeHelpers.Box(ref Unsafe.As<TwoInts?, byte>(ref someTwo), typeof(TwoInts?).TypeHandle);
        var boxedNull = RuntimeHelpers.Box(ref Unsafe.As<TwoInts?, byte>(ref noTwo), typeof(TwoInts?).TypeHandle);
        Console.WriteLine($"nullableTwo={boxedTwo.A},{boxedTwo.B} null={boxedNull == null}");

        Guid? someGuid = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
        var boxedGuid = (Guid)RuntimeHelpers.Box(ref Unsafe.As<Guid?, byte>(ref someGuid), typeof(Guid?).TypeHandle);
        Console.WriteLine($"nullableGuid={boxedGuid}");

        // Dynamic RuntimeHelpers.RunClassConstructor(type.TypeHandle) and Array.Initialize()
        RunCctorDynamic(typeof(NoCctor));
        RunCctorDynamic(typeof(WithCctor));
        RunCctorDynamic(typeof(WithCctor));
        Console.WriteLine($"cctorRuns={WithCctor.Runs}");

        var initArr = new InitElem[2];
        initArr.Initialize();
        Console.WriteLine($"arrayInit={initArr[0].V},{initArr[1].V}");
    }
}
