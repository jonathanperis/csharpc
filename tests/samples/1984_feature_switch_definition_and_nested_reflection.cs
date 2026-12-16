// Built-in AOT feature switches (RuntimeFeature, [FeatureSwitchDefinition]) and nested-type reflection under [DynamicallyAccessedMembers].
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

Console.WriteLine($"dyn={RuntimeFeature.IsDynamicCodeSupported}:{RuntimeFeature.IsDynamicCodeCompiled}");
Console.WriteLine($"sizeOpt={SwitchHolder.IsSizeOptimized}");
Console.WriteLine($"resKeys={SwitchHolder.UseResourceKeys}");
Inspect(typeof(NestedHost));

static void Inspect([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicNestedTypes | DynamicallyAccessedMemberTypes.NonPublicNestedTypes)] Type type)
{
    var names = type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal);
    Console.WriteLine(string.Join(",", names));
    Console.WriteLine(type.GetNestedType("PublicNested", BindingFlags.Public | BindingFlags.NonPublic)?.Name ?? "null");
    Console.WriteLine(type.GetNestedType("PrivateNested", BindingFlags.NonPublic)?.Name ?? "null");
    Console.WriteLine(type.GetNestedType("Missing", BindingFlags.Public | BindingFlags.NonPublic) == null);
}

static class SwitchHolder
{
    [FeatureSwitchDefinition("System.Linq.Enumerable.IsSizeOptimized")]
    public static bool IsSizeOptimized => AppContext.TryGetSwitch("System.Linq.Enumerable.IsSizeOptimized", out var v) && v;

    [FeatureSwitchDefinition("System.Resources.UseSystemResourceKeys")]
    public static bool UseResourceKeys => AppContext.TryGetSwitch("System.Resources.UseSystemResourceKeys", out var v) && v;
}

class NestedHost
{
    public class PublicNested { }
    private class PrivateNested { }
}
