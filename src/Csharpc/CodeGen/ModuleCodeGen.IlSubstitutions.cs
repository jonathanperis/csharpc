using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Csharpc.Frontend.Il;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// ILLink substitutions (embedded ILLink.Substitutions.xml resources and standalone --substitution XMLs), applied
/// under the program's feature switches (runtimeconfig configProperties): method body="stub" constants/defaults,
/// static field constant values, and resources marked action="remove". Standalone --substitution files apply in CLI
/// order after embedded resources, so later rules override earlier ones for the same member.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>Standalone ILLink substitution XML paths (--substitution).</summary>
    public IReadOnlyList<string> SubstitutionFiles { get; init; } = [];

    private sealed record MethodSubstitutionRule(string? AssemblyName, ParsedMethodSignature Signature, string? RawValue, bool HasValue);
    private sealed record FieldSubstitutionRule(string? AssemblyName, string RawValue);

    private readonly Dictionary<(string Type, string Method), List<MethodSubstitutionRule>> _methodSubstitutions = [];
    private readonly Dictionary<(string Type, string Field), List<FieldSubstitutionRule>> _fieldSubstitutions = [];
    private readonly Dictionary<string, HashSet<string>> _removedResourcesByAssembly = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _wildcardRemovedResources = new(StringComparer.Ordinal);
    private Dictionary<string, string>? _runtimeConfigMap;
    private bool _substitutionsApplied;
    private bool? _isEventSourceDisabled;

    internal bool IsEventSourceDisabled => _isEventSourceDisabled ??=
        RuntimeConfigLookup().TryGetValue("System.Diagnostics.Tracing.EventSource.IsSupported", out var v)
        && string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);

    private const string TracingNamespace = "System.Diagnostics.Tracing";
    private const string UpstreamTracingNamespace = Frontend.UpstreamSlice.Prefix + ".System.Diagnostics.Tracing";

    internal static bool IsUpstreamTracingType(ITypeSymbol? type, string name) =>
        type is INamedTypeSymbol { ContainingType: null } named && named.Name == name
        && (IsInNamespace(named, TracingNamespace) || IsInNamespace(named, UpstreamTracingNamespace));

    private Dictionary<string, string> RuntimeConfigLookup()
    {
        if (_runtimeConfigMap is null)
        {
            _runtimeConfigMap = new(StringComparer.Ordinal);
            foreach (var (name, value) in RuntimeConfig) _runtimeConfigMap[name] = value; // last-wins
        }
        return _runtimeConfigMap;
    }

    internal bool HasSubstitutions => _methodSubstitutions.Count > 0 || _fieldSubstitutions.Count > 0;

    private void ApplyIlSubstitutions()
    {
        if (_substitutionsApplied) return;
        _substitutionsApplied = true;

        foreach (var resource in ProgramResources)
        {
            if (resource.Name != "ILLink.Substitutions.xml" && resource.Name != $"{resource.Assembly}.ILLink.Substitutions.xml")
                continue;
            ApplyEmbeddedSubstitution(resource.Bytes, AssemblySimpleName(resource.Assembly));
        }

        foreach (var assembly in Il.Assemblies)
        {
            var xml = TryReadManifestResource(assembly, "ILLink.Substitutions.xml")
                ?? TryReadManifestResource(assembly, $"{assembly.Name}.ILLink.Substitutions.xml");
            if (xml is not null)
                ApplyEmbeddedSubstitution(xml, assembly.Name);
        }

        foreach (var path in SubstitutionFiles)
        {
            XDocument doc;
            try { doc = XDocument.Load(path); }
            catch (XmlException ex)
            {
                throw new CompileError("CSLLVM0011", $"--substitution '{path}': invalid XML: {ex.Message}", null);
            }
            ApplySubstitutionElement(doc.Root, assemblyScope: null);
        }
    }

    private void ApplyEmbeddedSubstitution(byte[] bytes, string assemblyName)
    {
        try { ApplySubstitutionElement(XDocument.Load(new MemoryStream(bytes)).Root, assemblyScope: assemblyName); }
        catch (XmlException) { } // not one ILLink can read either: nothing applies
    }

    private static byte[]? TryReadManifestResource(IlAssembly assembly, string name)
    {
        if (assembly.Pe.PEHeaders.CorHeader is not { } cor || cor.ResourcesDirectory.Size == 0) return null;
        var reader = assembly.Reader;
        foreach (var handle in reader.ManifestResources)
        {
            var resource = reader.GetManifestResource(handle);
            if (!resource.Implementation.IsNil || !reader.StringComparer.Equals(resource.Name, name)) continue;
            var directory = assembly.Pe.GetSectionData(cor.ResourcesDirectory.RelativeVirtualAddress);
            if (resource.Offset < 0 || resource.Offset > directory.Length || directory.Length - (int)resource.Offset < 4) return null;
            var block = directory.GetReader((int)resource.Offset, directory.Length - (int)resource.Offset);
            var length = block.ReadInt32();
            if (length < 0 || length > block.RemainingBytes) return null;
            return block.ReadBytes(length);
        }
        return null;
    }

    private void ApplySubstitutionElement(XElement? element, string? assemblyScope)
    {
        if (element is null || !ConditionHolds(element)) return;
        switch (element.Name.LocalName)
        {
            case "assembly":
                if (((string?)element.Attribute("fullname"))?.Trim() is { Length: > 0 } asmName)
                {
                    var scope = asmName == "*" ? null : AssemblySimpleName(asmName);
                    foreach (var child in element.Elements()) ApplySubstitutionElement(child, scope);
                }
                return;
            case "resource" when (string?)element.Attribute("action") == "remove" && (string?)element.Attribute("name") is { } resName:
                if (assemblyScope is null)
                    _wildcardRemovedResources.Add(resName);
                else
                {
                    if (!_removedResourcesByAssembly.TryGetValue(assemblyScope, out var set))
                        _removedResourcesByAssembly[assemblyScope] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(resName);
                }
                return;
            case "type" when ((string?)element.Attribute("fullname"))?.Trim() is { Length: > 0 } typeName:
                var normType = typeName.Replace('+', '/');
                foreach (var child in element.Elements())
                {
                    if (!ConditionHolds(child)) continue;
                    switch (child.Name.LocalName)
                    {
                        case "method":
                            if ((string?)child.Attribute("body") != "stub") break;
                            if (((string?)child.Attribute("signature"))?.Trim() is not { Length: > 0 } sigAttr) break;
                            var parsed = ParseMethodSignature(sigAttr);
                            if (string.IsNullOrEmpty(parsed.Name)) break;
                            var valueAttr = (string?)child.Attribute("value");
                            var key = (normType, parsed.Name);
                            if (!_methodSubstitutions.TryGetValue(key, out var mlist))
                                _methodSubstitutions[key] = mlist = [];
                            mlist.Add(new MethodSubstitutionRule(assemblyScope, parsed, valueAttr, valueAttr is not null));
                            break;
                        case "field":
                            if (((string?)child.Attribute("name"))?.Trim() is not { Length: > 0 } fieldName) break;
                            if ((string?)child.Attribute("value") is not { } fieldVal) break;
                            var fkey = (normType, fieldName);
                            if (!_fieldSubstitutions.TryGetValue(fkey, out var flist))
                                _fieldSubstitutions[fkey] = flist = [];
                            flist.Add(new FieldSubstitutionRule(assemblyScope, fieldVal));
                            break;
                    }
                }
                return;
            default:
                foreach (var child in element.Elements()) ApplySubstitutionElement(child, assemblyScope);
                return;
        }
    }

    /// <summary>ILLink's feature condition: the switch has `featurevalue`, or is unset and the element is `featuredefault`.</summary>
    private bool ConditionHolds(XElement element)
    {
        if ((string?)element.Attribute("feature") is not { } feature) return true;
        if (!bool.TryParse((string?)element.Attribute("featurevalue"), out var wanted)) return false;
        if (RuntimeConfigLookup().TryGetValue(feature, out var actualValue))
            return bool.TryParse(actualValue, out var actual) && actual == wanted;
        return string.Equals((string?)element.Attribute("featuredefault"), "true", StringComparison.OrdinalIgnoreCase);
    }

    private bool AssemblyScopeMatches(ISymbol symbol, string? scope)
    {
        if (scope is null) return true;
        if (symbol.ContainingAssembly is not { } asm) return false;
        if (string.Equals(asm.Identity.Name, scope, StringComparison.OrdinalIgnoreCase)) return true;
        return MainIl is null
            && SymbolEqualityComparer.Default.Equals(asm, Compilation.Assembly)
            && string.Equals(RootAssemblyName, scope, StringComparison.OrdinalIgnoreCase);
    }

    private MethodSubstitutionRule? FindMethodStubRule(IMethodSymbol method)
    {
        if (!_substitutionsApplied) ApplyIlSubstitutions();
        if (_methodSubstitutions.Count == 0 || method.ContainingType is not { } owner) return null;
        var key = (FormatIllinkTypeName(owner.OriginalDefinition), method.MetadataName);
        if (!_methodSubstitutions.TryGetValue(key, out var rules)) return null;
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (AssemblyScopeMatches(method, rule.AssemblyName)
                && method.Arity == rule.Signature.GenericArity
                && MethodSignatureMatches(method.OriginalDefinition, rule.Signature))
                return rule;
        }
        return null;
    }

    private FieldSubstitutionRule? FindFieldRule(IFieldSymbol field)
    {
        if (!field.IsStatic || field.ContainingType is not { } owner) return null;
        if (!_substitutionsApplied) ApplyIlSubstitutions();
        if (_fieldSubstitutions.Count == 0) return null;
        var key = (FormatIllinkTypeName(owner.OriginalDefinition), field.Name);
        if (!_fieldSubstitutions.TryGetValue(key, out var rules)) return null;
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (AssemblyScopeMatches(field, rule.AssemblyName))
                return rule;
        }
        return null;
    }

    internal bool TryGetSubstitutedMethodStub(IMethodSymbol method, out object? value, out bool hasValue)
    {
        value = null;
        hasValue = false;
        if (method.ReturnsByRef || method.ReturnsByRefReadonly) return false;
        if (FindMethodStubRule(method) is { } rule)
        {
            var retType = method.ReturnType is INamedTypeSymbol rn ? CoreLib.TryMap(rn) ?? rn : method.ReturnType;
            return TryParseSubstitutionValue(retType, rule.RawValue, rule.HasValue, out value, out hasValue);
        }
        return TryGetBuiltinEventSourceStub(method, out value, out hasValue);
    }

    // CsharpcUpstream.dll is sliced from CoreLib without its embedded ILLink.Substitutions.xml.
    // Mirror CoreLib's EventSource.IsSupported=false stubs (Finalize and IsEnabled overloads) plus
    // command-callback registration (EventSource.SendCommand/DoCommand return early when !IsSupported,
    // so EventCommandExecuted can never fire; stubbing RegisterCommandCallback breaks CounterGroup's
    // reachability edge to OnEventSourceCommand -> ReportOutOfBandMessage -> ManifestBuilder/TraceLogging).
    private bool TryGetBuiltinEventSourceStub(IMethodSymbol method, out object? value, out bool hasValue)
    {
        value = null;
        hasValue = false;
        if (!IsEventSourceDisabled || method.IsStatic || method.ContainingType is not { } owner) return false;
        switch (method.Name)
        {
            case "Finalize" when method.Parameters.IsEmpty && method.ReturnsVoid && IsUpstreamTracingType(owner, "EventSource"):
            case "add_EventCommandExecuted" or "remove_EventCommandExecuted" when method.Parameters.Length == 1 && method.ReturnsVoid && IsUpstreamTracingType(owner, "EventSource"):
            case "RegisterCommandCallback" when method.Parameters.IsEmpty && method.ReturnsVoid && IsUpstreamTracingType(owner, "CounterGroup"):
                return true;
            case "IsEnabled" when method.ReturnType.SpecialType == SpecialType.System_Boolean && method.Parameters.Length is 0 or 2 or 3 && IsUpstreamTracingType(owner, "EventSource"):
                value = false;
                hasValue = true;
                return true;
            default:
                return false;
        }
    }

    internal bool TryGetSubstitutedFieldValue(IFieldSymbol field, out object? value)
    {
        value = null;
        if (FindFieldRule(field) is not { } rule) return false;
        var fieldType = field.Type is INamedTypeSymbol fn ? CoreLib.TryMap(fn) ?? fn : field.Type;
        return TryParseSubstitutionValue(fieldType, rule.RawValue, hasRawValue: true, out value, out _);
    }

    internal bool TryGetSubstitutedFieldInt32(IFieldSymbol field, out int intValue)
    {
        intValue = 0;
        if (!TryGetSubstitutedFieldValue(field, out var value)) return false;
        return TryConvertToInt32(field.Type, value, out intValue);
    }

    /// <summary>The value a substitution stubs this parameterless static bool method with, or null.</summary>
    internal bool? SubstitutedSwitch(IMethodSymbol method)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod || method.ReturnType.SpecialType != SpecialType.System_Boolean)
            return null;
        return TryGetSubstitutedMethodStub(method, out var value, out _) && value is bool b ? b : null;
    }

    /// <summary>The 32-bit integer value a substitution stubs this parameterless static method with, or null.</summary>
    internal int? SubstitutedIntStub(IMethodSymbol method)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod) return null;
        return TryGetSubstitutedMethodStub(method, out var value, out _) && TryConvertToInt32(method.ReturnType, value, out var intValue)
            ? intValue : null;
    }

    private static bool TryConvertToInt32(ITypeSymbol type, object? value, out int result)
    {
        var effective = type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } u } ? u : type;
        switch (effective.SpecialType)
        {
            case SpecialType.System_Boolean when value is bool b: result = b ? 1 : 0; return true;
            case SpecialType.System_SByte when value is sbyte sb: result = sb; return true;
            case SpecialType.System_Byte when value is byte by: result = by; return true;
            case SpecialType.System_Int16 when value is short s: result = s; return true;
            case SpecialType.System_UInt16 when value is ushort us: result = us; return true;
            case SpecialType.System_Char when value is char c: result = c; return true;
            case SpecialType.System_Int32 when value is int i: result = i; return true;
            case SpecialType.System_UInt32 when value is uint ui: result = unchecked((int)ui); return true;
            default: result = 0; return false;
        }
    }

    private static bool TryParseSubstitutionValue(ITypeSymbol type, string? rawValue, bool hasRawValue, out object? value, out bool hasValue)
    {
        if (type.SpecialType == SpecialType.System_Void)
        {
            value = null;
            hasValue = false;
            return true;
        }
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
            return TryParseSubstitutionValue(underlying, rawValue, hasRawValue, out value, out hasValue);

        if (!hasRawValue || rawValue is null)
        {
            hasValue = true;
            value = type.SpecialType switch
            {
                SpecialType.System_Boolean => false,
                SpecialType.System_SByte => (sbyte)0,
                SpecialType.System_Byte => (byte)0,
                SpecialType.System_Int16 => (short)0,
                SpecialType.System_UInt16 => (ushort)0,
                SpecialType.System_Char => '\0',
                SpecialType.System_Int32 => 0,
                SpecialType.System_UInt32 => 0u,
                SpecialType.System_Int64 or SpecialType.System_IntPtr => 0L,
                SpecialType.System_UInt64 or SpecialType.System_UIntPtr => 0UL,
                SpecialType.System_Single => 0.0f,
                SpecialType.System_Double => 0.0,
                _ => null,
            };
            if (value is null) hasValue = false;
            return true;
        }

        hasValue = true;
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                if (bool.TryParse(rawValue, out var b)) { value = b; return true; }
                if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bi)) { value = bi != 0; return true; }
                value = null; return false;
            case SpecialType.System_SByte:
                if (sbyte.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sb)) { value = sb; return true; }
                value = null; return false;
            case SpecialType.System_Byte:
                if (byte.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var by)) { value = by; return true; }
                value = null; return false;
            case SpecialType.System_Int16:
                if (short.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) { value = s; return true; }
                value = null; return false;
            case SpecialType.System_UInt16:
                if (ushort.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)) { value = us; return true; }
                value = null; return false;
            case SpecialType.System_Char:
                if (ushort.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var chCode)) { value = (char)chCode; return true; }
                if (rawValue.Length == 1) { value = rawValue[0]; return true; }
                value = null; return false;
            case SpecialType.System_Int32:
                if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) { value = i; return true; }
                value = null; return false;
            case SpecialType.System_UInt32:
                if (uint.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ui)) { value = ui; return true; }
                value = null; return false;
            case SpecialType.System_Int64 or SpecialType.System_IntPtr:
                if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { value = l; return true; }
                value = null; return false;
            case SpecialType.System_UInt64 or SpecialType.System_UIntPtr:
                if (ulong.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ul)) { value = ul; return true; }
                value = null; return false;
            case SpecialType.System_Single:
                if (float.TryParse(rawValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var f)) { value = f; return true; }
                value = null; return false;
            case SpecialType.System_Double:
                if (double.TryParse(rawValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var d)) { value = d; return true; }
                value = null; return false;
            case SpecialType.System_String:
                value = rawValue; return true;
            default:
                value = null; return false;
        }
    }

    /// <summary>
    /// A static bool property marked [FeatureSwitchDefinition("name")] whose switch the program's runtime configuration sets: its value, as
    /// ILCompiler substitutes it (System.Linq.Enumerable.IsSizeOptimized, which NativeAOT's targets set to true). Null otherwise; the getter
    /// then runs and reads the same configuration through AppContext.
    /// </summary>
    internal bool? FeatureSwitchDefinitionValue(IMethodSymbol method)
    {
        if (method is not { IsStatic: true, MethodKind: MethodKind.PropertyGet, Parameters.IsEmpty: true, ReturnType.SpecialType: SpecialType.System_Boolean }
            || method.AssociatedSymbol is not IPropertySymbol property) return null;
        foreach (var attribute in property.GetAttributes())
            if (IsType(attribute.AttributeClass, "System.Diagnostics.CodeAnalysis", "FeatureSwitchDefinitionAttribute") && attribute.ConstructorArguments is [{ Value: string name }])
            {
                if (RuntimeConfigLookup().TryGetValue(name, out var actual) && bool.TryParse(actual, out var configured)) return configured;
            }
        return null;
    }

    /// <summary>Whether a substitution removes this manifest resource of the IL assembly.</summary>
    internal bool IsResourceRemoved(IlAssembly assembly, string resourceName) => IsResourceRemoved(assembly.Name, resourceName);

    internal bool IsProgramResourceRemoved(string assemblyName, string resourceName) => IsResourceRemoved(assemblyName, resourceName);

    private bool IsResourceRemoved(string assemblyName, string resourceName)
    {
        if (!_substitutionsApplied) ApplyIlSubstitutions();
        if (_wildcardRemovedResources.Contains(resourceName)) return true;
        var simple = AssemblySimpleName(assemblyName);
        return _removedResourcesByAssembly.TryGetValue(simple, out var set) && set.Contains(resourceName);
    }
}
