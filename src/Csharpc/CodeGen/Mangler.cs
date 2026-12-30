using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Symbol mangling, loosely modelled on the Itanium C++ ABI and Rust's v0 scheme
/// (docs/03-lowering.md#symbol-mangling):
///
///   _CN &lt;len&gt;&lt;ns&gt;... &lt;len&gt;&lt;type&gt;... &lt;len&gt;&lt;member&gt; E &lt;param-types&gt;
///
///   Program.Fib(int)          =>  _CN7Program3FibEi
///   Geo.Shape.Area()          =>  _CN3Geo5Shape4AreaEv
///   Geo.Circle..ctor(double)  =>  _CN3Geo6Circle4ctorEd
///
/// Names are length-prefixed, so compiler-generated names like "&lt;Main&gt;$" need no escaping.
/// </summary>
public static class Mangler
{
    [ThreadStatic] private static StringBuilder? t_sb;
    private static readonly ConditionalWeakTable<INamespaceSymbol, string> s_namespaceNames = new();

    private static StringBuilder AcquireBuilder()
    {
        var sb = t_sb ??= new StringBuilder(128);
        sb.Clear();
        sb.Append("_CN");
        return sb;
    }

    public static string Method(IMethodSymbol method)
    {
        var sb = AcquireBuilder();
        AppendAssembly(sb, method);
        AppendPath(sb, method.ContainingSymbol);
        var name = method.MethodKind switch
        {
            MethodKind.Constructor => "ctor",
            MethodKind.StaticConstructor => "cctor",
            _ => method.Name,
        };
        AppendName(sb, name);
        if (method.IsGenericMethod) AppendTypeArguments(sb, method.TypeArguments);
        sb.Append('E');
        if (method.Parameters.IsEmpty) sb.Append('v');
        foreach (var p in method.Parameters)
        {
            if (p.RefKind != RefKind.None) sb.Append('R');
            AppendType(sb, p.Type);
        }
        return sb.ToString();
    }

    public static string StaticField(IFieldSymbol field)
    {
        var sb = AcquireBuilder();
        AppendAssembly(sb, field);
        AppendPath(sb, field.ContainingType);
        AppendName(sb, field.Name);
        return sb.Append('E').ToString();
    }

    public static string TypeSymbol(INamedTypeSymbol type, string suffix)
    {
        var sb = AcquireBuilder();
        AppendAssembly(sb, type);
        AppendPath(sb, type);
        AppendName(sb, suffix);
        return sb.Append('E').ToString();
    }

    public static string Type(ITypeSymbol type)
    {
        var sb = AcquireBuilder();
        AppendType(sb, type);
        return sb.ToString();
    }

    private static readonly AsyncLocal<Func<INamedTypeSymbol, string?>?> s_realNameOf = new();
    [ThreadStatic] private static Dictionary<INamedTypeSymbol, string>? s_metadataNameCache;
    [ThreadStatic] private static Func<INamedTypeSymbol, string?>? s_metadataNameCacheOwner;

    /// <summary>Set by codegen: the BCL name a corelib shadow type stands for (CoreLib.RealNameOf).</summary>
    public static Func<INamedTypeSymbol, string?>? RealNameOf
    {
        get => s_realNameOf.Value;
        set
        {
            s_realNameOf.Value = value;
            s_metadataNameCache?.Clear();
            s_metadataNameCacheOwner = null;
        }
    }

    internal static void ClearCaches()
    {
        s_metadataNameCache?.Clear();
        s_metadataNameCacheOwner = null;
    }

