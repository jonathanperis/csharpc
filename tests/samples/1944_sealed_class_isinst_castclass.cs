using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

abstract class Expr { }

class BinaryExpr : Expr
{
    public readonly Expr Left;
    public readonly Expr Right;
    protected BinaryExpr(Expr left, Expr right) { Left = left; Right = right; }
}

sealed class NumExpr(int value) : Expr { public readonly int Value = value; }
sealed class NegExpr(Expr inner) : Expr { public readonly Expr Inner = inner; }
sealed class VarExpr(string name) : Expr { public readonly string Name = name; }
sealed class CallExpr(string fn, int arg) : Expr { public readonly string Fn = fn; public readonly int Arg = arg; }
sealed class AddExpr(Expr left, Expr right) : BinaryExpr(left, right) { }
sealed class SubExpr(Expr left, Expr right) : BinaryExpr(left, right) { }
sealed class MulExpr(Expr left, Expr right) : BinaryExpr(left, right) { }
sealed class DivExpr(Expr left, Expr right) : BinaryExpr(left, right) { }

class PlainMid : Expr { }
sealed class DeepSealed(int tag) : PlainMid { public readonly int Tag = tag; }
sealed class OtherDeepSealed(int tag) : PlainMid { public readonly int Tag = tag; }

record BaseRec(int Id);
sealed record LeafRecA(int Id, string Tag) : BaseRec(Id);
sealed record LeafRecB(int Id, int Code) : BaseRec(Id);

sealed class GenericBox<T>(T value)
{
    public readonly T Value = value;
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Eval(Expr? e) => e switch
    {
        null => -999,
        NumExpr n => n.Value,
        NegExpr n => -Eval(n.Inner),
        VarExpr v => v.Name.Length * 10,
        CallExpr c => c.Fn.Length + c.Arg,
        AddExpr a => Eval(a.Left) + Eval(a.Right),
        SubExpr s => Eval(s.Left) - Eval(s.Right),
        MulExpr m => Eval(m.Left) * Eval(m.Right),
        DivExpr d => Eval(d.Left) / Eval(d.Right),
        DeepSealed ds => ds.Tag + 1000,
        OtherDeepSealed ods => ods.Tag + 2000,
        PlainMid => 500,
        _ => -1,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static T CastRef<T>(object? o) where T : class => (T)o!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static GenericBox<T> CastBox<T>(object? o) => (GenericBox<T>)o!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string DescribeBox<T>(object? o) =>
        $"isBox={o is GenericBox<T>},asBox={(o as GenericBox<T>) is not null}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string DescribeGeneric<T>(object? o) where T : class
    {
        bool isT = o is T;
        bool isBox = o is GenericBox<T>;
        bool isLeaf = o is NumExpr;
        T? asT = o as T;
        var asBox = o as GenericBox<T>;
        return $"isT={isT},isBox={isBox},isLeaf={isLeaf},asT={(asT is null ? "null" : "ok")},asBox={(asBox is null ? "null" : "ok")}";
    }

    static void CheckCast(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: ok");
        }
        catch (InvalidCastException ex)
        {
            Console.WriteLine($"{label}: InvalidCastException: {ex.Message}");
        }
    }

