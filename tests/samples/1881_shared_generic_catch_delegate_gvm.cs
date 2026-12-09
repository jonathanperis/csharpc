#nullable enable
using System;
using System.Reflection;

namespace Sample1881;

class Alpha { public string Label; public Alpha(string label) { Label = label; } public override string ToString() => "A:" + Label; }
class Beta { public string Tag; public Beta(string tag) { Tag = tag; } public override string ToString() => "B:" + Tag; }

class AlphaException : Exception
{
    public AlphaException(string message) : base(message) { }
}

sealed class SubAlphaException : AlphaException
{
    public SubAlphaException(string message) : base(message) { }
}

sealed class OtherException : Exception
{
    public OtherException(string message) : base(message) { }
}

class MyEx<T> : Exception
{
    public T Payload;
    public MyEx(T payload, string message) : base(message) { Payload = payload; }
}

sealed class DerivedMyEx<T> : MyEx<T>
{
    public DerivedMyEx(T payload, string message) : base(payload, message) { }
}

static class Catcher
{
    public static void ThrowDeep(Exception ex) => ThrowInner(ex);
    static void ThrowInner(Exception ex) => throw ex;

    public static string CatchExact<T>(Action act) where T : Exception
    {
        try
        {
            act();
            return "none";
        }
        catch (T ex)
        {
            return "caught:" + typeof(T).Name + ":" + ex.GetType().Name + ":" + ex.Message;
        }
    }

    public static string CatchWithFinallyAndFallback<T>(Action act) where T : Exception
    {
        string trace = "";
        try
        {
            try
            {
                act();
                return trace + "ok";
            }
            finally
            {
                trace += "inner-finally;";
            }
        }
        catch (T ex)
        {
            return trace + "matched-" + typeof(T).Name + ":" + ex.GetType().Name + ":" + ex.Message;
        }
        catch (Exception ex)
        {
            return trace + "fallback:" + ex.GetType().Name + ":" + ex.Message;
        }
    }

    public static string CatchGenericWrapperStatic<T>(Action act)
    {
        try
        {
            act();
            return "none";
        }
        catch (MyEx<T> ex)
        {
            return "static-myex:" + typeof(T).Name + ":" + ex.GetType().Name + ":" + ex.Payload + ":" + ex.Message;
        }
    }

    public static void CatchAndRethrow<T>(Action act, ref string trace) where T : Exception
    {
        try
        {
            act();
        }
        catch (T ex)
        {
            trace += "seen-" + typeof(T).Name + ":" + ex.GetType().Name + ";";
            throw;
        }
    }

    public static string CatchRecursive<T>(int depth) where T : Exception
    {
        try
        {
            if (depth > 0)
                return CatchRecursive<OtherException>(depth - 1);
            ThrowDeep(new AlphaException("rec"));
            return "none";
        }
        catch (T ex)
        {
            return "rec:" + typeof(T).Name + ":" + ex.GetType().Name + ":" + ex.Message;
        }
    }
}

class GenericCatcher<T>
{
    public string Run(Action act)
    {
        try
        {
            act();
            return "none";
        }
        catch (MyEx<T> ex)
        {
            return "instance-myex:" + typeof(T).Name + ":" + ex.GetType().Name + ":" + ex.Payload + ":" + ex.Message;
        }
    }
}

interface IProducer<T>
{
    string Produce(T item);
}

class BaseBox<T> : IProducer<T>
{
    protected readonly string Name;
    public BaseBox(string name) { Name = name; }
    public virtual string Produce(T item) => "BaseBox<" + typeof(T).Name + ">(" + Name + "):" + item;
    public override string ToString() => "ToStringBase<" + typeof(T).Name + ">(" + Name + ")";
}

class DerivedBox<T> : BaseBox<T>
{
    public DerivedBox(string name) : base(name) { }
    public override string Produce(T item) => "DerivedBox<" + typeof(T).Name + ">(" + Name + "):" + item;
}

class InheritingBox<T> : DerivedBox<T>
{
    public InheritingBox(string name) : base(name) { }
}

class Pair<K, V> : IProducer<V>
{
    private readonly K _key;
    public Pair(K key) { _key = key; }
    public virtual string Produce(V item) => "Pair<" + typeof(K).Name + "," + typeof(V).Name + ">(" + _key + "):" + item;
}