    /// <summary>
    /// CLR-style metadata name ("Ns.Outer+Inner", "Box`1[System.Int32]"), used for Type.FullName /
    /// default ToString(). Like the CLR, a type nested in a generic type lists the type arguments of
    /// the whole chain on the innermost name: "List`1+Enumerator[System.Int32]".
    /// </summary>
    public static string MetadataName(INamedTypeSymbol type)
    {
        var owner = s_realNameOf.Value;
        Dictionary<INamedTypeSymbol, string>? cache = null;
        if (owner is not null)
        {
            if (!ReferenceEquals(s_metadataNameCacheOwner, owner))
            {
                s_metadataNameCache = new Dictionary<INamedTypeSymbol, string>(ReferenceEqualityComparer.Instance);
                s_metadataNameCacheOwner = owner;
            }
            cache = s_metadataNameCache;
            if (cache!.TryGetValue(type, out var cached)) return cached;
        }
        var name = DefinitionName(type);
        if (!type.IsDefinition)
        {
            // Fast path for non-nested generic types (the common case).
            if (type.ContainingType is null)
            {
                var args = type.TypeArguments;
                if (args.Length > 0) name = FormatGenericArgs(name, args);
            }
            else
            {
                List<ITypeSymbol>? arguments = null;
                for (var t = type; t is not null; t = t.ContainingType)
                    if (t.TypeArguments.Length > 0)
                    {
                        arguments ??= [];
                        for (var k = t.TypeArguments.Length - 1; k >= 0; k--) arguments.Add(t.TypeArguments[k]);
                    }
                if (arguments is { Count: > 0 })
                {
                    arguments.Reverse();
                    var sb = new StringBuilder(name.Length + arguments.Count * 16);
                    sb.Append(name).Append('[');
                    for (var i = 0; i < arguments.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(TypeName(arguments[i]));
                    }
                    sb.Append(']');
                    name = sb.ToString();
                }
            }
        }
        if (cache is not null) cache[type] = name;
        return name;

        static string FormatGenericArgs(string baseName, System.Collections.Immutable.ImmutableArray<ITypeSymbol> args)
        {
            if (args.Length == 1) return $"{baseName}[{TypeName(args[0])}]";
            var sb = new StringBuilder(baseName.Length + args.Length * 16);
            sb.Append(baseName).Append('[');
            for (var i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(TypeName(args[i]));
            }
            sb.Append(']');
            return sb.ToString();
        }

        static string DefinitionName(INamedTypeSymbol type)
        {
            if (RealNameOf?.Invoke(type) is { } real) return real;
            if (type.ContainingType is { } outer) return DefinitionName(outer.OriginalDefinition) + "+" + type.MetadataName;
            // A type of the CoreLib slice (CsharpcCoreLib.Upstream.System.X) is named as the BCL names it, as a shadow is: an InvalidCastException
            // to TraceLogging's EventPayload says 'System.Diagnostics.Tracing.EventPayload'.
            if (type.ContainingNamespace is { IsGlobalNamespace: false } ns)
            {
                var nsName = s_namespaceNames.GetValue(ns, static n => Frontend.UpstreamSlice.RealNamespace(n.ToDisplayString()));
                return nsName + "." + type.MetadataName;
            }
            return type.MetadataName;
        }

        static string TypeName(ITypeSymbol t) => t switch
        {
            INamedTypeSymbol n => MetadataName(n),
            IArrayTypeSymbol a => TypeName(a.ElementType) + (a.IsSZArray ? "[]" : a.Rank == 1 ? "[*]" : "[" + new string(',', a.Rank - 1) + "]"),
            IPointerTypeSymbol p => TypeName(p.PointedAtType) + "*",
            IFunctionPointerTypeSymbol fp => TypeName(fp.Signature.ReturnType) + (fp.Signature.RefKind != RefKind.None ? "&" : "")
                + "(" + string.Join(", ", fp.Signature.Parameters.Select(p => TypeName(p.Type) + (p.RefKind != RefKind.None ? "&" : ""))) + ")",
            _ => t.Name,
        };
    }

    private static void AppendTypeArguments(StringBuilder sb, System.Collections.Immutable.ImmutableArray<ITypeSymbol> arguments)
    {
        sb.Append('I');
        foreach (var t in arguments) AppendType(sb, t);
        sb.Append('E');
    }

