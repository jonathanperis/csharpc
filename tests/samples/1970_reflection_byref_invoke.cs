// Reflection invocation (MethodInfo.Invoke, ConstructorInfo.Invoke, MethodInvoker, ConstructorInvoker,
// Type.InvokeMember) with ref/out/in parameters (including write-back and no write-back on throw) and
// ref/ref-readonly returns across primitives, strings, structs, enums, Nullable<T>, virtual/interface
// methods, and ref-like diagnostics.
#nullable disable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

enum Color : byte { Red = 1, Blue = 2 }

struct Pair
{
    public int A;
    public string B;
    public Pair(ref int count, out string label)
    {
        count += 10;
        A = count;
        label = "pair-" + count;
        B = label;
    }
    public void Bump(ref int delta, out int total)
    {
        A += delta;
        delta *= 2;
        total = A;
    }
}

class RefBase
{
    protected int _val = 100;
    protected string _text = "base";
    public RefBase(ref int seed, out string note)
    {
        seed += 5;
        _val = seed;
        note = "ctor:" + seed;
    }
    public virtual void Step(ref int x, out string tag)
    {
        x += 1;
        tag = "base:" + x;
    }
    public ref int RefVal => ref _val;
    public ref readonly int RefReadOnlyVal => ref _val;
    public ref string RefText() => ref _text;
}

class RefDerived : RefBase
{
    public RefDerived(ref int seed, out string note) : base(ref seed, out note) { }
    public override void Step(ref int x, out string tag)
    {
        x += 10;
        tag = "derived:" + x;
    }
}

class GenericRefBox<T>
{
    private T _value;
    public GenericRefBox(T initial) => _value = initial;
    public T GetCurrent() => _value;
    public void Exchange(ref T current, out T previous)
    {
        previous = _value;
        _value = current;
        current = previous;
    }
    public ref T ValueRef => ref _value;
}

class Program
{
    static int _staticInt = 7;
    static int? _staticNullable = 42;
    static Pair _staticPair = new Pair { A = 3, B = "init" };

    static void MutateInt(ref int x) => x += 42;
    static void MutateBool(ref bool b) => b = !b;
    static void OutInt(out int x) => x = 77;
    static void InInt(in int x) { }
    static void InIntDefault(in int x = 5) => Console.WriteLine("in-default=" + x);
    static void MutateString(ref string s) => s = (s ?? "<null>") + "!";
    static void OutString(out string s) => s = "assigned";
    static void MutateStruct(ref Pair p) { p.A += 5; p.B = (p.B ?? "<null>") + "+"; }
    static void MutateNullable(ref int? x) => x = x.HasValue ? x.Value + 1 : 99;
    static void MutateEnum(ref Color c) => c = Color.Blue;
    static void ThrowAfterMutate(ref int x) { x = 999; throw new InvalidOperationException("boom"); }
    static ref int RefStaticInt() => ref _staticInt;
    static ref int? RefStaticNullable() => ref _staticNullable;
    static ref Pair RefStaticPair() => ref _staticPair;
    static ref int NullRefInt() => ref Unsafe.NullRef<int>();
    static ref Span<int> RefSpanMethod(ref Span<int> s) => ref s;

    static void Keep([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type t) { }

    static void Expect(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: no exception");
        }
        catch (TargetInvocationException ex)
        {
            Console.WriteLine($"{label}: TIE/{ex.InnerException?.GetType().Name}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name}");
        }
    }