struct StructProducer<T> : IProducer<T>
{
    private readonly string _tag;
    public StructProducer(string tag) { _tag = tag; }
    public string Produce(T item) => "StructProducer<" + typeof(T).Name + ">(" + _tag + "):" + item;
}

static class DelegateBinder
{
    public static Func<T, string> BindVirtual<T>(BaseBox<T> box) => box.Produce;
    public static Func<T, string> BindInterface<T>(IProducer<T> prod) => prod.Produce;
}

interface IMapper<T>
{
    string Transform<U>(T item, U extra);
    bool TryEcho<U>(T item, U candidate, out U result);
}

class BaseMapper<T> : IMapper<T>
{
    protected readonly string Tag;
    public BaseMapper(string tag) { Tag = tag; }
    public virtual string Map<U>(T item, U extra) => "BaseMap<" + typeof(T).Name + "," + typeof(U).Name + ">(" + Tag + "):" + item + "+" + extra;
    public virtual string Transform<U>(T item, U extra) => "BaseTr<" + typeof(T).Name + "," + typeof(U).Name + ">(" + Tag + "):" + item + "+" + extra;
    public virtual bool TryEcho<U>(T item, U candidate, out U result)
    {
        result = candidate;
        return false;
    }
    public string CallSelf<U>(T item, U extra) => Map<U>(item, extra);
}

class DerivedMapper<T> : BaseMapper<T>
{
    public DerivedMapper(string tag) : base(tag) { }
    public override string Map<U>(T item, U extra) => "DerivedMap[" + base.Map<U>(item, extra) + "]";
    public override string Transform<U>(T item, U extra) => "DerivedTr<" + typeof(T).Name + "," + typeof(U).Name + ">(" + Tag + "):" + item + "+" + extra;
    public override bool TryEcho<U>(T item, U candidate, out U result)
    {
        result = candidate;
        return true;
    }
}

sealed class SealedMapper<T> : BaseMapper<T>
{
    public SealedMapper(string tag) : base(tag) { }
    public override string Map<U>(T item, U extra) => "SealedMap<" + typeof(T).Name + "," + typeof(U).Name + ">(" + Tag + "):" + item + "+" + extra;
    public override string Transform<U>(T item, U extra) => "SealedTr<" + typeof(T).Name + "," + typeof(U).Name + ">(" + Tag + "):" + item + "+" + extra;
}

struct StructMapper<T> : IMapper<T>
{
    private readonly string _tag;
    public StructMapper(string tag) { _tag = tag; }
    public string Transform<U>(T item, U extra) => "StructTr<" + typeof(T).Name + "," + typeof(U).Name + ">(" + _tag + "):" + item + "+" + extra;
    public bool TryEcho<U>(T item, U candidate, out U result)
    {
        result = candidate;
        return true;
    }
}

static class GvmRunner
{
    public static string RunVirtual<T, U>(BaseMapper<T> mapper, T item, U extra) =>
        mapper.Map<U>(item, extra) + "|" + mapper.CallSelf<U>(item, extra);

    public static string RunInterface<T, U>(IMapper<T> mapper, T item, U extra) =>
        mapper.Transform<U>(item, extra);

    public static string RunOut<T, U>(IMapper<T> mapper, T item, U candidate)
    {
        bool ok = mapper.TryEcho<U>(item, candidate, out U res);
        return ok + ":" + res;
    }
}

static class Program
{
    static bool RecordFilter(ref string trace)
    {
        trace += "filter;";
        return true;
    }

    static string FormatMethod(MethodInfo m)
    {
        Type? decl = m.DeclaringType;
        Type? refl = m.ReflectedType;
        string declArgs = decl is not null && decl.IsGenericType
            ? string.Join(",", Array.ConvertAll(decl.GetGenericArguments(), t => t.Name))
            : "-";
        string declName = (decl?.Name ?? "null") + "[" + declArgs + "]";
        string reflName = refl?.Name ?? "null";
        string full = (decl?.ToString() ?? "") + "." + m.Name;
        if (full.Contains("__Canon", StringComparison.Ordinal))
            return "LEAKED_CANON:" + full;
        return m.Name + "|" + declName + "|sameRefl=" + (decl == refl);
    }