    private static void AppendPath(StringBuilder sb, ISymbol? symbol)
    {
        switch (symbol)
        {
            case null:
            case INamespaceSymbol { IsGlobalNamespace: true }:
                return;
            case IMethodSymbol containingMethod: // local functions nest under their declaring method
                AppendPath(sb, containingMethod.ContainingSymbol);
                AppendName(sb, containingMethod.MethodKind == MethodKind.Constructor ? "ctor" : containingMethod.Name);
                return;
            default:
                AppendPath(sb, symbol.ContainingSymbol);
                AppendName(sb, symbol.MetadataName);
                if (symbol is INamedTypeSymbol { IsDefinition: false, TypeArguments.Length: > 0 } constructed)
                    AppendTypeArguments(sb, constructed.TypeArguments);
                return;
        }
    }

    private static void AppendAssembly(StringBuilder sb, ISymbol symbol)
    {
        for (var ns = symbol as INamespaceSymbol ?? symbol.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
            if (ns.ContainingNamespace is { IsGlobalNamespace: true } && ns.Name == "CsharpcCoreLib")
                return;
        var assembly = symbol.ContainingAssembly;
        if (assembly is null) return;
        var name = assembly.Name;
        if (name.Length == 0 || name is "CsharpcCoreLib" or "CsharpcUpstream" or "System.Private.CoreLib" or "mscorlib" or "netstandard")
            return;
        sb.Append('A');
        AppendName(sb, name);
    }

    private static void AppendName(StringBuilder sb, string name) =>
        sb.Append(Ascii.IsValid(name) ? name.Length : Encoding.UTF8.GetByteCount(name)).Append(name);

    private static void AppendType(StringBuilder sb, ITypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Void: sb.Append('v'); return;
            case SpecialType.System_Boolean: sb.Append('b'); return;
            case SpecialType.System_Char: sb.Append('w'); return;
            case SpecialType.System_SByte: sb.Append('a'); return;
            case SpecialType.System_Byte: sb.Append('h'); return;
            case SpecialType.System_Int16: sb.Append('s'); return;
            case SpecialType.System_UInt16: sb.Append('t'); return;
            case SpecialType.System_Int32: sb.Append('i'); return;
            case SpecialType.System_UInt32: sb.Append('j'); return;
            case SpecialType.System_Int64: sb.Append('l'); return;
            case SpecialType.System_UInt64: sb.Append('m'); return;
            case SpecialType.System_Single: sb.Append('f'); return;
            case SpecialType.System_Double: sb.Append('d'); return;
            case SpecialType.System_String: sb.Append('u'); return;
            case SpecialType.System_Object: sb.Append('o'); return;
        }
        if (type is ITypeParameterSymbol tp)
        {
            sb.Append('T');
            AppendName(sb, tp.Name);
            return;
        }
        if (type is IArrayTypeSymbol array)
        {
            sb.Append('A');
            if (array.Rank > 1) sb.Append(array.Rank);
            AppendType(sb, array.ElementType);
            return;
        }
        if (type is IPointerTypeSymbol ptr)
        {
            sb.Append('P');
            AppendType(sb, ptr.PointedAtType);
            return;
        }
        if (type is IFunctionPointerTypeSymbol fp)
        {
            if (fp.Signature.CallingConvention == System.Reflection.Metadata.SignatureCallingConvention.Default)
                sb.Append("Fp");
            else
                sb.Append("Up").Append((int)fp.Signature.CallingConvention);
            if (fp.Signature.RefKind != RefKind.None) sb.Append('R');
            AppendType(sb, fp.Signature.ReturnType);
            sb.Append('_').Append(fp.Signature.Parameters.Length);
            foreach (var p in fp.Signature.Parameters)
            {
                if (p.RefKind != RefKind.None) sb.Append('R');
                AppendType(sb, p.Type);
            }
            foreach (var mod in fp.Signature.UnmanagedCallingConventionTypes)
                AppendType(sb, mod);
            sb.Append('E');
            return;
        }
        sb.Append('N');
        AppendAssembly(sb, type);
        AppendPath(sb, type);
        if (type is INamedTypeSymbol { TypeArguments.Length: > 0 } generic)
        {
            sb.Append('I');
            foreach (var argument in generic.TypeArguments) AppendType(sb, argument);
            sb.Append('E');
        }
        sb.Append('E');
    }
}