    static void Main()
    {
        Keep(typeof(Program));
        Keep(typeof(Pair));
        Keep(typeof(RefBase));
        Keep(typeof(RefDerived));
        Keep(typeof(GenericRefBox<string>));
        Keep(typeof(GenericRefBox<object>));

        const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        // Primitive ref / out / in (including null -> default and Type.Missing)
        {
            object[] a = [8];
            typeof(Program).GetMethod(nameof(MutateInt), S).Invoke(null, a);
            Console.WriteLine($"ref int: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(MutateInt), S).Invoke(null, a);
            Console.WriteLine($"ref int null: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(MutateBool), S).Invoke(null, a);
            Console.WriteLine($"ref bool null: {a[0]}");

            a = [true];
            typeof(Program).GetMethod(nameof(MutateBool), S).Invoke(null, a);
            Console.WriteLine($"ref bool true: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(OutInt), S).Invoke(null, a);
            Console.WriteLine($"out int null: {a[0]}");

            a = [5];
            typeof(Program).GetMethod(nameof(InInt), S).Invoke(null, a);
            Console.WriteLine($"in int: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(InInt), S).Invoke(null, a);
            Console.WriteLine($"in int null: {a[0]}");

            a = [Type.Missing];
            typeof(Program).GetMethod(nameof(InIntDefault), S).Invoke(null, a);
            Console.WriteLine($"in int missing: {a[0]}");

            Expect("out int wrong type", () => typeof(Program).GetMethod(nameof(OutInt), S).Invoke(null, ["bad"]));
        }

        // Reference types, structs, Nullable<T>, enums
        {
            object[] a = ["Hello"];
            typeof(Program).GetMethod(nameof(MutateString), S).Invoke(null, a);
            Console.WriteLine($"ref string: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(MutateString), S).Invoke(null, a);
            Console.WriteLine($"ref string null: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(OutString), S).Invoke(null, a);
            Console.WriteLine($"out string: {a[0]}");

            a = [null];
            typeof(Program).GetMethod(nameof(MutateStruct), S).Invoke(null, a);
            var p = (Pair)a[0];
            Console.WriteLine($"ref struct null: {p.A} {p.B}");

            a = [null];
            typeof(Program).GetMethod(nameof(MutateNullable), S).Invoke(null, a);
            Console.WriteLine($"ref int? null: {a[0]}");

            a = [9];
            typeof(Program).GetMethod(nameof(MutateNullable), S).Invoke(null, a);
            Console.WriteLine($"ref int? val: {a[0]}");

            a = [Color.Red];
            typeof(Program).GetMethod(nameof(MutateEnum), S).Invoke(null, a);
            Console.WriteLine($"ref enum: {a[0]} {a[0].GetType()}");

            Expect("ref enum underlying mismatch", () => typeof(Program).GetMethod(nameof(MutateEnum), S).Invoke(null, [(byte)1]));
        }

        // Write-back must NOT occur when the target throws
        {
            object[] a = [12];
            Expect("throw after mutate", () => typeof(Program).GetMethod(nameof(ThrowAfterMutate), S).Invoke(null, a));
            Console.WriteLine($"after throw: {a[0]}");
        }

        // Constructors, struct instance methods, virtual/interface dispatch, MethodInvoker/ConstructorInvoker, InvokeMember
        {
            object[] ctorArgs = [10, null];
            var obj = (RefBase)typeof(RefDerived).GetConstructors()[0].Invoke(ctorArgs);
            Console.WriteLine($"ctor: seed={ctorArgs[0]} note={ctorArgs[1]}");

            object[] stepArgs = [5, null];
            typeof(RefBase).GetMethod(nameof(RefBase.Step)).Invoke(obj, stepArgs);
            Console.WriteLine($"virtual step: x={stepArgs[0]} tag={stepArgs[1]}");

            stepArgs = [5, null];
            typeof(RefDerived).GetMethod(nameof(RefDerived.Step)).Invoke(obj, stepArgs);
            Console.WriteLine($"derived step: x={stepArgs[0]} tag={stepArgs[1]}");

            object[] pairCtorArgs = [4, null];
            var pairObj = ConstructorInvoker.Create(typeof(Pair).GetConstructors()[0]).Invoke(pairCtorArgs.AsSpan());
            var pair = (Pair)pairObj;
            Console.WriteLine($"struct ctor invoker: count={pairCtorArgs[0]} label={pairCtorArgs[1]} pair={pair.A}:{pair.B}");

            object[] bumpArgs = [3, null];
            MethodInvoker.Create(typeof(Pair).GetMethod(nameof(Pair.Bump))).Invoke(pairObj, bumpArgs.AsSpan());
            Console.WriteLine($"struct method invoker: delta={bumpArgs[0]} total={bumpArgs[1]} boxedA={((Pair)pairObj).A}");

            object[] imArgs = [100];
            typeof(Program).InvokeMember(nameof(MutateInt), BindingFlags.InvokeMethod | S, null, null, imArgs);
            Console.WriteLine($"InvokeMember ref: {imArgs[0]}");
        }

        // Ref returns and ref properties
        {
            var rInt = typeof(Program).GetMethod(nameof(RefStaticInt), S).Invoke(null, null);
            Console.WriteLine($"ref ret int: {rInt} ({rInt.GetType()})");

            var rNull = typeof(Program).GetMethod(nameof(RefStaticNullable), S).Invoke(null, null);
            Console.WriteLine($"ref ret int?: {rNull}");
            _staticNullable = null;
            var rNullEmpty = typeof(Program).GetMethod(nameof(RefStaticNullable), S).Invoke(null, null);
            Console.WriteLine($"ref ret int? empty: {rNullEmpty == null}");

            var rPair = (Pair)typeof(Program).GetMethod(nameof(RefStaticPair), S).Invoke(null, null);
            Console.WriteLine($"ref ret struct: {rPair.A} {rPair.B}");

            var inst = new RefBase(ref _staticInt, out _);
            Console.WriteLine($"ref prop: {typeof(RefBase).GetProperty(nameof(RefBase.RefVal)).GetValue(inst)}");
            Console.WriteLine($"ref ro prop: {typeof(RefBase).GetMethod("get_" + nameof(RefBase.RefReadOnlyVal)).Invoke(inst, null)}");
            Console.WriteLine($"ref string ret: {typeof(RefBase).GetMethod(nameof(RefBase.RefText)).Invoke(inst, null)}");

            Expect("null ref return", () => typeof(Program).GetMethod(nameof(NullRefInt), S).Invoke(null, null));
            Expect("ref span", () => typeof(Program).GetMethod(nameof(RefSpanMethod), S).Invoke(null, [null]));
        }

        // Generic instance ref/out Invoke + MethodInfo.CreateDelegate (direct function & shared generic coverage)
        {
            var boxStr = new GenericRefBox<string>("alpha");
            var exStr = typeof(GenericRefBox<string>).GetMethod(nameof(GenericRefBox<string>.Exchange));
            object[] sArgs = ["beta", null];
            exStr.Invoke(boxStr, sArgs);
            var getStr = (Func<string>)typeof(GenericRefBox<string>).GetMethod(nameof(GenericRefBox<string>.GetCurrent)).CreateDelegate(typeof(Func<string>), boxStr);
            Console.WriteLine($"gen str invoke: cur={sArgs[0]} prev={sArgs[1]} field={getStr()}");

            var boxObj = new GenericRefBox<object>(10);
            var exObj = typeof(GenericRefBox<object>).GetMethod(nameof(GenericRefBox<object>.Exchange));
            object[] oArgs = [20, null];
            exObj.Invoke(boxObj, oArgs);
            var getObj = (Func<object>)typeof(GenericRefBox<object>).GetMethod(nameof(GenericRefBox<object>.GetCurrent)).CreateDelegate(typeof(Func<object>), boxObj);
            Console.WriteLine($"gen obj invoke: cur={oArgs[0]} prev={oArgs[1]} field={getObj()}");
        }
    }
}