    static void Main()
    {
        var a1 = new Alpha("a1");
        var b1 = new Beta("b1");

        // 1. catch (T) and catch (MyEx<T>) in shared generic code
        Console.WriteLine(Catcher.CatchExact<AlphaException>(() => { throw new AlphaException("direct"); }));
        Console.WriteLine(Catcher.CatchExact<AlphaException>(() => Catcher.ThrowDeep(new SubAlphaException("sub-deep"))));
        Console.WriteLine(Catcher.CatchExact<OtherException>(() => Catcher.ThrowDeep(new OtherException("other"))));

        var unCaught = new OtherException("unmatched-prop");
        string outerTrace = "";
        try
        {
            Catcher.CatchExact<AlphaException>(() =>
            {
                try { Catcher.ThrowDeep(unCaught); }
                finally { outerTrace += "propagate-finally;"; }
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine(outerTrace + "outer:same=" + ReferenceEquals(ex, unCaught) + ":" + ex.GetType().Name + ":" + ex.Message);
        }

        Console.WriteLine(Catcher.CatchWithFinallyAndFallback<AlphaException>(() => Catcher.ThrowDeep(new SubAlphaException("fb-match"))));
        Console.WriteLine(Catcher.CatchWithFinallyAndFallback<AlphaException>(() => Catcher.ThrowDeep(new OtherException("fb-miss"))));

        var gcAlpha = new GenericCatcher<Alpha>();
        var gcBeta = new GenericCatcher<Beta>();
        Console.WriteLine(gcAlpha.Run(() => { throw new MyEx<Alpha>(a1, "m-a"); }));
        Console.WriteLine(gcAlpha.Run(() => Catcher.ThrowDeep(new DerivedMyEx<Alpha>(new Alpha("a2"), "dm-a"))));
        Console.WriteLine(gcBeta.Run(() => Catcher.ThrowDeep(new DerivedMyEx<Beta>(b1, "dm-b"))));

        var crossEx = new MyEx<Beta>(b1, "wrong-inst");
        try
        {
            gcAlpha.Run(() => Catcher.ThrowDeep(crossEx));
        }
        catch (Exception ex)
        {
            Console.WriteLine("cross:same=" + ReferenceEquals(ex, crossEx) + ":" + ex.Message);
        }

        Console.WriteLine(Catcher.CatchGenericWrapperStatic<Alpha>(() => Catcher.ThrowDeep(new DerivedMyEx<Alpha>(a1, "st-a"))));
        Console.WriteLine(Catcher.CatchGenericWrapperStatic<Beta>(() => Catcher.ThrowDeep(new MyEx<Beta>(b1, "st-b"))));

        var rethrowEx = new SubAlphaException("rethrow-orig");
        string rtTrace = "";
        try
        {
            Catcher.CatchAndRethrow<AlphaException>(() => Catcher.ThrowDeep(rethrowEx), ref rtTrace);
        }
        catch (Exception ex)
        {
            Console.WriteLine(rtTrace + "rethrow:same=" + ReferenceEquals(ex, rethrowEx) + ":" + ex.Message);
        }

        string twoPassTrace = "";
        try
        {
            Catcher.CatchExact<AlphaException>(() =>
            {
                try { Catcher.ThrowDeep(new OtherException("two-pass")); }
                finally { twoPassTrace += "finally;"; }
            });
        }
        catch (OtherException ex) when (RecordFilter(ref twoPassTrace))
        {
            Console.WriteLine(twoPassTrace + "two-pass:" + ex.Message);
        }

        Console.WriteLine(Catcher.CatchRecursive<AlphaException>(1));

        // 2. Per-slot virtual Delegate.Method records + shared ldvirtftn
        var pairAlpha1 = new Pair<string, Alpha>("k1");
        var pairAlpha2 = new Pair<string, Alpha>("k2");
        var pairBeta = new Pair<string, Beta>("k3");
        Func<Alpha, string> dPairA1 = pairAlpha1.Produce;
        Func<Alpha, string> dPairA2 = pairAlpha2.Produce;
        Func<Beta, string> dPairB = pairBeta.Produce;
        Func<Alpha, string> dPairIf = DelegateBinder.BindInterface<Alpha>(pairAlpha1);
        Func<Beta, string> dPairBIf = DelegateBinder.BindInterface<Beta>(pairBeta);

        Console.WriteLine(dPairA1(a1) + " | " + dPairB(b1));
        Console.WriteLine("pairA1=" + FormatMethod(dPairA1.Method) + " pairB=" + FormatMethod(dPairB.Method));
        Console.WriteLine("eqPairSame=" + (dPairA1.Method == dPairA2.Method) + " eqPairDiff=" + (dPairA1.Method == dPairB.Method)
            + " eqPairIfA=" + (dPairA1.Method == dPairIf.Method) + " eqPairIfB=" + (dPairB.Method == dPairBIf.Method));

        var baseA = new BaseBox<Alpha>("bb");
        var derA = new DerivedBox<Alpha>("db");
        var inhA = new InheritingBox<Alpha>("ib");
        var inhB = new InheritingBox<Beta>("ibb");
        Func<Alpha, string> dBase = DelegateBinder.BindVirtual<Alpha>(baseA);
        Func<Alpha, string> dDer = derA.Produce;
        Func<Alpha, string> dInhConcrete = inhA.Produce;
        Func<Alpha, string> dInhViaBase = DelegateBinder.BindVirtual<Alpha>(inhA);
        Func<Alpha, string> dInhViaIf = DelegateBinder.BindInterface<Alpha>(inhA);
        Func<Beta, string> dInhViaIfB = DelegateBinder.BindInterface<Beta>(inhB);

        Console.WriteLine(dBase(a1) + " | " + dDer(a1) + " | " + dInhViaBase(a1) + " | " + dInhViaIf(a1) + " | " + dInhViaIfB(b1));
        Console.WriteLine("inh=" + FormatMethod(dInhConcrete.Method) + " inhB=" + FormatMethod(dInhViaIfB.Method));
        Console.WriteLine("eqBaseDer=" + (dBase.Method == dDer.Method)
            + " eqDerInh=" + (dDer.Method == dInhConcrete.Method)
            + " eqInhBase=" + (dInhConcrete.Method == dInhViaBase.Method)
            + " eqInhIf=" + (dInhConcrete.Method == dInhViaIf.Method)
            + " eqInhAB=" + (dInhViaIf.Method == dInhViaIfB.Method));

        IProducer<Alpha> spA = new StructProducer<Alpha>("sa");
        IProducer<Beta> spB = new StructProducer<Beta>("sb");
        Func<Alpha, string> dSpA = DelegateBinder.BindInterface<Alpha>(spA);
        Func<Beta, string> dSpB = DelegateBinder.BindInterface<Beta>(spB);
        Console.WriteLine(dSpA(a1) + " | " + dSpB(b1));
        Console.WriteLine("spA=" + FormatMethod(dSpA.Method) + " spB=" + FormatMethod(dSpB.Method) + " eqSp=" + (dSpA.Method == dSpB.Method));

        var combined = (Func<Alpha, string>)Delegate.Combine(dBase, dInhViaIf)!;
        Console.WriteLine("multi=" + combined(a1) + " eqLast=" + (combined.Method == dInhViaIf.Method));

        Func<string> dToStrA = inhA.ToString;
        Func<string> dToStrB = inhB.ToString;
        Console.WriteLine(dToStrA() + " | " + dToStrB() + " eqToStr=" + (dToStrA.Method == dToStrB.Method));

        // 3. Generic virtual & generic interface methods under --shared-generics
        BaseMapper<Alpha> bmA = new BaseMapper<Alpha>("bmA");
        BaseMapper<Alpha> dmA = new DerivedMapper<Alpha>("dmA");
        BaseMapper<Beta> dmB = new DerivedMapper<Beta>("dmB");
        BaseMapper<string> smS = new SealedMapper<string>("smS");
        BaseMapper<int> dmI = new DerivedMapper<int>("dmI");

        Console.WriteLine(GvmRunner.RunVirtual(bmA, a1, b1));
        Console.WriteLine(GvmRunner.RunVirtual(dmA, a1, b1));
        Console.WriteLine(GvmRunner.RunVirtual(dmB, b1, a1));
        Console.WriteLine(GvmRunner.RunVirtual(smS, "s0", a1));
        Console.WriteLine(GvmRunner.RunVirtual(dmA, a1, 42));
        Console.WriteLine(GvmRunner.RunVirtual(dmI, 7, a1));

        IMapper<Alpha>[] mappersA = { bmA, dmA, new StructMapper<Alpha>("stA") };
        foreach (var m in mappersA)
            Console.WriteLine(GvmRunner.RunInterface(m, a1, b1) + " || " + GvmRunner.RunOut(m, a1, "str-cand") + " || " + GvmRunner.RunOut(m, a1, 99));
        IMapper<Beta> structB = new StructMapper<Beta>("stB");
        Console.WriteLine(GvmRunner.RunInterface(structB, b1, "z") + " || " + GvmRunner.RunOut(structB, b1, a1));
    }
}
