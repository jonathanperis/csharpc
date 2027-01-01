using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Unified interop metadata reader for both C# source symbols and compiled IL metadata (ECMA-335 pseudo-custom
/// attributes `[In]`, `[Out]`, `[MarshalAs]`, `[PreserveSig]`, `[FieldOffset]`, `[StructLayout]`, and
/// `[UnmanagedFunctionPointer]`), since Roslyn's PE symbols omit pseudo-custom attributes from GetAttributes().
/// </summary>
public sealed partial class ModuleCodeGen
{
    internal sealed record MarshalSpec(int UnmanagedType, int? ArraySubType = null, int? SizeConst = null, int? SizeParamIndex = null);

    internal sealed record ParamMarshalFacts(bool HasIn, bool HasOut, MarshalSpec? MarshalAs);

    internal sealed record FieldMarshalFacts(int? Offset, MarshalSpec? MarshalAs);

    internal static MarshalSpec? ParseMarshalBlob(MetadataReader reader, BlobHandle handle)
    {
        if (handle.IsNil) return null;
        var br = reader.GetBlobReader(handle);
        if (br.RemainingBytes == 0) return null;
        int unmanagedType = br.ReadByte();
        int? arraySubType = null, sizeConst = null, sizeParamIndex = null;
        if (unmanagedType == 0x17 /* ByValTStr */)
        {
            if (br.RemainingBytes > 0 && br.TryReadCompressedInteger(out var sc)) sizeConst = sc;
        }
        else if (unmanagedType == 0x1e /* ByValArray */)
        {
            if (br.RemainingBytes > 0 && br.TryReadCompressedInteger(out var sc)) sizeConst = sc;
            if (br.RemainingBytes > 0)
            {
                int elem = br.ReadByte();
                if (elem != 0x50 /* NATIVE_TYPE_MAX */) arraySubType = elem;
            }
        }
        else if (unmanagedType == 0x2a /* LPArray */)
        {
            if (br.RemainingBytes > 0)
            {
                int elem = br.ReadByte();
                if (elem != 0x50 /* NATIVE_TYPE_MAX */) arraySubType = elem;
            }
            if (br.RemainingBytes > 0 && br.TryReadCompressedInteger(out var paramIdx))
            {
                if (br.RemainingBytes == 0)
                    sizeParamIndex = paramIdx;
                else if (br.TryReadCompressedInteger(out var sc))
                {
                    sizeConst = sc;
                    if (br.RemainingBytes > 0 && br.TryReadCompressedInteger(out var flags) && (flags & 1) != 0)
                        sizeParamIndex = paramIdx;
                }
            }
        }
        return new MarshalSpec(unmanagedType, arraySubType, sizeConst, sizeParamIndex);
    }

