using System;
using System.Runtime.CompilerServices;

interface ITransformer
{
    string Transform<T>(T value);
    string DefaultTransform<T>(T value) => $"default<{typeof(T).Name}>:{value}";
}

class UpperTransformer : ITransformer
{
    public string Transform<T>(T value) => $"upper<{typeof(T).Name}>:{value}";
}

struct StructTransformer : ITransformer
{
    public string Prefix;
    public string Transform<T>(T value) => $"{Prefix}<{typeof(T).Name}>:{value}";
}

class BaseHandler
{
    public virtual string Handle<T>(string tag) => $"base<{typeof(T).Name}>:{tag}";
}

class DerivedHandler : BaseHandler
{
    public override string Handle<T>(string tag) => $"derived<{typeof(T).Name}>:{tag}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string BindOn<T>(BaseHandler h, string tag)
    {
        Func<string, string> f = h.Handle<T>;
        return f(tag);
    }
}

interface IStaticProvider
{
    static abstract string GetCode();
    static virtual string GetDefault() => "iface-default";
}

struct AlphaProvider : IStaticProvider
{
    public static string GetCode() => "alpha";
}

struct BetaProvider : IStaticProvider
{
    public static string GetCode() => "beta";
    public static string GetDefault() => "beta-override";
}

class Program
{
    static void CallStaticProvider<T>() where T : IStaticProvider
    {
        Func<string> f1 = T.GetCode;
        Func<string> f2 = T.GetDefault;
        Console.WriteLine($"{f1()}|{f2()}|eq={f1.Equals(f2)}");
    }

    delegate bool TryParseFn<T>(string? s, IFormatProvider? p, out T value);

    static Func<string, IFormatProvider?, T> BindParse<T>() where T : IParsable<T> => T.Parse;

    static TryParseFn<T> BindTryParse<T>() where T : IParsable<T> => T.TryParse;

    static void Main()
    {
        ITransformer t1 = new UpperTransformer();
        Func<int, string> d1 = t1.Transform<int>;
        Func<string, string> d2 = t1.DefaultTransform<string>;
        Console.WriteLine(d1(42));
        Console.WriteLine(d2("hi"));

        ITransformer t2 = new StructTransformer { Prefix = "struct" };
        Func<int, string> d3 = t2.Transform<int>;
        Func<string, string> d4 = t2.DefaultTransform<string>;
        Console.WriteLine(d3(7));
        Console.WriteLine(d4("ok"));

        Console.WriteLine(DerivedHandler.BindOn<object>(new BaseHandler(), "a"));
        Console.WriteLine(DerivedHandler.BindOn<string>(new DerivedHandler(), "b"));

        BaseHandler bh = new DerivedHandler();
        Func<string, string> d5 = bh.Handle<int>;
        Console.WriteLine(d5("c"));

        CallStaticProvider<AlphaProvider>();
        CallStaticProvider<BetaProvider>();
        Console.WriteLine(BindParse<int>()("123", System.Globalization.CultureInfo.InvariantCulture));
        var ok = BindTryParse<int>()("456", System.Globalization.CultureInfo.InvariantCulture, out var parsed);
        Console.WriteLine($"{ok}:{parsed}");
    }
}