    static void Main()
    {
        Expr? nullExpr = null;
        Expr[] ast =
        [
            new NumExpr(7),
            new NegExpr(new NumExpr(3)),
            new VarExpr("alpha"),
            new CallExpr("sin", 2),
            new AddExpr(new NumExpr(4), new NumExpr(5)),
            new SubExpr(new NumExpr(10), new NumExpr(3)),
            new MulExpr(new NumExpr(6), new NumExpr(7)),
            new DivExpr(new NumExpr(20), new NumExpr(4)),
            new DeepSealed(11),
            new OtherDeepSealed(22),
            new PlainMid(),
            nullExpr!,
        ];

        for (int i = 0; i < ast.Length; i++)
            Console.WriteLine($"eval[{i}]={Eval(ast[i])}");

        // Base class vs sealed leaf checks and sibling mismatches
        Expr add = new AddExpr(new NumExpr(1), new NumExpr(2));
        Expr sub = new SubExpr(new NumExpr(5), new NumExpr(2));
        Expr mid = new PlainMid();
        Expr deep = new DeepSealed(9);

        Console.WriteLine($"add is BinaryExpr: {add is BinaryExpr}");
        Console.WriteLine($"add is AddExpr: {add is AddExpr}");
        Console.WriteLine($"add is SubExpr: {add is SubExpr}");
        Console.WriteLine($"add is not SubExpr: {add is not SubExpr}");
        Console.WriteLine($"mid is AddExpr: {mid is AddExpr}, mid is DeepSealed: {mid is DeepSealed}");
        Console.WriteLine($"deep is PlainMid: {deep is PlainMid}, deep is DeepSealed: {deep is DeepSealed}, deep is OtherDeepSealed: {deep is OtherDeepSealed}");
        Console.WriteLine($"null is NumExpr: {nullExpr is NumExpr}, null as NumExpr: {(nullExpr as NumExpr) is null}");
        Console.WriteLine($"sub as AddExpr: {(sub as AddExpr) is null}, add as AddExpr: {(add as AddExpr) is not null}");

        CheckCast("cast null NumExpr", () =>
        {
            var r = (NumExpr)nullExpr!;
            if (r is not null) throw new Exception("expected null");
        });
        CheckCast("cast add->AddExpr", () =>
        {
            var r = (AddExpr)add;
            Console.WriteLine($"  casted AddExpr left={((NumExpr)r.Left).Value}");
        });
        CheckCast("cast add->SubExpr", () => { _ = (SubExpr)add; });
        CheckCast("cast mid->DeepSealed", () => { _ = (DeepSealed)mid; });
        CheckCast("cast deep->OtherDeepSealed", () => { _ = (OtherDeepSealed)deep; });
        try
        {
            var okAdd = (AddExpr)add;
            Console.WriteLine($"try valid AddExpr: {((NumExpr)okAdd.Right).Value}");
            _ = (SubExpr)add;
            Console.WriteLine("try invalid SubExpr: unexpected ok");
        }
        catch (InvalidCastException ex)
        {
            Console.WriteLine($"try invalid SubExpr: {ex.Message}");
        }

        // Sealed records
        BaseRec recA = new LeafRecA(1, "tag");
        BaseRec recB = new LeafRecB(2, 99);
        BaseRec? recNull = null;
        Console.WriteLine($"recA is BaseRec: {recA is BaseRec}, is LeafRecA: {recA is LeafRecA}, is LeafRecB: {recA is LeafRecB}");
        Console.WriteLine($"recA equals copy: {recA.Equals((object)new LeafRecA(1, "tag"))}, equals B: {recA.Equals((object)recB)}");
        Console.WriteLine($"recNull as LeafRecA: {(recNull as LeafRecA) is null}");
        CheckCast("cast recA->LeafRecA", () => { var r = (LeafRecA)recA; Console.WriteLine($"  rec={r.Tag}"); });
        CheckCast("cast recA->LeafRecB", () => { _ = (LeafRecB)recA; });

        // Strings (empty, literal, heap-allocated, null, non-string)
        object?[] objs =
        [
            "",
            "hello",
            new string('z', 4),
            null,
            42,
            new object(),
        ];
        for (int i = 0; i < objs.Length; i++)
        {
            var o = objs[i];
            string s = o switch
            {
                string str => $"str({str.Length}):{str}",
                int n => $"int:{n}",
                null => "null",
                _ => "other",
            };
            Console.WriteLine($"obj[{i}]={s} as={(o as string) ?? "<null>"}");
        }
        CheckCast("cast null->string", () => { var s = (string)objs[3]!; if (s is not null) throw new Exception("expected null"); });
        CheckCast("cast heap string->string", () => { var s = (string)objs[2]!; Console.WriteLine($"  str={s}"); });
        CheckCast("cast int->string", () => { _ = (string)objs[4]!; });
        CheckCast("cast object->string", () => { _ = (string)objs[5]!; });

        // Runtime sealed classes (ManualResetEvent, AutoResetEvent, Thread, Lock, Mutex, Semaphore) + base WaitHandle / EventWaitHandle
        using var mre = new ManualResetEvent(false);
        using var are = new AutoResetEvent(false);
        using var mutex = new Mutex(false);
        using var sem = new Semaphore(1, 1);
        var lck = new Lock();
        var th = Thread.CurrentThread;
        var thNew = new Thread(() => { });

        object[] runtimeObjs = [mre, are, mutex, sem, lck, th, thNew];
        for (int i = 0; i < runtimeObjs.Length; i++)
        {
            var o = runtimeObjs[i];
            string kind = o switch
            {
                ManualResetEvent => "ManualResetEvent",
                AutoResetEvent => "AutoResetEvent",
                Mutex => "Mutex",
                Semaphore => "Semaphore",
                Lock => "Lock",
                Thread => "Thread",
                _ => "Other",
            };
            Console.WriteLine($"rt[{i}]={kind} wh={o is WaitHandle} ewh={o is EventWaitHandle}");
        }
        CheckCast("cast mre->ManualResetEvent", () => { _ = (ManualResetEvent)(object)mre; });
        CheckCast("cast mre->EventWaitHandle", () => { _ = (EventWaitHandle)(object)mre; });
        CheckCast("cast mre->WaitHandle", () => { _ = (WaitHandle)(object)mre; });
        CheckCast("cast mre->AutoResetEvent", () => { _ = (AutoResetEvent)(object)mre; });
        CheckCast("cast mutex->EventWaitHandle", () => { _ = (EventWaitHandle)(object)mutex; });
        CheckCast("cast th->Thread", () => { _ = (Thread)(object)th; });
        CheckCast("cast th->ManualResetEvent", () => { _ = (ManualResetEvent)(object)th; });
        CheckCast("cast lck->Thread", () => { _ = (Thread)(object)lck; });

        // Sealed library exception
        Exception amb = new AmbiguousMatchException("dup");
        Console.WriteLine($"amb is AmbiguousMatchException: {amb is AmbiguousMatchException}, is InvalidOperationException: {amb is InvalidOperationException}");
        CheckCast("cast amb->AmbiguousMatchException", () => { var a = (AmbiguousMatchException)amb; Console.WriteLine($"  msg={a.Message}"); });
        CheckCast("cast amb->ArgumentException", () => { _ = (ArgumentException)amb; });

        // Generic non-shared vs generic sealed class checks
        object boxInt = new GenericBox<int>(123);
        object boxStr = new GenericBox<string>("hi");
        object boxObj = new GenericBox<object>("obj");
        Console.WriteLine($"boxInt is Box<int>: {boxInt is GenericBox<int>}, is Box<string>: {boxInt is GenericBox<string>}");
        Console.WriteLine($"boxStr is Box<string>: {boxStr is GenericBox<string>}, is Box<object>: {boxStr is GenericBox<object>}");
        Console.WriteLine($"DescribeBox<int>(boxInt): {DescribeBox<int>(boxInt)}");
        Console.WriteLine($"DescribeBox<int>(boxStr): {DescribeBox<int>(boxStr)}");
        Console.WriteLine($"DescribeBox<string>(boxStr): {DescribeBox<string>(boxStr)}");
        Console.WriteLine($"Describe<string>(boxStr): {DescribeGeneric<string>(boxStr)}");
        Console.WriteLine($"Describe<string>(str): {DescribeGeneric<string>("abc")}");
        Console.WriteLine($"Describe<object>(boxObj): {DescribeGeneric<object>(boxObj)}");
        Console.WriteLine($"Describe<NumExpr>(num): {DescribeGeneric<NumExpr>(new NumExpr(5))}");
        Console.WriteLine($"Describe<NumExpr>(null): {DescribeGeneric<NumExpr>(null)}");
        CheckCast("cast Box<int>->Box<int>", () => { Console.WriteLine($"  val={CastBox<int>(boxInt).Value}"); });
        CheckCast("cast Box<string>->Box<int>", () => { _ = CastBox<int>(boxStr); });
        CheckCast("cast Box<string>->Box<object>", () => { _ = CastBox<object>(boxStr); });
        CheckCast("cast Box<object>->Box<string>", () => { _ = CastBox<string>(boxObj); });
        CheckCast("cast Ref<NumExpr>(num)", () => { Console.WriteLine($"  num={CastRef<NumExpr>(ast[0]).Value}"); });
        CheckCast("cast Ref<NumExpr>(add)", () => { _ = CastRef<NumExpr>(add); });
    }
}