    private static MarshalSpec? MarshalSpecFromAttributes(System.Collections.Immutable.ImmutableArray<AttributeData> attributes)
    {
        var attr = attributes.FirstOrDefault(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "MarshalAsAttribute"));
        if (attr is null || attr.ConstructorArguments.Length == 0 || attr.ConstructorArguments[0].Value is null) return null;
        var unmanagedType = Convert.ToInt32(attr.ConstructorArguments[0].Value);
        int? subType = null, sizeConst = null, sizeParamIndex = null;
        foreach (var kv in attr.NamedArguments)
        {
            if (kv.Value.Value is null) continue;
            switch (kv.Key)
            {
                case "ArraySubType": subType = Convert.ToInt32(kv.Value.Value); break;
                case "SizeConst": sizeConst = Convert.ToInt32(kv.Value.Value); break;
                case "SizeParamIndex": sizeParamIndex = Convert.ToInt32(kv.Value.Value); break;
            }
        }
        return new MarshalSpec(unmanagedType, subType, sizeConst, sizeParamIndex);
    }

    /// <summary>Reads [In], [Out], and [MarshalAs] for a parameter (<paramref name="ordinal"/> &gt;= 0) or return value (<c>-1</c>).</summary>
    internal ParamMarshalFacts ParameterMarshalInfo(IMethodSymbol method, int ordinal)
    {
        var def = method.OriginalDefinition;
        if (def.MetadataToken != 0 && Il.OwnerOf(def) is { } owner)
        {
            var seq = ordinal + 1;
            var md = owner.MethodDefinitionOf(def);
            foreach (var ph in md.GetParameters())
            {
                var row = owner.Reader.GetParameter(ph);
                if (row.SequenceNumber != seq) continue;
                var hasIn = (row.Attributes & ParameterAttributes.In) != 0;
                var hasOut = (row.Attributes & ParameterAttributes.Out) != 0;
                var spec = (row.Attributes & ParameterAttributes.HasFieldMarshal) != 0
                    ? ParseMarshalBlob(owner.Reader, row.GetMarshallingDescriptor())
                    : null;
                return new ParamMarshalFacts(hasIn, hasOut, spec);
            }
            return new ParamMarshalFacts(false, false, null);
        }
        var attrs = ordinal < 0 ? def.GetReturnTypeAttributes() : def.Parameters[ordinal].GetAttributes();
        var srcIn = attrs.Any(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "InAttribute"));
        var srcOut = attrs.Any(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "OutAttribute"));
        if (ordinal >= 0)
        {
            var rk = def.Parameters[ordinal].RefKind;
            if (rk == RefKind.Out) srcOut = true;
            else if (rk is RefKind.In or RefKind.RefReadOnlyParameter) srcIn = true;
        }
        return new ParamMarshalFacts(srcIn, srcOut, MarshalSpecFromAttributes(attrs));
    }

    /// <summary>Reads [FieldOffset] and [MarshalAs] for a field from source or IL metadata.</summary>
    internal FieldMarshalFacts ReadFieldMarshalInfo(IFieldSymbol field)
    {
        var def = field.OriginalDefinition;
        if (def.MetadataToken != 0 && Il.OwnerOf(field.ContainingType.OriginalDefinition) is { } owner)
        {
            var row = owner.FieldDefinitionOf(def);
            int? offset = row.GetOffset() is >= 0 and var o ? o : null;
            var spec = ParseMarshalBlob(owner.Reader, row.GetMarshallingDescriptor());
            return new FieldMarshalFacts(offset, spec);
        }
        var attrs = def.GetAttributes();
        int? declared = attrs.FirstOrDefault(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "FieldOffsetAttribute"))
            ?.ConstructorArguments.FirstOrDefault().Value is { } d ? Convert.ToInt32(d) : null;
        if (declared < 0)
            throw new NativeLayoutException(false, $"invalid negative [FieldOffset] ({declared}) on '{def.Name}'");
        return new FieldMarshalFacts(declared, MarshalSpecFromAttributes(attrs));
    }

    /// <summary>StructLayout (Kind: Sequential=0, Explicit=2, Auto=3; CharSet: None=1, Ansi=2, Unicode=3, Auto=4).</summary>
    internal (int Kind, int Pack, int Size, int CharSet) ReadStructLayoutFacts(INamedTypeSymbol type)
    {
        var def = type.OriginalDefinition;
        if (def.MetadataToken != 0 && Il.OwnerOf(def) is { } owner)
        {
            var td = owner.TypeDefinitionOf(def);
            var layout = td.GetLayout();
            var kind = (td.Attributes & TypeAttributes.LayoutMask) switch
            {
                TypeAttributes.SequentialLayout => 0,
                TypeAttributes.ExplicitLayout => 2,
                _ => 3,
            };
            var charSet = (td.Attributes & TypeAttributes.StringFormatMask) switch
            {
                TypeAttributes.UnicodeClass => 3,
                TypeAttributes.AutoClass => 4,
                _ => 2,
            };
            return (kind, layout.PackingSize, layout.Size, charSet);
        }
        var attribute = def.GetAttributes().FirstOrDefault(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "StructLayoutAttribute"));
        int Named(string name) => attribute?.NamedArguments.FirstOrDefault(n => n.Key == name).Value.Value is { } n ? Convert.ToInt32(n) : 0;
        return (attribute?.ConstructorArguments.FirstOrDefault().Value is { } k ? Convert.ToInt32(k) : def.TypeKind == TypeKind.Struct ? 0 : 3,
            Named("Pack"), Named("Size"), attribute is null ? 2 : Named("CharSet") is var c and not 0 ? c : 2);
    }

    /// <summary>True unless [DllImport(..., PreserveSig = false)] is specified.</summary>
    internal bool IsPreserveSig(IMethodSymbol method)
    {
        var def = method.OriginalDefinition;
        if (def.MetadataToken != 0 && Il.OwnerOf(def) is { } owner)
            return (owner.MethodDefinitionOf(def).ImplAttributes & MethodImplAttributes.PreserveSig) != 0;
        var dllImport = def.GetAttributes().FirstOrDefault(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "DllImportAttribute"));
        if (dllImport is not null)
        {
            var arg = dllImport.NamedArguments.FirstOrDefault(n => n.Key == "PreserveSig");
            if (arg.Key is not null && arg.Value.Value is bool b) return b;
        }
        return true;
    }

    /// <summary>Reads [UnmanagedFunctionPointer] CharSet and SetLastError for a delegate type.</summary>
    internal (CharSet CharSet, bool SetLastError) UnmanagedFunctionPointerInfo(INamedTypeSymbol delegateType)
    {
        var attr = delegateType.OriginalDefinition.GetAttributes()
            .FirstOrDefault(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "UnmanagedFunctionPointerAttribute"));
        if (attr is null) return (CharSet.Ansi, false);
        var charSet = CharSet.Ansi;
        var setLastError = false;
        foreach (var kv in attr.NamedArguments)
        {
            if (kv.Key == "CharSet" && kv.Value.Value is { } cs) charSet = (CharSet)Convert.ToInt32(cs);
            else if (kv.Key == "SetLastError" && kv.Value.Value is bool sle) setLastError = sle;
        }
        return (charSet, setLastError);
    }

    internal int StringEncodingFor(MarshalSpec? spec, int defaultCharSet) => spec?.UnmanagedType switch
    {
        0x15 /* LPWStr */ => StringUtf16,
        0x14 /* LPStr */ => StringAnsi,
        0x30 /* LPUTF8Str */ => StringUtf8,
        0x16 /* LPTStr */ => Types.Target.IsWindows ? StringUtf16 : StringUtf8,
        _ => (defaultCharSet == 3 || (defaultCharSet == 4 && Types.Target.IsWindows)) ? StringUtf16 : StringAnsi,
    };

    internal int StringEncodingFor(MarshalSpec? spec, CharSet defaultCharSet) =>
        StringEncodingFor(spec, defaultCharSet switch
        {
            CharSet.Unicode => 3,
            CharSet.Auto => 4,
            _ => 2,
        });

    internal int BoolMarshalSize(MarshalSpec? spec, int? paramIndex = null)
    {
        if (spec?.UnmanagedType == 0x25 /* VariantBool */)
        {
            if (!Types.Target.IsWindows)
                throw new MarshalDirectivePInvokeException(
                    paramIndex is >= 0
                        ? $"Cannot marshal 'parameter #{paramIndex.Value + 1}': Invalid managed/unmanaged type combination (booleans must be paired with I1, U1, or Bool)."
                        : "Cannot marshal 'return value': Invalid managed/unmanaged type combination (booleans must be paired with I1, U1, or Bool).");
            return 2;
        }
        return spec?.UnmanagedType switch { 3 or 4 => 1, _ => 4 };
    }

    internal static bool CharUnicodeFor(MarshalSpec? spec, bool unicodeDefault) =>
        spec?.UnmanagedType switch { 5 or 6 => true, 3 or 4 => false, _ => unicodeDefault };
}
