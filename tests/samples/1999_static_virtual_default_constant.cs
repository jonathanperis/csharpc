using System;

// `T.M()` on a static virtual interface member whose default body returns a constant: the call reaches T's own
// implementation (explicit, implicit, on a class or a struct), so the default's constant is no compile-time value of it
// (the IL front-end folded `constrained. T call I::GetValue()` to the default's `ldc.i4.0; ret` and picked the default).
class Program
{
    static bool s_trueConst = true;
    static bool s_falseConst = false;

    interface IFlag
    {
        static virtual bool GetValue() => false;
        static virtual int Number() => 1;
        static virtual string Name() => "default";
    }

    class Explicit : IFlag
    {
        static bool IFlag.GetValue() => true;
        static int IFlag.Number() => 42;
        static string IFlag.Name() => "explicit";
    }

    class Implicit : IFlag
    {
        public static bool GetValue() => true;
        public static int Number() => 7;
        public static string Name() => "implicit";
    }

    struct ValueImpl : IFlag
    {
        static bool IFlag.GetValue() => true;
        static int IFlag.Number() => -3;
    }

    class Inherits : IFlag { }

    sealed class Derived : Explicit { }

    static bool Call<T>() where T : IFlag
    {
        if (T.GetValue())
            return s_trueConst;
        return s_falseConst;
    }

    static int Number<T>() where T : IFlag => T.Number() == 1 ? 100 : T.Number();

    static string Describe<T>() where T : IFlag => $"{typeof(T).Name}: {Call<T>()} {Number<T>()} {T.Name()}";

    static int Main()
    {
        Console.WriteLine(Describe<Explicit>());
        Console.WriteLine(Describe<Implicit>());
        Console.WriteLine(Describe<ValueImpl>());
        Console.WriteLine(Describe<Inherits>());
        Console.WriteLine(Describe<Derived>());
        return Call<Explicit>() && !Call<Inherits>() ? 0 : 1;
    }
}
