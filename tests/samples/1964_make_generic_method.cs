using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;

interface ITarget
{
    static abstract string Label();
    public static string Describe<T>() where T : ITarget => T.Label();
}

class Alpha : ITarget
{
    public static string Label() => "alpha";
}

class Beta : ITarget
{
    public static string Label() => "beta";
}

interface IImpl : ITarget
{
    static string ITarget.Label() => "impl";
}

interface ISub : IImpl { }

interface ILeft : ITarget
{
    static string ITarget.Label() => "left";
}

interface IRight : ITarget
{
    static string ITarget.Label() => "right";
}

interface IDiamondFixed : ILeft, IRight
{
    static string ITarget.Label() => "fixed";
}

interface IGen<T> { }

class Gen<T> : IGen<T> where T : ITarget
{
    public static string Call() => "gen:" + T.Label();
}

class Box
{
    public static void NonGeneric() { }
    public static string Echo<T>(T value) => $"{typeof(T).Name}:{value}";
    public static string TypeName<T>() => typeof(T).Name;
    public string InstanceEcho<T>(T value) => $"inst:{typeof(T).Name}:{value}";
}

static class PromotedSpec
{
    public static Type Reveal<T>(T value) => typeof(KeyValuePair<int, string>);
}

static class LatePromoter
{
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Testing deferred typeof promotion")]
    public static Type Stage1() => (Type)typeof(LatePromoter).GetMethod(nameof(Stage2))!.Invoke(null, null)!;

    public static Type Stage2() => PromotedSpec.Reveal(new Alpha());
}

class GenericOwner<TOuter>
{
    public static string Pair<TInner>(TOuter a, TInner b) => $"{typeof(TOuter).Name}/{typeof(TInner).Name}:{a}:{b}";
}

class Program
{
    static Type GetBetaType() => typeof(Beta);

    static void Check(string label, Action act)
    {
        try
        {
            act();
            Console.WriteLine($"{label}: OK");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: ERR {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void Register(Type service, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type impl) { }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Testing MakeGenericMethod")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Testing MakeGenericType")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Testing MakeGenericMethod")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Testing MakeGenericMethod promotion")]
    static void Main()
    {
        _ = typeof(PromotedSpec).GetMethod(nameof(PromotedSpec.Reveal));
        var typeNameDef = typeof(Box).GetMethod(nameof(Box.TypeName))!;
        Register(typeof(IGen<>), typeof(Gen<>));
        Type subService = typeof(IGen<ISub>);
        Console.WriteLine("direct=" + ITarget.Describe<Alpha>());

        var describeDef = typeof(ITarget).GetMethod(nameof(ITarget.Describe))!;
        Console.WriteLine($"def: isGen={describeDef.IsGenericMethod} isDef={describeDef.IsGenericMethodDefinition} contains={describeDef.ContainsGenericParameters}");

        var describeBeta = describeDef.MakeGenericMethod(GetBetaType());
        Console.WriteLine($"closed: isGen={describeBeta.IsGenericMethod} isDef={describeBeta.IsGenericMethodDefinition} contains={describeBeta.ContainsGenericParameters}");
        Console.WriteLine("closed.Invoke=" + describeBeta.Invoke(null, null));
        Console.WriteLine("args=" + string.Join(",", Array.ConvertAll(describeBeta.GetGenericArguments(), t => t.Name)));
        Console.WriteLine("sameDef=" + (describeBeta.GetGenericMethodDefinition() == describeDef));
        Console.WriteLine("sameClosed=" + (describeBeta == describeDef.MakeGenericMethod(typeof(Beta))));
        Console.WriteLine("subMethod=" + describeDef.MakeGenericMethod(typeof(ISub)).Invoke(null, null));
        Console.WriteLine("diamondFixed=" + describeDef.MakeGenericMethod(typeof(IDiamondFixed)).Invoke(null, null));
        Console.WriteLine("subType=" + typeof(Gen<>).MakeGenericType(subService.GetGenericArguments()).GetMethod(nameof(Gen<Alpha>.Call))!.Invoke(null, null));

        var echoDef = typeof(Box).GetMethod(nameof(Box.Echo))!;
        Console.WriteLine("echoInt=" + echoDef.MakeGenericMethod(typeof(int)).Invoke(null, [42]));
        Console.WriteLine("echoStr=" + echoDef.MakeGenericMethod(typeof(string)).Invoke(null, ["hi"]));
        Console.WriteLine("echoList=" + echoDef.MakeGenericMethod(typeof(List<int>)).Invoke(null, [new List<int> { 1, 2 }]));
        Console.WriteLine("echoSb=" + echoDef.MakeGenericMethod(typeof(StringBuilder)).Invoke(null, [new StringBuilder("sb")]));

        var instDef = typeof(Box).GetMethod(nameof(Box.InstanceEcho))!;
        Console.WriteLine("instEcho=" + instDef.MakeGenericMethod(typeof(int)).Invoke(new Box(), [7]));

        var pairDef = typeof(GenericOwner<int>).GetMethod(nameof(GenericOwner<int>.Pair))!;
        Console.WriteLine("pair=" + pairDef.MakeGenericMethod(typeof(string)).Invoke(null, [10, "ok"]));

        Type promotedType = (Type)typeof(LatePromoter).GetMethod(nameof(LatePromoter.Stage1))!.Invoke(null, null)!;
        Console.WriteLine("promotedType=" + typeNameDef.MakeGenericMethod(promotedType).Invoke(null, null));

        Check("null-arr", () => echoDef.MakeGenericMethod(null!));
        Check("null-elem", () => echoDef.MakeGenericMethod(new Type[] { null! }));
        Check("arity", () => echoDef.MakeGenericMethod(typeof(int), typeof(string)));
        Check("non-gen-make", () => typeof(Box).GetMethod(nameof(Box.NonGeneric))!.MakeGenericMethod(typeof(int)));
        Check("non-gen-def", () => typeof(Box).GetMethod(nameof(Box.NonGeneric))!.GetGenericMethodDefinition());
    }
}
