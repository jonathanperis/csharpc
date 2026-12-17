// Generic method definition reflection, sealed interface DIM reflection Invoke,
// InvokeMember with params struct array, pointer field GetValue/SetValue,
// FieldInfo.SetValue primitive widening, MethodInfo.CreateDelegate with ref param,
// and rectangular array Array.SetValue / Array.GetValue.
#nullable disable
#:property AllowUnsafeBlocks=true
using System;
using System.Reflection;

unsafe class Program
{
    class GenOwner<T>
    {
        public U GenericMethod<U>(T first, U second) => second;
    }

    interface ISealedDim
    {
        sealed string NonVirtual(string s) => $"sealed:{s}";
    }

    class DimImpl : ISealedDim { }

    struct Pair { public int X; }
    static int CountPairs(int prefix, params Pair[] items) => prefix + items.Length;

    static int* s_ptrField;
    static long s_longField;
    static double s_doubleField;

    struct Counter { public int Value; }
    delegate void BumpDelegate(ref Counter c, int delta);
    static void Bump(ref Counter c, int delta) => c.Value += delta;

    static void Main()
    {
        // 1. Generic method definition reflection (GetParameters, ReturnType, GetGenericArguments)
        var defMethod = typeof(GenOwner<>).GetMethod("GenericMethod");
        var defArgs = defMethod.GetGenericArguments();
        var defParams = defMethod.GetParameters();
        Console.WriteLine($"def: isGenDef={defMethod.IsGenericMethodDefinition} containsGen={defMethod.ContainsGenericParameters} ret={defMethod.ReturnType.Name}");
        Console.WriteLine($"defArg0: name={defArgs[0].Name} pos={defArgs[0].GenericParameterPosition} isMethodP={defArgs[0].IsGenericMethodParameter} isTypeP={defArgs[0].IsGenericTypeParameter}");
        Console.WriteLine($"p0: name={defParams[0].ParameterType.Name} isTypeP={defParams[0].ParameterType.IsGenericTypeParameter} isMethodP={defParams[0].ParameterType.IsGenericMethodParameter}");
        Console.WriteLine($"p1: name={defParams[1].ParameterType.Name} isTypeP={defParams[1].ParameterType.IsGenericTypeParameter} isMethodP={defParams[1].ParameterType.IsGenericMethodParameter}");

        // 2. Sealed default interface method reflection Invoke
        var dimMethod = typeof(ISealedDim).GetMethod(nameof(ISealedDim.NonVirtual));
        Console.WriteLine(dimMethod.Invoke(new DimImpl(), ["ok"]));

        // 3. InvokeMember with params struct array
        const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic;
        Console.WriteLine($"params0={typeof(Program).InvokeMember(nameof(CountPairs), BindingFlags.InvokeMethod | S, null, null, [10])}");
        Console.WriteLine($"params2={typeof(Program).InvokeMember(nameof(CountPairs), BindingFlags.InvokeMethod | S, null, null, [10, new Pair { X = 1 }, new Pair { X = 2 }])}");

        // 4. Unmanaged pointer field GetValue / SetValue
        var ptrField = typeof(Program).GetField(nameof(s_ptrField), S);
        ptrField.SetValue(null, Pointer.Box((void*)1234, typeof(int*)));
        Console.WriteLine($"ptr1={(nint)Pointer.Unbox(ptrField.GetValue(null))}");
        ptrField.SetValue(null, (IntPtr)5678);
        Console.WriteLine($"ptr2={(nint)Pointer.Unbox(ptrField.GetValue(null))}");
        try
        {
            ptrField.SetValue(null, Pointer.Box((void*)9, typeof(byte*)));
            Console.WriteLine("ptr-mismatch: no exception");
        }
        catch (ArgumentException)
        {
            Console.WriteLine("ptr-mismatch: ArgumentException");
        }

        // 5. Primitive widening in FieldInfo.SetValue
        var longField = typeof(Program).GetField(nameof(s_longField), S);
        longField.SetValue(null, 42);
        var doubleField = typeof(Program).GetField(nameof(s_doubleField), S);
        doubleField.SetValue(null, (byte)7);
        Console.WriteLine($"widened: long={s_longField} double={s_doubleField}");

        // 6. MethodInfo.CreateDelegate with ref parameter
        var bumpDel = (BumpDelegate)typeof(Program).GetMethod(nameof(Bump), S).CreateDelegate(typeof(BumpDelegate));
        var counter = new Counter { Value = 5 };
        bumpDel(ref counter, 12);
        Console.WriteLine($"refDel={counter.Value}");

        // 7. Rectangular array Array.SetValue / Array.GetValue
        Array rect = new int[2, 3];
        rect.SetValue(99, new[] { 1, 2 });
        Console.WriteLine($"rect={rect.GetValue(new[] { 1, 2 })}");
    }
}
