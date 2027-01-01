using System.Collections.Frozen;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

internal delegate LLVMValueRef IntrinsicHandler(FunctionCodeGen g, IInvocationOperation invocation);
internal delegate LLVMValueRef PropertyHandler(FunctionCodeGen g, IPropertyReferenceOperation property);
internal delegate LLVMValueRef ConstructorHandler(FunctionCodeGen g, IObjectCreationOperation creation);

/// <summary>
/// The bootstrap "corelib": library (BCL) members that csharpc lowers directly to LLVM intrinsics,
/// libm or csrt calls. Roslyn still binds user code against the real .NET reference assemblies, so
/// overload resolution is exact; we just supply the implementation. This table shrinks as the
/// C# corelib grows (docs/04-runtime.md).
/// </summary>
internal static class Intrinsics
{
    public static string Key(IMethodSymbol m) =>
        $"{TypeName(m.ContainingType)}.{m.Name}({string.Join(", ", m.Parameters.Select(p => TypeName(p.Type)))})";

    private static string PropertyKey(IPropertySymbol p) =>
        p.IsIndexer
            ? $"{TypeName(p.ContainingType)}.this[{string.Join(", ", p.Parameters.Select(x => TypeName(x.Type)))}]"
            : $"{TypeName(p.ContainingType)}.{p.Name}";

    private static readonly SymbolDisplayFormat s_keyFormat = SymbolDisplayFormat.CSharpErrorMessageFormat
        .RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)
        .RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNotNullableReferenceTypeModifier);

    internal static string TypeName(ITypeSymbol t) => t.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(s_keyFormat);

    public static bool TryGet(IMethodSymbol method, out IntrinsicHandler handler)
    {
        if (s_methodNames.Contains(method.Name) && s_methods.TryGetValue(Key(method.OriginalDefinition), out handler!)) return true;
        // `base.Finalize()` at the end of a destructor compiled by csc, reaching a library class (CriticalFinalizerObject,
        // SafeHandle, ...): library classes declare no finalizers here (ADR 0021), so there is nothing to run.
        if (method is { Name: "Finalize", IsStatic: false, ReturnsVoid: true, Parameters.IsEmpty: true })
        {
            handler = (_, _) => default;
            return true;
        }
        handler = null!;
        return false;
    }

    public static bool TryGetProperty(IPropertySymbol property, out PropertyHandler handler)
    {
        if ((property.IsIndexer || s_propertyNames.Contains(property.Name))
            && s_properties.TryGetValue(PropertyKey(property.OriginalDefinition), out handler!)) return true;
        handler = null!;
        return false;
    }

    public static bool TryGetConstructor(IMethodSymbol constructor, out ConstructorHandler handler)
    {
        if ((constructor.ContainingType.SpecialType != SpecialType.None || s_constructorTypes.Contains(constructor.ContainingType.Name))
            && s_constructors.TryGetValue(Key(constructor.OriginalDefinition), out handler!)) return true;
        handler = null!;
        return false;
    }

    public static IEnumerable<string> All => s_methods.Keys.Concat(s_properties.Keys).Concat(s_constructors.Keys).Order();

    private static readonly FrozenDictionary<string, ConstructorHandler> s_constructors = BuildConstructors();
    private static readonly FrozenSet<string> s_constructorTypes = BuildConstructorTypes(s_constructors.Keys);

    private static readonly FrozenDictionary<string, IntrinsicHandler> s_methods = BuildMethods();
    private static readonly FrozenSet<string> s_methodNames = BuildMethodNames(s_methods.Keys);
    private static readonly FrozenDictionary<string, IntrinsicHandler> s_consoleFastPaths = BuildConsoleFastPaths();

    private static FrozenSet<string> BuildMethodNames(IEnumerable<string> keys)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var open = key.IndexOf('(');
            var head = open >= 0 ? key.AsSpan(0, open) : key.AsSpan();
            if (head.EndsWith("..ctor", StringComparison.Ordinal)) { names.Add(".ctor"); continue; }
            var dot = head.LastIndexOf('.');
            var name = dot >= 0 ? head[(dot + 1)..] : head;
            var lt = name.IndexOf('<');
            names.Add((lt >= 0 ? name[..lt] : name).ToString());
        }
        return names.ToFrozenSet(StringComparer.Ordinal);
    }

    private static FrozenSet<string> BuildPropertyNames(IEnumerable<string> keys)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (key.Contains(".this[", StringComparison.Ordinal)) continue;
            var dot = key.LastIndexOf('.');
            names.Add(dot >= 0 ? key[(dot + 1)..] : key);
        }
        return names.ToFrozenSet(StringComparer.Ordinal);
    }

    private static FrozenSet<string> BuildConstructorTypes(IEnumerable<string> keys)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var ctor = key.IndexOf("..ctor(", StringComparison.Ordinal);
            if (ctor < 0) continue;
            var typePart = key.AsSpan(0, ctor);
            var lt = typePart.IndexOf('<');
            if (lt >= 0) typePart = typePart[..lt];
            var dot = typePart.LastIndexOf('.');
            names.Add((dot >= 0 ? typePart[(dot + 1)..] : typePart).ToString());
        }
        return names.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// `Console.Out.WriteLine(x)` / `Console.Error.Write(x)` / `Console.In.ReadLine()` written literally: skip the
    /// TextWriter/TextReader objects (upstream IL) and go straight to the console runtime. Any other receiver
    /// (a stored TextWriter, a StreamWriter...) takes the normal virtual call.
    /// </summary>
    public static bool TryGetConsoleFastPath(IInvocationOperation inv, out IntrinsicHandler handler)
    {
        handler = null!;
        return inv.Instance is IPropertyReferenceOperation { Property: { ContainingType.Name: "Console", Name: "Out" or "Error" or "In" } property }
               && property.ContainingType.ContainingNamespace?.ToDisplayString() == "System"
               && s_consoleFastPaths.TryGetValue(Key(inv.TargetMethod.OriginalDefinition), out handler!);
    }

    private static FrozenDictionary<string, IntrinsicHandler> BuildConsoleFastPaths()
    {
        Dictionary<string, IntrinsicHandler> t = [];
        string[] printable = ["string", "object", "int", "long", "uint", "ulong", "bool", "double", "float", "char"];
        foreach (var type in printable)
        {
            t[$"System.IO.TextWriter.Write({type})"] = (g, inv) => { WriteTo(g, inv, inv.Arguments[0].Value, newline: false); return default; };
            t[$"System.IO.TextWriter.WriteLine({type})"] = (g, inv) => { WriteTo(g, inv, inv.Arguments[0].Value, newline: true); return default; };
        }
        t["System.IO.TextWriter.WriteLine()"] = (g, inv) => { WriteTo(g, inv, null, newline: true); return default; };
        t["System.IO.TextWriter.Flush()"] = (g, inv) => { ConsoleStream(inv); g.CallRuntime("csrt_console_flush", g.Module.Llvm.Void, []); return default; };
        t["System.IO.TextReader.ReadLine()"] = (g, inv) => { ConsoleStream(inv); return g.CallRuntime("csrt_console_read_line", g.Module.Llvm.Ptr, []); };
        t["System.IO.TextReader.ReadToEnd()"] = (g, inv) => { ConsoleStream(inv); return g.CallRuntime("csrt_console_read_to_end", g.Module.Llvm.Ptr, []); };
        return t.ToFrozenDictionary();
    }
    private static readonly FrozenDictionary<string, PropertyHandler> s_properties = BuildProperties();
    private static readonly FrozenSet<string> s_propertyNames = BuildPropertyNames(s_properties.Keys);

    private static LLVMValueRef Arg(FunctionCodeGen g, IInvocationOperation inv, int ordinal)
    {
        var argument = inv.Arguments.First(a => a.Parameter!.Ordinal == ordinal);
        return g.Coerce(g.EmitValue(argument.Value), g.TypeOf(argument.Value), g.S(argument.Parameter!.Type));
    }

    private static FrozenDictionary<string, IntrinsicHandler> BuildMethods()
    {
        Dictionary<string, IntrinsicHandler> t = [];
        // ---- System.Console ----------------------------------------------------------------
        string[] printable = ["string", "object", "int", "long", "uint", "ulong", "bool", "double", "float", "char"];
        foreach (var type in printable)
        {
            // Console.Out is synchronized in .NET: one Write/WriteLine never interleaves with another thread's.
            // The argument is evaluated first, then the write (+ newline) happens under the stdout lock.
            t[$"System.Console.Write({type})"] = (g, inv) => { WriteValue(g, inv.Arguments[0].Value, newline: false); return default; };
            t[$"System.Console.WriteLine({type})"] = (g, inv) => { WriteValue(g, inv.Arguments[0].Value, newline: true); return default; };
        }
        t["System.Console.WriteLine()"] = (g, _) => { NewLine(g); return default; };
        t["System.Console.ReadLine()"] = (g, _) => g.CallRuntime("csrt_console_read_line", g.Module.Llvm.Ptr, []);
        t["System.Console.Read()"] = (g, _) => g.CallRuntime("csrt_console_read", g.Module.Llvm.I32, []);

        // ---- System.Object / ToString ----------------------------------------------------------
        t["object..ctor()"] = (_, _) => default;
        // T[].Clone() (the static type gives the element type: all arrays share one method table).
        // Statically-typed System.Array or rectangular arrays clone via csrt_object_memberwise_clone using the runtime method table.
        t["System.Array.Clone()"] = (g, inv) =>
        {
            if (g.TypeOf(inv.Instance!) is IArrayTypeSymbol { Rank: 1 } array)
            {
                var source = g.EmitValue(inv.Instance!);
                var clone = g.CallCoreLibGeneric("ArrayChecks", "CloneArray", array.ElementType, source);
                // The clone has the source's runtime type: an object[] that is a string[] clones to a string[].
                if (FunctionCodeGen.NeedsCovarianceCheck(g.TypeOf(inv.Instance!) is IArrayTypeSymbol a ? a.ElementType : array.ElementType))
                    g.Builder.Store(g.Builder.Load(g.Module.Llvm.Ptr, source), clone);
                return clone;
            }
            return g.CallRuntime("csrt_object_memberwise_clone", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], g.EmitValue(inv.Instance!));
        };
        // A shallow copy of a class instance: same method table, fields copied (the GC needs no barriers).
        t["object.MemberwiseClone()"] = (g, inv) =>
            g.CallRuntime("csrt_object_memberwise_clone", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], g.EmitValue(inv.Instance!));
        // `base.ToString()` / `base.Equals(o)` / `base.GetHashCode()` on System.Object (IL's non-virtual
        // `call`): Object's own implementation, not the override that is calling it.
        t["object.ToString()"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            if (!inv.IsVirtual) return ObjectDefault(g, "csrt_object_to_string_default", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], self);
            return g.VirtualCall(inv.TargetMethod, self, [self]);
        };
        t["System.Array.GetLength(int)"] = (g, inv) =>
            g.Builder.Cast(LLVMOpcode.Trunc, g.ArrayDimensionLength(g.EmitValue(inv.Instance!), g.TypeOf(inv.Instance!)!, Arg(g, inv, 0)), g.Module.Llvm.I32);
        t["System.Array.GetLongLength(int)"] = (g, inv) => g.ArrayDimensionLength(g.EmitValue(inv.Instance!), g.TypeOf(inv.Instance!)!, Arg(g, inv, 0));
        t["System.Array.GetUpperBound(int)"] = (g, inv) => g.Builder.BinOp(LLVMOpcode.Sub,
            g.Builder.Cast(LLVMOpcode.Trunc, g.ArrayDimensionLength(g.EmitValue(inv.Instance!), g.TypeOf(inv.Instance!)!, Arg(g, inv, 0)), g.Module.Llvm.I32),
            g.Module.Llvm.ConstInt(g.Module.Llvm.I32, 1));
        // Always 0 (csharpc arrays are zero-based), after the same null and dimension checks as GetLength.
        t["System.Array.GetLowerBound(int)"] = (g, inv) =>
        {
            g.ArrayDimensionLength(g.EmitValue(inv.Instance!), g.TypeOf(inv.Instance!)!, Arg(g, inv, 0));
            return g.Module.Llvm.ConstInt(g.Module.Llvm.I32, 0);
        };
        t["System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences()"] = (g, inv) =>
            g.Module.Llvm.ConstInt(g.Module.Llvm.I1, Optimizations.IsReferenceOrContainsReferences(g.S(inv.TargetMethod.TypeArguments[0])) ? 1 : 0);
        // TypeMapping.GetOrCreate{External,Proxy}TypeMapping<TGroup>(): the group's compile-time table (ModuleCodeGen.TypeMapping.cs).
        foreach (var (method, proxy) in new[] { ("GetOrCreateExternalTypeMapping", false), ("GetOrCreateProxyTypeMapping", true) })
            t[$"System.Runtime.InteropServices.TypeMapping.{method}()"] = (g, inv) =>
                g.S(inv.TargetMethod.TypeArguments[0]) is INamedTypeSymbol group && !g.Module.IsCanonDependent(group) && !TypeSubstitution.IsOpen(group)
                    ? g.CallCoreLib("TypeMapRuntime", proxy ? "Proxy" : "External", g.Module.TypeMapTable(group, proxy))
                    : throw CompileError.Unsupported($"TypeMapping.{method}<{inv.TargetMethod.TypeArguments[0]}>() with a type map group known only at run time", inv);
        t["System.Activator.CreateInstance()"] = (g, inv) => inv.TargetMethod.TypeArguments.Length == 1
            ? g.ActivatorCreateInstance(g.S(inv.TargetMethod.TypeArguments[0]), inv)
            : throw CompileError.Unsupported("Activator.CreateInstance()", inv);
        // Type objects are csharpc's TypeInfo too: GetTypeInfo is the identity (members TypeInfo inherits
        // from Type bind to Type's); TypeInfo's own members (DeclaredMethods ...) still report as missing.
        t["System.Reflection.IntrospectionExtensions.GetTypeInfo(System.Type)"] = (g, inv) =>
        {
            var type = Arg(g, inv, 0);
            g.ThrowLibraryExceptionIf(g.Builder.ICmp(LLVMIntPredicate.EQ, type, LlvmContext.Null(g.Module.Llvm.Ptr)),
                "System.ArgumentNullException", "Value cannot be null. (Parameter 'type')");
            return type;
        };
        foreach (var owner in new[] { "System.Delegate", "System.MulticastDelegate" })
        {
            t[$"{owner}.op_Equality({owner}, {owner})"] = (g, inv) => g.DelegateEquals(Arg(g, inv, 0), Arg(g, inv, 1));
            t[$"{owner}.op_Inequality({owner}, {owner})"] = (g, inv) => g.Builder.Not(g.DelegateEquals(Arg(g, inv, 0), Arg(g, inv, 1)));
            t[$"{owner}.Equals(object)"] = (g, inv) =>
            {
                var self = g.EmitValue(inv.Instance!);
                g.NullCheck(self);
                return g.DelegateEquals(self, Arg(g, inv, 0));
            };
        }
        t["System.Reflection.TypeInfo.AsType()"] = (g, inv) => g.EmitValue(inv.Instance!);
        t["System.Reflection.CustomAttributeExtensions.GetCustomAttribute(System.Reflection.Assembly)"] = (g, inv) =>
            inv.TargetMethod.TypeArguments.Length == 1
                ? g.AssemblyCustomAttribute(g.Substitution.Apply(inv.TargetMethod.TypeArguments[0]), Arg(g, inv, 0), inv)
                : throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttribute(Assembly, Type)", inv);
        t["System.Reflection.CustomAttributeExtensions.GetCustomAttribute(System.Reflection.Module)"] = (g, inv) =>
            inv.TargetMethod.TypeArguments.Length == 1
                ? g.ModuleCustomAttribute(g.Substitution.Apply(inv.TargetMethod.TypeArguments[0]), Arg(g, inv, 0), inv)
                : throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttribute(Module, Type)", inv);
        t["System.Reflection.CustomAttributeExtensions.GetCustomAttribute(System.Reflection.Module, System.Type)"] = (g, inv) =>
            g.ExactTypeOf(inv.Arguments.First(a => a.Parameter!.Ordinal == 1).Value) is INamedTypeSymbol attrType
                && !g.Module.IsCanonDependent(g.S(attrType))
                ? g.ModuleCustomAttribute(g.Substitution.Apply(attrType), Arg(g, inv, 0), inv)
                : throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttribute(Module, Type) with non-constant attribute type", inv);
        t["System.Reflection.CustomAttributeExtensions.GetCustomAttributes(System.Reflection.Module)"] = (g, inv) =>
        {
            if (inv.TargetMethod.TypeArguments.Length != 1)
                throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttributes(Module) (every attribute of a module)", inv);
            var attributeType = g.Substitution.Apply(inv.TargetMethod.TypeArguments[0]);
            var module = Arg(g, inv, 0);
            g.ThrowLibraryExceptionIf(g.Builder.ICmp(LLVMIntPredicate.EQ, module, LlvmContext.Null(g.Module.Llvm.Ptr)),
                "System.ArgumentNullException", "Value cannot be null. (Parameter 'element')");
            return attributeType is INamedTypeSymbol named
                ? g.ModuleCustomAttributes(named, module, inv)
                : throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttributes<T>(Module) with T a type parameter", inv);
        };
        t["System.Reflection.Module.GetCustomAttributes(System.Type, bool)"] = (g, inv) =>
        {
            var self = g.EmitValue(inv.Instance!);
            Arg(g, inv, 1);
            return g.ExactTypeOf(inv.Arguments.First(a => a.Parameter!.Ordinal == 0).Value) is INamedTypeSymbol attributeType
                && !g.Module.IsCanonDependent(g.S(attributeType))
                ? g.ModuleCustomAttributes((INamedTypeSymbol)g.Substitution.Apply(attributeType), self, inv)
                : throw CompileError.Unsupported("Module.GetCustomAttributes with a Type that is not typeof(an attribute)", inv);
        };
        // assembly.GetCustomAttributes<A>() (hosting's IHostingStartup discovery): .NET's GetCustomAttributes(assembly,
        // typeof(A)), an A[].
        t["System.Reflection.CustomAttributeExtensions.GetCustomAttributes(System.Reflection.Assembly)"] = (g, inv) =>
        {
            if (inv.TargetMethod.TypeArguments.Length != 1)
                throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttributes(Assembly) (every attribute of an assembly)", inv);
            var attributeType = g.Substitution.Apply(inv.TargetMethod.TypeArguments[0]);
            var assembly = Arg(g, inv, 0);
            g.ThrowLibraryExceptionIf(g.Builder.ICmp(LLVMIntPredicate.EQ, assembly, LlvmContext.Null(g.Module.Llvm.Ptr)),
                "System.ArgumentNullException", "Value cannot be null. (Parameter 'element')");
            return attributeType is INamedTypeSymbol named
                ? g.AssemblyCustomAttributes(named, assembly, inv)
                : throw CompileError.Unsupported("CustomAttributeExtensions.GetCustomAttributes<T>(Assembly) with T a type parameter", inv);
        };
        t["System.Reflection.Assembly.GetCustomAttributesData()"] = (g, inv) => g.AssemblyCustomAttributesData(g.EmitValue(inv.Instance!), inv);
        t["System.Reflection.Assembly.GetCustomAttributes(System.Type, bool)"] = (g, inv) =>
        {
            var self = g.EmitValue(inv.Instance!);
            Arg(g, inv, 1); // `inherit`: evaluated, no effect for assemblies
            return g.ExactTypeOf(inv.Arguments.First(a => a.Parameter!.Ordinal == 0).Value) is INamedTypeSymbol attributeType
                && !g.Module.IsCanonDependent(g.S(attributeType))
                ? g.AssemblyCustomAttributes((INamedTypeSymbol)g.Substitution.Apply(attributeType), self, inv)
                : throw CompileError.Unsupported("Assembly.GetCustomAttributes with a Type that is not typeof(an attribute)", inv);
        };
        // The identity hash object.GetHashCode falls back to: csrt_object_get_hash_code_default's formula
        // (csrt.c), inline (0 for null, like .NET).
        t["System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(object)"] = (g, inv) =>
        {
            var l = g.Module.Llvm;
            var address = g.Builder.Cast(LLVMOpcode.PtrToInt, Arg(g, inv, 0), l.I64);
            var hash = g.Builder.BinOp(LLVMOpcode.Mul, g.Builder.BinOp(LLVMOpcode.LShr, address, l.ConstInt(l.I64, 3)), l.ConstInt(l.I64, 2654435761));
            return g.Builder.Cast(LLVMOpcode.Trunc, hash, l.I32);
        };
        t["object.ReferenceEquals(object, object)"] = (g, inv) =>
            g.Builder.ICmp(LLVMIntPredicate.EQ, Arg(g, inv, 0), Arg(g, inv, 1));
        // Enum.HasFlag(flag): (value & flag) == flag on the underlying integers (both arrive boxed to Enum).
        t["System.Enum.HasFlag(System.Enum)"] = (g, inv) =>
        {
            var b = g.Builder;
            var (self, other) = (UnboxEnum(g, inv.Instance!), UnboxEnum(g, inv.Arguments[0].Value));
            // IL boxes both operands; FunctionCodeGen.IlCalls folds the boxes it can see. When a box
            // crosses a basic-block merge (flag built as `cond ? 1 : 2` then boxed), Unboxed is lost
            // and the payload width is only on the method table — csrt_enum_has_flag.
            if (g.TypeOf(self) is { TypeKind: TypeKind.Enum } selfType && g.TypeOf(other) is { TypeKind: TypeKind.Enum } otherType
                && SymbolEqualityComparer.Default.Equals(selfType, otherType))
            {
                var value = g.EmitValue(self);
                var flag = g.EmitValue(other);
                return b.ICmp(LLVMIntPredicate.EQ, b.BinOp(LLVMOpcode.And, value, flag), flag);
            }
            // The runtime takes both boxed (a receiver may arrive as the enum value itself).
            LLVMValueRef Boxed(IOperation op) => g.TypeOf(op) is { IsValueType: true } valueType ? g.Box(g.EmitValue(op), valueType, op) : g.EmitValue(op);
            return g.CallRuntime("csrt_enum_has_flag", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr],
                Boxed(inv.Instance!), Boxed(inv.Arguments[0].Value));
        };
        t["System.Enum.GetName(System.Type, object)"] = (g, inv) =>
        {
            if (g.ExactTypeOf(inv.Arguments.First(a => a.Parameter!.Ordinal == 0).Value) is not INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType
                || g.Module.IsCanonDependent(g.S(enumType)))
                throw CompileError.Unsupported("Enum.GetName with a non-constant Type", inv);
            var raw = UnboxEnum(g, inv.Arguments.First(a => a.Parameter!.Ordinal == 1).Value);
            var value = g.Coerce(g.EmitValue(raw), g.TypeOf(raw), g.S(enumType.EnumUnderlyingType!));
            var lookup = g.Module.EnumNameOrNull(enumType);
            return g.Builder.Call(lookup.Type, lookup.Fn, [value]);
        };
        t["System.Enum.GetName<TEnum>(TEnum)"] = (g, inv) =>
        {
            var arg = inv.Arguments[0].Value;
            var enumType = (INamedTypeSymbol)(g.TypeOf(arg) ?? arg.Type!);
            var lookup = g.Module.EnumNameOrNull(enumType);
            return g.Builder.Call(lookup.Type, lookup.Fn, [g.EmitValue(arg)]);
        };
        t["System.Enum.ToString()"] = (g, inv) =>
            g.ToStringValue(inv.Instance is IConversionOperation boxed && g.TypeOf(boxed.Operand)?.TypeKind == TypeKind.Enum ? boxed.Operand : inv.Instance!);
        t["System.Enum.ToString(string)"] = (g, inv) =>
        {
            var instance = UnboxEnum(g, inv.Instance!);
            if (g.TypeOf(instance) is { TypeKind: TypeKind.Enum }) return g.FormatWith(instance, Arg(g, inv, 0));
            // A boxed enum of unknown type: its method table implements IFormattable (EnumMethodTable).
            var boxed = g.EmitValue(inv.Instance!);
            g.NullCheck(boxed);
            return g.CallCoreLib("Number", "FormatObject", boxed, Arg(g, inv, 0));
        };
        // Enum.CompareTo(object): both sides statically the same enum compare by underlying value.
        t["System.Enum.CompareTo(object)"] = (g, inv) =>
        {
            var self = UnboxEnum(g, inv.Instance!);
            var other = UnboxEnum(g, inv.Arguments[0].Value);
            if (g.TypeOf(self) is not INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType
                || !SymbolEqualityComparer.Default.Equals(g.TypeOf(other), enumType))
                throw CompileError.Unsupported("Enum.CompareTo with operands of different or unknown enum types", inv);
            var signed = TypeMapper.IsSigned(enumType.EnumUnderlyingType!);
            return BclValueTypes.IntegerCompareTo(g, g.EmitValue(self), g.EmitValue(other), signed);
        };
        t["System.Enum.GetTypeCode()"] = (g, inv) =>
        {
            var instance = UnboxEnum(inv.Instance!);
            if (g.TypeOf(instance) is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType
                && FunctionCodeGen.IlKnownTypeCode(enumType) is { } typeCode)
            {
                g.EmitValue(instance); // keep side effects
                return g.Llvm.ConstInt(g.Llvm.I32, (int)typeCode);
            }
            var self = ObjectReceiver(g, inv.Instance!);
            var type = g.CallRuntime("csrt_type_of_object", g.Llvm.Ptr, [g.Llvm.Ptr], self);
            return g.CallCoreLib("ReflectionRuntime", "GetTypeCode", type);
        };
        t["System.Enum.GetHashCode()"] = (g, inv) =>
        {
            var instance = UnboxEnum(inv.Instance!);
            if (g.TypeOf(instance) is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
                return g.Module.EnumHash(g.Builder, g.EmitValue(instance), enumType);
            var self = ObjectReceiver(g, inv.Instance!);
            return g.VirtualCall(inv.TargetMethod, self, [self]);
        };
        t["System.Enum.Equals(object)"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            return g.VirtualCall(inv.TargetMethod, self, [self, Arg(g, inv, 0)]);
        };
        // ValueType overrides of object's virtuals: dispatch on the (boxed) receiver like object's.
        t["System.ValueType.ToString()"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            return g.VirtualCall(inv.TargetMethod, self, [self]);
        };
        t["System.ValueType.Equals(object)"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            return g.VirtualCall(inv.TargetMethod, self, [self, Arg(g, inv, 0)]);
        };
        t["System.ValueType.GetHashCode()"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            return g.VirtualCall(inv.TargetMethod, self, [self]);
        };
        t["object.Equals(object, object)"] = (g, inv) =>
            g.CallRuntime("csrt_object_equals_static", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], Arg(g, inv, 0), Arg(g, inv, 1));
        t["object.Equals(object)"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            if (!inv.IsVirtual)
                return ObjectDefault(g, "csrt_object_equals_default", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], self, Arg(g, inv, 0));
            return g.VirtualCall(inv.TargetMethod, self, [self, Arg(g, inv, 0)]);
        };
        t["object.GetHashCode()"] = (g, inv) =>
        {
            var self = ObjectReceiver(g, inv.Instance!);
            if (!inv.IsVirtual) return ObjectDefault(g, "csrt_object_get_hash_code_default", g.Module.Llvm.I32, [g.Module.Llvm.Ptr], self);
            return g.VirtualCall(inv.TargetMethod, self, [self]);
        };
        foreach (var type in new[] { "int", "long", "uint", "ulong", "short", "ushort", "byte", "sbyte", "double", "float", "bool", "char", "string", "nint", "nuint" })
            t[$"{type}.ToString()"] = (g, inv) => g.ToStringValue(inv.Instance!);

        // ---- IComparable<T>.CompareTo on primitives (reached via generic constraints) -------------
        foreach (var (type, signed) in new[] { ("int", true), ("long", true), ("short", true), ("sbyte", true),
                     ("uint", false), ("ulong", false), ("ushort", false), ("byte", false), ("char", false) })
            t[$"{type}.CompareTo({type})"] = (g, inv) =>
            {
                var x = g.EmitValue(g.ConcreteReceiver(inv.Instance!));
                return BclValueTypes.IntegerCompareTo(g, x, Arg(g, inv, 0), signed);
            };
        foreach (var type in new[] { "double", "float" })
            t[$"{type}.CompareTo({type})"] = (g, inv) =>
            {
                // NaN sorts first and equals itself, as in .NET.
                var b = g.Builder;
                var l = g.Module.Llvm;
                var x = g.EmitValue(g.ConcreteReceiver(inv.Instance!));
                var y = Arg(g, inv, 0);
                var lt = b.FCmp(LLVMRealPredicate.OLT, x, y);
                var gt = b.FCmp(LLVMRealPredicate.OGT, x, y);
                var xNaN = b.FCmp(LLVMRealPredicate.UNO, x, x);
                var yNaN = b.FCmp(LLVMRealPredicate.UNO, y, y);
                var result = b.Select(lt, l.ConstInt(l.I32, -1), b.Cast(LLVMOpcode.ZExt, gt, l.I32));
                result = b.Select(b.BinOp(LLVMOpcode.And, xNaN, b.Not(yNaN)), l.ConstInt(l.I32, -1), result);
                result = b.Select(b.BinOp(LLVMOpcode.And, yNaN, b.Not(xNaN)), l.ConstInt(l.I32, 1), result);
                return result;
            };

        // The primitives' ToString(format), ToString(provider) and ToString(format, provider) are their own members, hosted from the framework's IL
        // (src/Csharpc/upstream-types/System.Globalization.txt, #426): no intrinsic, so a call lowers like any other method call.

        // Composite formatting: fixed-arity overloads (the params ReadOnlySpan<object> ones need spans).
        IntrinsicHandler composite(Action<FunctionCodeGen, LLVMValueRef>? sink, bool newline) => (g, inv) =>
        {
            var l = g.Module.Llvm;
            var ordered = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToList();
            var format = g.EmitValue(ordered[0].Value);
            var args = ordered.Count == 2 && g.TypeOf(ordered[1].Value) is IArrayTypeSymbol && ordered[1].ArgumentKind != ArgumentKind.ParamArray
                ? g.EmitValue(ordered[1].Value)
                : ordered.Count == 2 && ordered[1].Value is IArrayCreationOperation { Initializer: { } init }
                    ? g.ObjectArray(init.ElementValues)
                    : g.ObjectArray([.. ordered.Skip(1).Select(a => a.Value)]);
            var text = g.CallRuntime("csrt_string_format", l.Ptr, [l.Ptr, l.Ptr], format, args);
            if (sink is null) return text;
            sink(g, text);
            if (newline) NewLine(g);
            else ConsoleFlush(g);
            return default;
        };
        Action<FunctionCodeGen, LLVMValueRef> write = (g, s) => g.CallRuntime("csrt_console_write_string", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], s);
        // string.Format(provider, format, ...): the corelib's composite formatter with the provider's culture.
        IntrinsicHandler providerComposite = (g, inv) =>
        {
            var ordered = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToList();
            var provider = g.EmitValue(ordered[0].Value);
            var format = g.EmitValue(ordered[1].Value);
            var args = ordered.Count == 3 && g.TypeOf(ordered[2].Value) is IArrayTypeSymbol && ordered[2].ArgumentKind != ArgumentKind.ParamArray
                ? g.EmitValue(ordered[2].Value)
                : g.ObjectArray([.. ordered.Skip(2).Select(a => a.Value)]);
            return g.CallCoreLib("Number", "FormatCompositeWith", provider, format, args);
        };
        foreach (var arity in new[] { "object", "object, object", "object, object, object", "object[]" })
        {
            t[$"string.Format(string, {arity})"] = composite(null, false);
            t[$"string.Format(System.IFormatProvider, string, {arity})"] = providerComposite;
            t[$"System.Console.WriteLine(string, {arity})"] = composite(write, true);
            t[$"System.Console.Write(string, {arity})"] = composite(write, false);
        }

        // ---- System.String ---------------------------------------------------------------------
        IntrinsicHandler concat = (g, inv) =>
        {
            LLVMValueRef? acc = null;
            foreach (var a in inv.Arguments.OrderBy(a => a.Parameter!.Ordinal))
            {
                var s = g.ToStringValue(a.Value);
                acc = acc is { } prev ? g.ConcatStrings(prev, s) : s;
            }
            return acc!.Value;
        };
        t["string.Concat(string, string)"] = concat;
        t["string.Concat(string, string, string)"] = concat;
        t["string.Concat(string, string, string, string)"] = concat;
        t["string.Concat(object, object)"] = concat;
        t["string.Concat(object, object, object)"] = concat;
        t["string.IsNullOrEmpty(string)"] = (g, inv) =>
            g.CallRuntime("csrt_string_is_null_or_empty", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], Arg(g, inv, 0));
        // string == / != called as methods (compiled code, the IL front-end).
        t["string.op_Equality(string, string)"] = (g, inv) =>
            g.CallRuntime("csrt_string_equals", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], Arg(g, inv, 0), Arg(g, inv, 1));
        t["string.op_Inequality(string, string)"] = (g, inv) => g.Builder.Not(
            g.CallRuntime("csrt_string_equals", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], Arg(g, inv, 0), Arg(g, inv, 1)));
        t["string.Equals(string, string)"] = (g, inv) =>
            g.CallRuntime("csrt_string_equals", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], Arg(g, inv, 0), Arg(g, inv, 1));
        t["string.Equals(string)"] = (g, inv) =>
        {
            var self = g.EmitValue(inv.Instance!);
            g.NullCheck(self);
            return g.CallRuntime("csrt_string_equals", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], self, Arg(g, inv, 0));
        };

        // String instance methods: (key, runtime fn, return type, extra-arg types, constant extra args)
        AddStringMethods(t);
        AddTaskMethods(t);

        // ---- parsing (src/runtime/strings.c) ---------------------------------------------------------
        // System.Char classification/casing: CoreLib's IL (src/Csharpc/upstream-types/System.String.txt).
        // Numeric Parse/TryParse: the framework's own, hosted from the primitives' IL (upstream-types/System.Globalization.txt).

        // System.Text.StringBuilder: the framework's own IL (src/Csharpc/upstream-types/System.Text.StringBuilder.txt); StringBuilderRuntime.cs has the entry points of synthesized code.

        // Range.GetOffsetAndLength(length) (MemoryExtensions.AsSpan(T[], Range) from CoreLib's IL, which System.Runtime.Numerics calls): the
        // (offset, length) pair the range lowering computes, with .NET's check and message.
        t["System.Range.GetOffsetAndLength(int)"] = (g, inv) =>
        {
            var (start, count) = g.ResolveRange(g.EmitValue(inv.Instance!), Arg(g, inv, 0), "length");
            var tuple = LlvmContext.Null(g.Types.Value(g.S(inv.TargetMethod.ReturnType)));
            return g.Builder.InsertValue(g.Builder.InsertValue(tuple, start, 0), count, 1);
        };

        // ---- System.Math -----------------------------------------------------------------------
        foreach (var (name, llvm) in new[] { ("Sqrt", "llvm.sqrt"), ("Floor", "llvm.floor"), ("Ceiling", "llvm.ceil"),
                     ("Truncate", "llvm.trunc"), ("Round", "llvm.roundeven") /* MidpointRounding.ToEven */ })
            t[$"System.Math.{name}(double)"] = (g, inv) => CallUnaryF64(g, llvm + ".f64", Arg(g, inv, 0));
        t["System.Math.Abs(double)"] = (g, inv) => CallUnaryF64(g, "llvm.fabs.f64", Arg(g, inv, 0));
        t["System.Math.Abs(float)"] = (g, inv) =>
        {
            var f = g.Module.Intrinsic("llvm.fabs.f32", g.Module.Llvm.F32, g.Module.Llvm.F32);
            return g.Builder.Call(f.Type, f.Fn, [Arg(g, inv, 0)]);
        };
        foreach (var name in new[] { "pow", "atan2" })
            t[$"System.Math.{char.ToUpperInvariant(name[0])}{name[1..]}(double, double)"] = (g, inv) =>
            {
                var l = g.Module.Llvm;
                var f = g.Module.Intrinsic(name, l.F64, l.F64, l.F64);
                return g.Builder.Call(f.Type, f.Fn, [Arg(g, inv, 0), Arg(g, inv, 1)]);
            };
        foreach (var name in new[] { "exp", "log", "log10", "sin", "cos", "tan", "asin", "acos", "atan", "sinh", "cosh", "tanh", "cbrt" })
            t[$"System.Math.{char.ToUpperInvariant(name[0])}{name[1..]}(double)"] = (g, inv) => CallUnaryF64(g, name, Arg(g, inv, 0));

        foreach (var type in new[] { "int", "long", "short", "sbyte", "nint" })
        {
            t[$"System.Math.Abs({type})"] = (g, inv) =>
            {
                // Math.Abs(int.MinValue) throws OverflowException in .NET.
                var b = g.Builder;
                var v = Arg(g, inv, 0);
                var width = v.Type.IntWidth;
                g.FailIf(b.ICmp(LLVMIntPredicate.EQ, v, g.Module.Llvm.ConstUInt(v.Type, 1UL << (int)(width - 1))), "csrt_throw_negate_overflow");
                return b.Select(b.ICmp(LLVMIntPredicate.SLT, v, g.Module.Llvm.ConstInt(v.Type, 0)), b.Neg(v), v);
            };
        }
        foreach (var (type, signed) in new[] { ("int", true), ("long", true), ("uint", false), ("ulong", false),
                     ("short", true), ("sbyte", true), ("ushort", false), ("byte", false), ("nint", true), ("nuint", false) })
        {
            t[$"System.Math.Max({type}, {type})"] = (g, inv) => SelectCompare(g, Arg(g, inv, 0), Arg(g, inv, 1), signed ? LLVMIntPredicate.SGT : LLVMIntPredicate.UGT);
            t[$"System.Math.Min({type}, {type})"] = (g, inv) => SelectCompare(g, Arg(g, inv, 0), Arg(g, inv, 1), signed ? LLVMIntPredicate.SLT : LLVMIntPredicate.ULT);
        }
        foreach (var (name, to) in new[] { ("DoubleToInt64Bits(double)", "i64"), ("Int64BitsToDouble(long)", "f64"), ("DoubleToUInt64Bits(double)", "i64"),
                     ("UInt64BitsToDouble(ulong)", "f64"), ("SingleToInt32Bits(float)", "i32"), ("Int32BitsToSingle(int)", "f32"),
                     ("SingleToUInt32Bits(float)", "i32"), ("UInt32BitsToSingle(uint)", "f32") })
            t[$"System.BitConverter.{name}"] = (g, inv) =>
            {
                var l = g.Module.Llvm;
                return g.Builder.Cast(LLVMOpcode.BitCast, Arg(g, inv, 0), to switch { "i64" => l.I64, "f64" => l.F64, "i32" => l.I32, _ => l.F32 });
            };
        // Math.Log(double) is registered in the libm loop above; Math.Log2 lowers through llvm.log2.f64 (matching MathF.Log2).
        // Both return the target C runtime's NaN for negative inputs (negative default NaN on x64, positive on arm64), matching NativeAOT (#625).
        t["System.Math.Log2(double)"] = (g, inv) => CallUnaryF64(g, "llvm.log2.f64", Arg(g, inv, 0));
        // Math.Sign(double/float) is corelib C# (FloatingPointMath.cs): NaN throws ArithmeticException with .NET's message.
        // (nint at the target's pointer width: the comparisons are on the value's own LLVM type.)
        foreach (var type in new[] { "int", "long", "short", "sbyte", "nint" })
            t[$"System.Math.Sign({type})"] = (g, inv) =>
            {
                var b = g.Builder;
                var l = g.Module.Llvm;
                var v = Arg(g, inv, 0);
                var zero = l.ConstInt(v.Type, 0);
                var (gt, lt) = (b.ICmp(LLVMIntPredicate.SGT, v, zero), b.ICmp(LLVMIntPredicate.SLT, v, zero));
                return b.BinOp(LLVMOpcode.Sub, b.Cast(LLVMOpcode.ZExt, gt, l.I32), b.Cast(LLVMOpcode.ZExt, lt, l.I32));
            };
        t["System.Math.Max(float, float)"] = (g, inv) => g.IeeeMinMax(true, Arg(g, inv, 0), Arg(g, inv, 1));
        t["System.Math.Min(float, float)"] = (g, inv) => g.IeeeMinMax(false, Arg(g, inv, 0), Arg(g, inv, 1));
        AddMathF(t);

        // IEEE 754-2019 maximum/minimum: NaN-propagating (the first NaN when both are, #623) and -0 < +0, exactly .NET Core 3.0+ Math.Max/Min.
        t["System.Math.Max(double, double)"] = (g, inv) => g.IeeeMinMax(true, Arg(g, inv, 0), Arg(g, inv, 1));
        t["System.Math.Min(double, double)"] = (g, inv) => g.IeeeMinMax(false, Arg(g, inv, 0), Arg(g, inv, 1));

        // Math.Clamp: ArgumentException when min > max (FunctionCodeGen.ClampBounds.cs, #392), then value < min ? min : value > max ? max : value.
        foreach (var (type, signed) in new[] { ("int", true), ("long", true), ("short", true), ("sbyte", true), ("uint", false), ("ulong", false), ("byte", false), ("ushort", false),
                     ("nint", true), ("nuint", false) })
            t[$"System.Math.Clamp({type}, {type}, {type})"] = (g, inv) =>
            {
                var (v, lo, hi) = (Arg(g, inv, 0), Arg(g, inv, 1), Arg(g, inv, 2));
                g.ClampBoundsCheck(lo, hi, inv.TargetMethod.Parameters[1].Type);
                return SelectCompare(g, SelectCompare(g, v, lo, signed ? LLVMIntPredicate.SGT : LLVMIntPredicate.UGT), hi, signed ? LLVMIntPredicate.SLT : LLVMIntPredicate.ULT);
            };
        foreach (var type in new[] { "double", "float" })
            t[$"System.Math.Clamp({type}, {type}, {type})"] = (g, inv) =>
            {
                var b = g.Builder;
                var (v, lo, hi) = (Arg(g, inv, 0), Arg(g, inv, 1), Arg(g, inv, 2));
                g.ClampBoundsCheck(lo, hi, inv.TargetMethod.Parameters[1].Type);
                var low = b.Select(b.FCmp(LLVMRealPredicate.OLT, v, lo), lo, v);   // NaN stays NaN
                return b.Select(b.FCmp(LLVMRealPredicate.OGT, low, hi), hi, low);
            };

        // ---- foreach over arrays (see FunctionCodeGen.ArrayGetEnumerator) ------------------------
        t["System.Collections.Generic.IEnumerable<T>.GetEnumerator()"] = (g, inv) => g.ArrayGetEnumerator(inv.Instance!, inv);
        t["System.Collections.IEnumerable.GetEnumerator()"] = (g, inv) => g.ArrayGetEnumerator(inv.Instance!, inv);
        t["System.Collections.IEnumerator.MoveNext()"] = (g, inv) => g.ArrayEnumeratorMoveNext(g.EmitValue(inv.Instance!));

        // ---- System.GC (src/runtime/gc.c) -----------------------------------------------------------
        t["System.GC.Collect()"] = (g, _) => { g.CallRuntime("csrt_gc_collect", g.Module.Llvm.Void, []); return default; };
        // KeepAlive: the conservative GC scans the stack, so a volatile store of the reference into a
        // frame slot keeps the object reachable at least until this point, which is all .NET promises.
        t["System.GC.KeepAlive(object)"] = (g, inv) =>
        {
            var value = Arg(g, inv, 0);
            var slot = g.NewTemp(g.Module.Llvm.Ptr, "keepalive");
            Native.LLVMSetVolatile(g.Builder.Store(value, slot), 1);
            return default;
        };
        // Finalizers (ModuleCodeGen.Finalizers.cs, gc.c): the collector queues unreachable registered objects, a
        // finalizer thread runs them; .NET does not run them at exit either.
        t["System.GC.SuppressFinalize(object)"] = (g, inv) =>
        {
            g.CallRuntime("csrt_gc_suppress_finalize", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], Arg(g, inv, 0));
            return default;
        };
        t["System.GC.ReRegisterForFinalize(object)"] = (g, inv) =>
        {
            g.CallRuntime("csrt_gc_reregister_finalizer", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], Arg(g, inv, 0));
            return default;
        };
        // csc ends every destructor with `try { ... } finally { base.Finalize(); }`; the root of the chain does nothing.
        t["object.Finalize()"] = (_, _) => default;
        t["System.GC.WaitForPendingFinalizers()"] = (g, inv) =>
        {
            g.CallRuntime("csrt_gc_wait_for_pending_finalizers", g.Module.Llvm.Void, []);
            return default;
        };
        t["System.GC.GetTotalMemory(bool)"] = (g, inv) =>
        {
            g.EmitValue(inv.Arguments[0].Value);
            return g.CallRuntime("csrt_gc_total_memory", g.Module.Llvm.I64, []);
        };

        t["string.GetEnumerator()"] = (g, inv) => g.StringGetEnumerator(g.EmitValue(inv.Instance!));
        // `fixed (char* p = s)` in IL (C# 13+ binds it to the pattern): a reference to the first char; Roslyn tests null first.
        t["string.GetPinnableReference()"] = (g, inv) => g.StringFirstChar(g.EmitValue(inv.Instance!));
        t["System.CharEnumerator.MoveNext()"] = (g, inv) => g.StringEnumeratorMoveNext(g.EmitValue(inv.Instance!));
        t["System.CharEnumerator.Dispose()"] = (_, _) => default;

        // ---- System.Environment ----------------------------------------------------------------
        t["System.Environment.Exit(int)"] = (g, inv) =>
        {
            g.CallRuntime("csrt_environment_exit", g.Module.Llvm.Void, [g.Module.Llvm.I32], Arg(g, inv, 0));
            return default;
        };

        return t.ToFrozenDictionary();
    }

    private static void AddStringMethods(Dictionary<string, IntrinsicHandler> t)
    {
        // Shape: key -> (runtime function, return kind, argument builder). Instance is always arg 0.
        void Add(string key, string fn, Func<LlvmContext, LLVMTypeRef> ret, Func<LlvmContext, LLVMTypeRef[]> extraTypes,
            Func<FunctionCodeGen, IInvocationOperation, LLVMValueRef[]> extraArgs)
        {
            t[key] = (g, inv) =>
            {
                var l = g.Module.Llvm;
                var self = g.EmitValue(inv.Instance!);
                g.NullCheck(self);
                return g.CallRuntime(fn, ret(l), [l.Ptr, .. extraTypes(l)], [self, .. extraArgs(g, inv)]);
            };
        }
        Func<LlvmContext, LLVMTypeRef> i32 = l => l.I32;

        Add("string.GetHashCode()", "csrt_string_get_hash_code", i32, _ => [], (_, _) => []);
        // Culture-sensitive (ICU root collation approximation, src/runtime/bclmisc.c), like .NET's CompareTo.
        Add("string.CompareTo(string)", "csrt_string_compare_culture", i32, l => [l.Ptr, l.I1], (g, i) => [Arg(g, i, 0), g.Module.Llvm.False]);

    }

    private static LLVMValueRef CtorArg(FunctionCodeGen g, IObjectCreationOperation c, int ordinal)
    {
        var argument = c.Arguments.First(a => a.Parameter!.Ordinal == ordinal);
        return g.Coerce(g.EmitValue(argument.Value), g.TypeOf(argument.Value), g.S(argument.Parameter!.Type));
    }

    // ---- System.Threading.Tasks (src/runtime/async.c; docs/10-async.md) ---------------------------
    private const string Tasks = "System.Threading.Tasks";
    private const string Rcs = "System.Runtime.CompilerServices";

    /// <summary>The awaiters that are a csrt task pointer (a property: the tables above are built first).</summary>
    private static string[] TaskAwaiterTypes =>
    [
        $"{Rcs}.TaskAwaiter", $"{Rcs}.TaskAwaiter<TResult>", $"{Rcs}.ValueTaskAwaiter",
        $"{Rcs}.ConfiguredTaskAwaitable.ConfiguredTaskAwaiter", $"{Rcs}.ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter",
        $"{Rcs}.ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter",
    ];

    /// <summary>
    /// TResult of a Task&lt;TResult&gt; / TaskCompletionSource&lt;TResult&gt; member, from the method's own type: the receiver's static type can be a
    /// class deriving from either (a TaskCompletionSource subclass, CoreLib's SemaphoreSlim.TaskNode : Task&lt;bool&gt;), which has no type argument.
    /// </summary>
    private static ITypeSymbol ResultTypeOf(FunctionCodeGen g, IInvocationOperation inv) =>
        ((INamedTypeSymbol)g.S(inv.TargetMethod.ContainingType)).TypeArguments[0];

    private static void AddTaskMethods(Dictionary<string, IntrinsicHandler> t)
    {
        static LLVMValueRef Wait(FunctionCodeGen g, LLVMValueRef task)
        {
            g.TaskEventSources("TplIfPending", task); // (#455: Task.InternalWaitCore reads TplEventSource.Log for a task not complete yet)
            g.CallRuntime("csrt_task_wait", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], task);
            return task;
        }
        static ITypeSymbol? ResultOf(FunctionCodeGen g, IInvocationOperation inv) => g.TypeOf(inv) is { SpecialType: SpecialType.System_Void } ? null : g.TypeOf(inv);
        // Tasks, awaiters and configured awaitables are the same task pointer.
        IntrinsicHandler self = (g, inv) => { foreach (var a in inv.Arguments) g.EmitValue(a.Value); return g.EmitValue(inv.Instance!); };

        // Faulted tasks.
        IntrinsicHandler fromException = (g, inv) =>
        {
            var result = ((INamedTypeSymbol)g.TypeOf(inv)!).TypeArguments.FirstOrDefault();
            var size = result is null ? 0 : (long)g.Module.Types.Target.SizeOf(g.Module.Types.Storage(result));
            g.TaskEventSources("Tpl");
            return g.StampTask(g.CallRuntime("csrt_task_from_exception", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32], Arg(g, inv, 0),
                g.Module.Llvm.ConstInt(g.Module.Llvm.I32, size)), g.TypeOf(inv));
        };
        t[$"{Tasks}.Task.FromException(System.Exception)"] = fromException;
        t[$"{Tasks}.Task.FromException<TResult>(System.Exception)"] = fromException;
        // (Keys don't tell generic methods apart: this is also FromException<TResult>, whose ValueTask<TResult>
        // is a struct over the faulted task, corelib/Tasks/ValueTaskOfT.cs.)
        t[$"{Tasks}.ValueTask.FromException(System.Exception)"] = (g, inv) =>
        {
            var task = fromException(g, inv);
            if (!inv.TargetMethod.IsGenericMethod) return task;
            return g.CallCoreLibGeneric("ValueTaskAwait`1", "OfTask", [g.S(inv.TargetMethod.TypeArguments[0])],
                g.Builder.Cast(LLVMOpcode.PtrToInt, task, g.Module.Types.NativeInt));
        };

        t[$"{Tasks}.Task.Dispose()"] = (g, inv) =>
        {
            var task = g.EmitValue(inv.Instance!);
            g.NullCheck(task);
            g.CallCoreLib("TaskState", "Dispose", task);
            return default;
        };

        // TaskCompletionSource(<T>): the source object is its task.
        foreach (var tcs in new[] { $"{Tasks}.TaskCompletionSource", $"{Tasks}.TaskCompletionSource<TResult>" })
        {
            var generic = tcs.EndsWith('>');
            foreach (var tryMode in new[] { false, true })
            {
                var prefix = tryMode ? "TrySet" : "Set";
                t[generic ? $"{tcs}.{prefix}Result(TResult)" : $"{tcs}.{prefix}Result()"] = (g, inv) =>
                {
                    var self = g.EmitValue(inv.Instance!);
                    if (!generic) return g.SetTaskResult(self, null, null, tryMode);
                    var type = ResultTypeOf(g, inv);
                    return g.SetTaskResult(self, Arg(g, inv, 0), type, tryMode);
                };
                t[$"{tcs}.{prefix}Exception(System.Exception)"] = (g, inv) =>
                {
                    var self = g.EmitValue(inv.Instance!);
                    g.NullCheck(self);
                    var e = Arg(g, inv, 0);
                    return tryMode
                        ? g.CallRuntime("csrt_task_try_fault", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], self, e)
                        : g.CallRuntime("csrt_task_fault", g.Module.Llvm.Void, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], self, e);
                };
                // Several exceptions: corelib/Tasks/TaskExceptions.cs checks and collects them.
                t[$"{tcs}.{prefix}Exception(System.Collections.Generic.IEnumerable<System.Exception>)"] = (g, inv) =>
                {
                    var self = g.EmitValue(inv.Instance!);
                    g.NullCheck(self);
                    var result = g.CallCoreLib("TaskExceptions", tryMode ? "TrySetMany" : "SetMany", self, Arg(g, inv, 0));
                    return tryMode ? result : default;
                };
                t[$"{tcs}.{prefix}Canceled()"] = (g, inv) =>
                {
                    var self = g.EmitValue(inv.Instance!);
                    g.NullCheck(self);
                    return tryMode
                        ? g.CallRuntime("csrt_task_try_cancel", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], self)
                        : g.CallRuntime("csrt_task_cancel", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], self);
                };
                // TrySetFromTask (#96): corelib/Tasks/TaskExceptions.cs (TaskCompletionFrom) copies the completed task's outcome.
                if (tryMode)
                    t[generic ? $"{tcs}.TrySetFromTask({Tasks}.Task<TResult>)" : $"{tcs}.TrySetFromTask({Tasks}.Task)"] = (g, inv) =>
                    {
                        var self = g.EmitValue(inv.Instance!);
                        g.NullCheck(self);
                        return generic
                            ? g.CallCoreLibGeneric("TaskCompletionFrom", "TrySetFromTask", ResultTypeOf(g, inv), self, Arg(g, inv, 0))
                            : g.CallCoreLib("TaskCompletionFrom", "TrySetFromPlainTask", self, Arg(g, inv, 0));
                    };
                // (Try)SetCanceled(token): the TaskCanceledException an await throws carries the token.
                t[$"{tcs}.{prefix}Canceled(System.Threading.CancellationToken)"] = (g, inv) =>
                {
                    var self = g.EmitValue(inv.Instance!);
                    g.NullCheck(self);
                    var done = g.CallRuntime("csrt_task_try_cancel_token", g.Module.Llvm.I1, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], self, Arg(g, inv, 0));
                    if (tryMode) return done;
                    g.CallCoreLib("TaskCompletionChecks", "ThrowIfNotSet", done);
                    return default;
                };
            }
        }

        // Task<TResult>.ContinueWith: forwarded to corelib/Tasks/TaskScheduling.cs (TaskResultContinuations)
        // with every argument; Task's own overloads are [ShadowInstance] members there.
        const string Tr = $"{Tasks}.Task<TResult>";
        const string Opts = $"{Tasks}.TaskContinuationOptions", Sched = $"{Tasks}.TaskScheduler", Tok = "System.Threading.CancellationToken";
        foreach (var (callback, target, hasState, generic) in new[]
                 {
                     ($"System.Action<{Tr}>", "ContinueWithAction", false, false),
                     ($"System.Action<{Tr}, object>", "ContinueWithStateAction", true, false),
                     ($"System.Func<{Tr}, TNewResult>", "ContinueWithFunction", false, true),
                     ($"System.Func<{Tr}, object, TNewResult>", "ContinueWithStateFunction", true, true),
                 })
        {
            var lead = hasState ? $"{callback}, object" : callback;
            // (parameters after the callback [and state]): which of token / options / scheduler are passed.
            foreach (var (suffix, token, options, scheduler) in new (string, int, int, int)[]
                     {
                         ("", -1, -1, -1), ($", {Tok}", 0, -1, -1), ($", {Sched}", -1, -1, 0), ($", {Opts}", -1, 0, -1),
                         ($", {Tok}, {Opts}, {Sched}", 0, 1, 2),
                     })
            {
                t[$"{Tr}.ContinueWith({lead}{suffix})"] = (g, inv) =>
                {
                    var l = g.Module.Llvm;
                    var receiver = g.EmitValue(inv.Instance!);
                    g.NullCheck(receiver);
                    var first = hasState ? 2 : 1;
                    List<LLVMValueRef> args = [receiver, Arg(g, inv, 0)];
                    if (hasState) args.Add(Arg(g, inv, 1));
                    args.Add(token >= 0 ? Arg(g, inv, first + token) : LlvmContext.Null(l.Ptr));
                    args.Add(options >= 0 ? Arg(g, inv, first + options) : l.ConstInt(l.I32, 0));
                    args.Add(scheduler >= 0 ? Arg(g, inv, first + scheduler) : g.CallCoreLib("TaskSchedulerImpl", "get_Current"));
                    var result = ResultTypeOf(g, inv);
                    ITypeSymbol[] typeArguments = generic ? [result, g.S(inv.TargetMethod.TypeArguments[0])] : [result];
                    return g.CallCoreLibGenericMethod("TaskResultContinuations", target, typeArguments, [.. args]);
                };
            }
        }

        // Task<TResult>.WaitAsync: corelib TaskResultContinuations.WaitAsync (timeout -1 ms = infinite, no token = None).
        foreach (var (suffix, timeout, token) in new (string, int, int)[] { ($"{Tok}", -1, 0), ("System.TimeSpan", 0, -1), ($"System.TimeSpan, {Tok}", 0, 1) })
        {
            t[$"{Tr}.WaitAsync({suffix})"] = (g, inv) =>
            {
                var l = g.Module.Llvm;
                var receiver = g.EmitValue(inv.Instance!);
                g.NullCheck(receiver);
                var span = timeout >= 0 ? Arg(g, inv, timeout) : l.ConstInt(l.I64, -TimeSpan.TicksPerMillisecond);
                var cancel = token >= 0 ? Arg(g, inv, token) : LlvmContext.Null(l.Ptr);
                var result = ResultTypeOf(g, inv);
                return g.CallCoreLibGenericMethod("TaskResultContinuations", "WaitAsync", [result], receiver, span, cancel);
            };
        }
        foreach (var (suffix, token) in new (string, int)[] { ("System.TimeSpan, System.TimeProvider", -1), ($"System.TimeSpan, System.TimeProvider, {Tok}", 2) })
        {
            t[$"{Tr}.WaitAsync({suffix})"] = (g, inv) =>
            {
                var l = g.Module.Llvm;
                var receiver = g.EmitValue(inv.Instance!);
                var span = Arg(g, inv, 0);
                var timeProvider = Arg(g, inv, 1);
                var cancel = token >= 0 ? Arg(g, inv, token) : LlvmContext.Null(l.Ptr);
                g.NullCheck(receiver);
                var result = ResultTypeOf(g, inv);
                return g.CallCoreLibGenericMethod("TaskResultContinuations", "WaitAsyncWithTimeProvider", [result], receiver, span, timeProvider, cancel);
            };
        }

        // Cancellation: a CancellationToken is its source pointer (CancellationToken.None == null).
        const string Th = "System.Threading";
        // Callbacks registered with CancellationToken.Register are corelib C# (corelib/Cancellation.cs).
        t[$"{Th}.CancellationTokenSource.Cancel()"] = (g, inv) =>
        {
            g.CallRuntime("csrt_cts_cancel_checked", g.Module.Llvm.Void, [g.Module.Llvm.Ptr, g.Module.Llvm.I1], g.EmitValue(inv.Instance!), g.Module.Llvm.False);
            return default;
        };
        t[$"{Th}.CancellationTokenSource.Cancel(bool)"] = (g, inv) =>
        {
            g.CallRuntime("csrt_cts_cancel_checked", g.Module.Llvm.Void, [g.Module.Llvm.Ptr, g.Module.Llvm.I1], g.EmitValue(inv.Instance!), Arg(g, inv, 0));
            return default;
        };
        t[$"{Th}.CancellationTokenSource.TryReset()"] = (g, inv) =>
            g.CallRuntime("csrt_cts_try_reset", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], g.EmitValue(inv.Instance!));
        t[$"{Th}.CancellationTokenSource.CancelAfter(int)"] = (g, inv) =>
        {
            var l = g.Module.Llvm;
            var self = g.EmitValue(inv.Instance!);
            var ms = Arg(g, inv, 0);
            g.NullCheck(self);
            g.ThrowLibraryExceptionIf(g.Builder.ICmp(LLVMIntPredicate.SLT, ms, l.ConstInt(l.I32, -1)),
                "System.ArgumentOutOfRangeException", "The value needs to be either -1 (signifying an infinite timeout), 0 or a positive integer.", "millisecondsDelay");
            g.CallRuntime("csrt_cts_cancel_after", l.Void, [l.Ptr, l.I32], self, ms);
            return default;
        };
        t[$"{Th}.CancellationTokenSource.CancelAfter(System.TimeSpan)"] = (g, inv) =>
        {
            var self = g.EmitValue(inv.Instance!);
            var delay = Arg(g, inv, 0);
            g.NullCheck(self);
            g.CallCoreLib("CancellationRuntime", "CancelAfter", self, delay);
            return default;
        };
        t[$"{Th}.CancellationTokenSource.CreateLinkedTokenSource({Th}.CancellationToken, {Th}.CancellationToken)"] = (g, inv) =>
            g.CallRuntime("csrt_cts_new_linked", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], Arg(g, inv, 0), Arg(g, inv, 1));
        // Tokens are equal when they come from the same source (None and default are both null).
        IntrinsicHandler sameSource = (g, inv) =>
        {
            var a = inv.Instance is { } instance ? g.EmitValue(instance) : Arg(g, inv, 0);
            var b = Arg(g, inv, inv.Instance is null ? 1 : 0);
            return g.Builder.ICmp(LLVMIntPredicate.EQ, a, b);
        };
        // Equals(CancellationToken) is a corelib shadow (CancellationTokenMembers): a boxed token's IEquatable slot needs a function (#96).
        t[$"{Th}.CancellationToken.op_Equality({Th}.CancellationToken, {Th}.CancellationToken)"] = sameSource;
        t[$"{Th}.CancellationToken.op_Inequality({Th}.CancellationToken, {Th}.CancellationToken)"] = (g, inv) =>
            g.Builder.Not(sameSource(g, inv));
        // Dispose() is Dispose(true) through the vtable: classes deriving from the source override Dispose(bool).
        t[$"{Th}.CancellationTokenSource.Dispose()"] = (g, inv) =>
        { g.CallRuntime("csrt_cts_dispose_virtual", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], g.EmitValue(inv.Instance!)); return default; };
        t[$"{Th}.CancellationTokenSource.Dispose(bool)"] = (g, inv) =>
        {
            var self = g.EmitValue(inv.Instance!);
            var disposing = Arg(g, inv, 0);
            // `base.Dispose(disposing)` from an override is the base implementation; other calls dispatch.
            if (inv.IsVirtual) g.CallRuntime("csrt_cts_dispose_bool_virtual", g.Module.Llvm.Void, [g.Module.Llvm.Ptr, g.Module.Llvm.I1], self, disposing);
            else g.CallRuntime("csrt_cts_dispose_bool", g.Module.Llvm.Void, [g.Module.Llvm.Ptr, g.Module.Llvm.I1], self, disposing);
            return default;
        };
        t[$"{Th}.CancellationToken.ThrowIfCancellationRequested()"] = (g, inv) =>
        {
            g.CallRuntime("csrt_token_throw_if_cancellation_requested", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], g.EmitValue(inv.Instance!));
            return default;
        };
        // (#455: a DelayPromise reads TplEventSource.Log)
        t[$"{Tasks}.Task.Delay(int, {Th}.CancellationToken)"] = (g, inv) =>
        {
            var (delay, token) = (Arg(g, inv, 0), Arg(g, inv, 1));
            g.TaskEventSources("TplIfDelay", delay, token);
            return g.CallRuntime("csrt_task_delay_token", g.Module.Llvm.Ptr, [g.Module.Llvm.I32, g.Module.Llvm.Ptr], delay, token);
        };

        t[$"{Tasks}.Task.Delay(int)"] = (g, inv) =>
        {
            var delay = Arg(g, inv, 0);
            g.TaskEventSources("TplIfDelay", delay, LlvmContext.Null(g.Module.Llvm.Ptr));
            return g.CallRuntime("csrt_task_delay", g.Module.Llvm.Ptr, [g.Module.Llvm.I32], delay);
        };
        t[$"{Tasks}.Task.Yield()"] = (g, _) => LlvmContext.Null(g.Module.Llvm.Ptr);
        // .NET's cache first (corelib/Tasks/TaskCache.cs: true/false, -1..8, default values share one task), else a new completed task.
        t[$"{Tasks}.Task.FromResult(TResult)"] = (g, inv) => g.CachedOrCompletedTask(Arg(g, inv, 0), ((INamedTypeSymbol)g.TypeOf(inv)!).TypeArguments[0]);

        IntrinsicHandler whenAll = (g, inv) =>
        {
            var tasks = g.TaskArrayArgument(inv.Arguments[0]);
            g.TaskEventSources("TplIfWhenAll", tasks); // (#455: a WhenAll promise reads TplEventSource.Log)
            var result = ((INamedTypeSymbol)g.TypeOf(inv)!).TypeArguments.FirstOrDefault() is IArrayTypeSymbol array ? array.ElementType : null;
            var size = result is null ? 0 : (long)g.Module.Types.Target.SizeOf(g.Module.Types.Storage(result));
            return g.StampTask(g.CallRuntime("csrt_task_when_all", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32], tasks, g.Module.Llvm.ConstInt(g.Module.Llvm.I32, size)), g.TypeOf(inv));
        };
        t[$"{Tasks}.Task.WhenAll({Tasks}.Task[])"] = whenAll;
        t[$"{Tasks}.Task.WhenAll(System.ReadOnlySpan<{Tasks}.Task>)"] = whenAll;
        t[$"{Tasks}.Task.WhenAll({Tasks}.Task<TResult>[])"] = whenAll;
        t[$"{Tasks}.Task.WhenAll(System.ReadOnlySpan<{Tasks}.Task<TResult>>)"] = whenAll;
        IntrinsicHandler whenAny = (g, inv) =>
        {
            var tasks = g.TaskArrayArgument(inv.Arguments[0]);
            g.TaskEventSources("Tpl"); // (#455: WhenAny's promise continues on each task, which reads TplEventSource.Log)
            return g.StampTask(g.CallRuntime("csrt_task_when_any", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], tasks), g.TypeOf(inv));
        };
        t[$"{Tasks}.Task.WhenAny({Tasks}.Task[])"] = whenAny;
        IntrinsicHandler whenAnyPair = (g, inv) =>
        {
            var tasks = g.ObjectArray([.. inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => a.Value)]);
            g.TaskEventSources("Tpl");
            return g.StampTask(g.CallRuntime("csrt_task_when_any", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], tasks), g.TypeOf(inv));
        };
        t[$"{Tasks}.Task.WhenAny({Tasks}.Task, {Tasks}.Task)"] = whenAnyPair;
        t[$"{Tasks}.Task.WhenAny({Tasks}.Task<TResult>, {Tasks}.Task<TResult>)"] = whenAnyPair;
        t[$"{Tasks}.Task.WhenAny(System.ReadOnlySpan<{Tasks}.Task>)"] = whenAny;
        t[$"{Tasks}.Task.WhenAny({Tasks}.Task<TResult>[])"] = whenAny;
        t[$"{Tasks}.Task.WhenAny(System.ReadOnlySpan<{Tasks}.Task<TResult>>)"] = whenAny;

        // Task.Run queues the work on the thread pool (runtime/async.c, docs/10-async.md).
        // (#455: scheduling and running a task read TplEventSource.Log; UpstreamTaskEventSources creates it then, with event sources on.)
        t[$"{Tasks}.Task.Run(System.Action)"] = (g, inv) =>
        {
            var action = Arg(g, inv, 0);
            g.TaskEventSources("Tpl");
            return g.CallRuntime("csrt_task_run_action", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], action);
        };
        t[$"{Tasks}.Task.Run(System.Func<{Tasks}.Task>)"] = (g, inv) =>
        {
            var function = Arg(g, inv, 0);
            g.TaskEventSources("Tpl");
            return g.CallRuntime("csrt_task_run_func_task", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32], function, g.Module.Llvm.ConstInt(g.Module.Llvm.I32, 0));
        };
        t[$"{Tasks}.Task.Run(System.Func<{Tasks}.Task<TResult>>)"] = (g, inv) =>
        {
            g.TaskEventSources("Tpl");
            var result = ((INamedTypeSymbol)g.TypeOf(inv)!).TypeArguments[0];
            var size = (long)g.Module.Types.Target.SizeOf(g.Module.Types.Storage(result));
            return g.StampTask(g.CallRuntime("csrt_task_run_func_task", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32], Arg(g, inv, 0), g.Module.Llvm.ConstInt(g.Module.Llvm.I32, size)), g.TypeOf(inv));
        };
        // Func<T> with a non-task T: a compiler-generated per-T thunk runs it on the pool.
        t[$"{Tasks}.Task.Run(System.Func<TResult>)"] = (g, inv) =>
        {
            var l = g.Module.Llvm;
            var result = ((INamedTypeSymbol)g.TypeOf(inv)!).TypeArguments[0];
            var size = (long)g.Module.Types.Target.SizeOf(g.Module.Types.Storage(result));
            var thunk = g.Module.TaskRunThunk(result);
            g.TaskEventSources("Tpl");
            return g.StampTask(g.CallRuntime("csrt_task_run_thunk", l.Ptr, [l.Ptr, l.Ptr, l.I32], thunk.Fn, Arg(g, inv, 0), l.ConstInt(l.I32, size)), g.TypeOf(inv));
        };

        foreach (var type in new[] { "Task", "Task<TResult>", "ValueTask" })
        {
            t[$"{Tasks}.{type}.GetAwaiter()"] = self;
            t[$"{Tasks}.{type}.ConfigureAwait(bool)"] = self;
            if (type == "Task<TResult>")
                t[$"{Tasks}.Task<TResult>.ConfigureAwait({Tasks}.ConfigureAwaitOptions)"] = (g, inv) =>
                {
                    var resultType = ((INamedTypeSymbol)g.TypeOf(inv.Instance!)!).TypeArguments[0];
                    return g.CallCoreLibGeneric("TaskConfigureAwaitMembers", "ConfigureAwaitOfT", resultType, g.EmitValue(inv.Instance!), Arg(g, inv, 0));
                };
            if (type.StartsWith("ValueTask", StringComparison.Ordinal)) t[$"{Tasks}.{type}.Preserve()"] = self; // the task itself can be awaited again
            t[$"{Tasks}.{type}.Wait()"] = (g, inv) => { ThrowAggregate(g, Wait(g, g.EmitValue(inv.Instance!)), WaitFrames); return default; };
        }
        t[$"{Tasks}.ValueTask.AsTask()"] = (g, inv) =>
            g.CallRuntime("csrt_valuetask_as_task", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32], g.EmitValue(inv.Instance!), g.Module.Llvm.ConstInt(g.Module.Llvm.I32, 0));
        foreach (var awaiter in TaskAwaiterTypes)
            t[$"{awaiter}.GetResult()"] = (g, inv) =>
            {
                var task = Wait(g, g.EmitValue(inv.Instance!));
                g.CallRuntime("csrt_task_throw_if_faulted", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], task); // the original exception
                return g.TaskResult(task, ResultOf(g, inv));
            };
        foreach (var awaitable in new[] { $"{Rcs}.ConfiguredTaskAwaitable", $"{Rcs}.ConfiguredTaskAwaitable<TResult>",
                     $"{Rcs}.ConfiguredValueTaskAwaitable" })
            t[$"{awaitable}.GetAwaiter()"] = self;

        // The awaiter pattern as compiled async state machines (IL) and custom awaitables call it:
        // OnCompleted/UnsafeOnCompleted register an Action continuation on the task (docs/10-async.md).
        // A TaskAwaiter posts to the captured SynchronizationContext; a configured one (IL code awaits
        // with ConfigureAwait(false), and the awaiter doesn't keep the flag) doesn't.
        IntrinsicHandler OnCompleted(string runtime) => (g, inv) =>
        {
            var task = g.EmitValue(inv.Instance!);
            var continuation = Arg(g, inv, 0);
            g.TaskEventSources("Async"); // (#455: TaskAwaiter.OnCompletedInternal loads the async instrumentation flags)
            g.CallRuntime(runtime, g.Module.Llvm.Void, [g.Module.Llvm.Ptr, g.Module.Llvm.Ptr], task, continuation);
            return default;
        };
        foreach (var awaiter in TaskAwaiterTypes)
        {
            var onCompleted = OnCompleted(awaiter.Contains("Configured", StringComparison.Ordinal)
                ? "csrt_task_on_completed_action_no_context" : "csrt_task_on_completed_action");
            t[$"{awaiter}.OnCompleted(System.Action)"] = onCompleted;
            t[$"{awaiter}.UnsafeOnCompleted(System.Action)"] = onCompleted;
        }
        // Task.Yield(): YieldAwaitable/YieldAwaiter are a null task pointer; the continuation goes to the
        // current SynchronizationContext, else to the pool.
        const string yieldAwaiter = $"{Rcs}.YieldAwaitable.YieldAwaiter";
        t[$"{Rcs}.YieldAwaitable.GetAwaiter()"] = self;
        t[$"{yieldAwaiter}.GetResult()"] = (g, inv) => { g.EmitValue(inv.Instance!); return default; };
        IntrinsicHandler queue = (g, inv) =>
        {
            g.EmitValue(inv.Instance!);
            var continuation = Arg(g, inv, 0);
            g.TaskEventSources("Tpl"); // (#455: YieldAwaiter.QueueContinuation reads TplEventSource.Log)
            g.CallRuntime("csrt_yield_action", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], continuation);
            return default;
        };
        t[$"{yieldAwaiter}.OnCompleted(System.Action)"] = queue;
        t[$"{yieldAwaiter}.UnsafeOnCompleted(System.Action)"] = queue;
    }

    /// <summary>.Wait() / .Result of a faulted task: an AggregateException, thrown from .NET's frames (<paramref name="frames"/>,
    /// listed when the program records stack traces: CoreIntrinsics.LibraryFrames).</summary>
    private static void ThrowAggregate(FunctionCodeGen g, LLVMValueRef task, string frames)
    {
        var l = g.Module.Llvm;
        if (g.Module.StackTraces is null) { g.CallRuntime("csrt_task_throw_aggregate_if_faulted", l.Void, [l.Ptr], task); return; }
        var (table, count) = g.LibraryFrameTable(frames);
        g.CallRuntime("csrt_task_throw_aggregate_if_faulted_traced", l.Void, [l.Ptr, l.Ptr, l.I32], task, table, l.ConstInt(l.I32, count));
    }

    private const string WaitFrames = "System.Threading.Tasks.Task.ThrowIfExceptional(Boolean includeTaskCanceledExceptions)\n"
        + "System.Threading.Tasks.Task.Wait(Int32 millisecondsTimeout, CancellationToken cancellationToken)\nSystem.Threading.Tasks.Task.Wait()";
    private const string ResultFrames = "System.Threading.Tasks.Task`1.GetResultCore(Boolean waitCompletionNotification)";

    private static void AddTaskProperties(Dictionary<string, PropertyHandler> t)
    {
        // Task<TResult>.Factory: a default TaskFactory<TResult> (corelib/Tasks/TaskScheduling.cs).
        t[$"{Tasks}.Task<TResult>.Factory"] = (g, p) =>
            g.CallCoreLibGeneric("TaskFactoryImpl`1", "CreateDefault", [((INamedTypeSymbol)g.S(p.Property.ContainingType)).TypeArguments[0]]);
        foreach (var type in new[] { $"{Tasks}.Task", $"{Tasks}.ValueTask" })
        {
            t[$"{type}.IsFaulted"] = (g, p) => g.CallRuntime("csrt_task_is_faulted", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
            t[$"{type}.IsCanceled"] = (g, p) => g.CallRuntime("csrt_task_is_canceled", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
        }
        t[$"{Tasks}.Task.Exception"] = (g, p) => g.CallRuntime("csrt_task_exception", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
        // TaskStatus from the runtime task's state and flags; Id assigned lazily from a global counter (async.c).
        t[$"{Tasks}.Task.Status"] = (g, p) =>
        {
            var task = g.EmitValue(p.Instance!);
            g.NullCheck(task); // a null Task throws NullReferenceException (csrt_task_status reads null as a default ValueTask)
            return g.CallRuntime("csrt_task_status", g.Module.Llvm.I32, [g.Module.Llvm.Ptr], task);
        };
        t[$"{Tasks}.Task.Id"] = (g, p) =>
        {
            var task = g.EmitValue(p.Instance!);
            g.TaskEventSources("Tpl"); // (#455: Task.NewId reads TplEventSource.Log)
            return g.CallRuntime("csrt_task_id", g.Module.Llvm.I32, [g.Module.Llvm.Ptr], task);
        };
        // AsyncState and CreationOptions: kept for the tasks that have them (corelib/Tasks/TaskState.cs).
        foreach (var name in new[] { "AsyncState", "CreationOptions" })
            t[$"{Tasks}.Task.{name}"] = (g, p) =>
            {
                var task = g.EmitValue(p.Instance!);
                g.NullCheck(task);
                return g.CallCoreLib("TaskState", name, task);
            };
        foreach (var tcs in new[] { $"{Tasks}.TaskCompletionSource", $"{Tasks}.TaskCompletionSource<TResult>" })
            t[$"{tcs}.Task"] = (g, p) => g.EmitValue(p.Instance!);
        const string Th = "System.Threading";
        t[$"{Th}.CancellationTokenSource.Token"] = (g, p) =>
            g.CallRuntime("csrt_cts_token", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!)); // ObjectDisposedException once disposed
        t[$"{Th}.CancellationTokenSource.IsCancellationRequested"] = (g, p) =>
            g.CallRuntime("csrt_token_is_cancellation_requested", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
        t[$"{Th}.CancellationToken.IsCancellationRequested"] = t[$"{Th}.CancellationTokenSource.IsCancellationRequested"];
        t[$"{Th}.CancellationToken.CanBeCanceled"] = (g, p) =>
            g.Builder.ICmp(LLVMIntPredicate.NE, g.EmitValue(p.Instance!), LlvmContext.Null(g.Module.Llvm.Ptr));
        t[$"{Th}.CancellationToken.None"] = (g, _) => LlvmContext.Null(g.Module.Llvm.Ptr);
        // A ManualResetEvent per source, set when it is canceled (corelib/Threading/WaitHandles.cs).
        t[$"{Th}.CancellationToken.WaitHandle"] = (g, p) => g.CallCoreLib("CancellationWaitHandles", "Get", g.EmitValue(p.Instance!));
        PropertyHandler isCompleted = (g, p) => g.CallRuntime("csrt_task_is_completed", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
        foreach (var type in TaskAwaiterTypes.Concat([$"{Tasks}.Task", $"{Tasks}.ValueTask"]))
            t[$"{type}.IsCompleted"] = isCompleted;
        t[$"{Rcs}.YieldAwaitable.YieldAwaiter.IsCompleted"] = (g, p) => { g.EmitValue(p.Instance!); return g.Module.Llvm.False; };
        t[$"{Tasks}.Task.IsCompletedSuccessfully"] = (g, p) =>
            g.CallRuntime("csrt_task_is_completed_successfully", g.Module.Llvm.I1, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
        t[$"{Tasks}.ValueTask.IsCompletedSuccessfully"] = t[$"{Tasks}.Task.IsCompletedSuccessfully"];
        PropertyHandler result = (g, p) =>
        {
            var task = g.EmitValue(p.Instance!);
            g.TaskEventSources("TplIfPending", task);
            g.CallRuntime("csrt_task_wait", g.Module.Llvm.Void, [g.Module.Llvm.Ptr], task);
            ThrowAggregate(g, task, ResultFrames); // .Result wraps failures in an AggregateException
            return g.TaskResult(task, g.TypeOf(p));
        };
        t[$"{Tasks}.Task<TResult>.Result"] = result;
        t[$"{Tasks}.Task.CompletedTask"] = (g, _) => g.CallRuntime("csrt_task_completed_task", g.Module.Llvm.Ptr, []);
        // ValueTask.CompletedTask is default(ValueTask) in .NET (no task object: null here), so it equals `default` (#96).
        t[$"{Tasks}.ValueTask.CompletedTask"] = (g, _) => LlvmContext.Null(g.Module.Llvm.Ptr);
    }

    private static FrozenDictionary<string, ConstructorHandler> BuildConstructors()
    {
        Dictionary<string, ConstructorHandler> t = [];
        // new IntPtr(int|long|void*) / new UIntPtr(uint|ulong|void*): the 64-bit value overloads are checked
        // on 32-bit targets (OverflowException), as in .NET.
        foreach (var (native, parameters) in new[] { ("nint", new[] { "int", "long", "void*" }), ("nuint", new[] { "uint", "ulong", "void*" }) })
            foreach (var parameter in parameters)
                t[$"{native}..ctor({parameter})"] = (g, c) =>
                {
                    var argument = c.Arguments[0];
                    var from = g.S(argument.Parameter!.Type);
                    var to = g.TypeOf(c)!;
                    var value = g.EmitValue(argument.Value);
                    return g.ConvertNumeric(value, from, to, c, isChecked: from is not IPointerTypeSymbol);
                };
        // new Int128(ulong upper, ulong lower) / new UInt128(...): the two halves of the i128.
        foreach (var wide in new[] { "System.Int128", "System.UInt128" })
            t[$"{wide}..ctor(ulong, ulong)"] = (g, c) =>
            {
                var l = g.Module.Llvm;
                var arguments = c.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => g.EmitValue(a.Value)).ToArray();
                var i128 = l.IntTypeOf(128);
                var upper = g.Builder.BinOp(LLVMOpcode.Shl, g.Builder.Cast(LLVMOpcode.ZExt, arguments[0], i128), l.ConstInt(i128, 64));
                return g.Builder.BinOp(LLVMOpcode.Or, upper, g.Builder.Cast(LLVMOpcode.ZExt, arguments[1], i128));
            };
        t[$"{Tasks}.ValueTask..ctor({Tasks}.Task)"] = (g, c) => CtorArg(g, c, 0);
        // The state and creation options are stored inline in csrt_Task (runtime/async.c) and checked in
        // corelib/Tasks/TaskState.cs (only AttachedToParent and RunContinuationsAsynchronously are legal
        // on TaskCompletionSource); continuations are always queued.
        ConstructorHandler newTcs = (g, c) =>
        {
            var l = g.Module.Llvm;
            LLVMValueRef state = default, options = default;
            foreach (var argument in c.Arguments)
            {
                var value = g.Coerce(g.EmitValue(argument.Value), g.TypeOf(argument.Value), g.S(argument.Parameter!.Type));
                if (argument.Parameter!.Name == "state") state = value;
                else if (argument.Parameter.Name == "creationOptions") options = value;
            }
            var result = ((INamedTypeSymbol)g.TypeOf(c)!).TypeArguments.FirstOrDefault();
            var size = result is null ? 0 : (long)g.Module.Types.Target.SizeOf(g.Module.Types.Storage(result));
            var rawTask = state.Handle != 0
                ? g.CallRuntime("csrt_task_new_with_state", l.Ptr, [l.I32, l.Ptr], l.ConstInt(l.I32, size), state)
                : g.CallRuntime("csrt_task_new", l.Ptr, [l.I32], l.ConstInt(l.I32, size));
            var task = g.StampTask(rawTask, g.TypeOf(c));
            if (options.Handle != 0) g.CallCoreLib("TaskState", "Promise", task, LlvmContext.Null(l.Ptr), options);
            return task;
        };
        foreach (var tcs in new[] { $"{Tasks}.TaskCompletionSource", $"{Tasks}.TaskCompletionSource<TResult>" })
        {
            t[$"{tcs}..ctor()"] = newTcs;
            t[$"{tcs}..ctor({Tasks}.TaskCreationOptions)"] = newTcs;
            t[$"{tcs}..ctor(object)"] = newTcs;
            t[$"{tcs}..ctor(object, {Tasks}.TaskCreationOptions)"] = newTcs;
        }
        // new Task(...) / new Task<TResult>(...): a created (cold) task, corelib/Tasks/ColdTasks.cs.
        ConstructorHandler newColdTask = (g, c) =>
        {
            LLVMValueRef Named(string name, LLVMValueRef fallback) =>
                c.Arguments.FirstOrDefault(a => a.Parameter!.Name == name) is { } argument
                    ? g.Coerce(g.EmitValue(argument.Value), g.TypeOf(argument.Value), g.S(argument.Parameter!.Type)) : fallback;
            var l = g.Module.Llvm;
            var withState = c.Arguments.Any(a => a.Parameter!.Name == "state");
            var body = Named(c.Constructor!.Parameters[0].Name, default);
            var state = withState ? Named("state", default) : default;
            var token = Named("cancellationToken", LlvmContext.Null(l.Ptr));
            var options = Named("creationOptions", l.ConstInt(l.I32, 0));
            LLVMValueRef[] args = withState ? [body, state, token, options] : [body, token, options];
            return ((INamedTypeSymbol)g.TypeOf(c)!).TypeArguments is [var result]
                ? g.CallCoreLibGenericMethod("ColdTasks", withState ? "CreateFuncWithState" : "CreateFunc", [result], args)
                : g.CallCoreLib("ColdTasks", withState ? "CreateWithState" : "Create", args);
        };
        const string token = "System.Threading.CancellationToken", options = $"{Tasks}.TaskCreationOptions";
        // Task<TResult>(bool canceled, TResult result, TaskCreationOptions, CancellationToken) (internal): a task completed at creation,
        // which CoreLib caches (SemaphoreSlim's s_trueTask). Only the public creation options are visible through CreationOptions,
        // as .NET masks its internal ones (DoNotDispose).
        t[$"{Tasks}.Task<TResult>..ctor(bool, TResult, {options}, {token})"] = (g, c) =>
            g.CallCoreLibGenericMethod("ColdTasks", "Completed", [((INamedTypeSymbol)g.TypeOf(c)!).TypeArguments[0]],
                CtorArg(g, c, 0), CtorArg(g, c, 1), CtorArg(g, c, 2), CtorArg(g, c, 3));
        foreach (var (type, plain, stateful) in new[] { ("Task", "System.Action", "System.Action<object>"), ("Task<TResult>", "System.Func<TResult>", "System.Func<object, TResult>") })
            foreach (var parameters in new[] { plain, $"{plain}, {token}", $"{plain}, {options}", $"{plain}, {token}, {options}",
                         $"{stateful}, object", $"{stateful}, object, {token}", $"{stateful}, object, {options}", $"{stateful}, object, {token}, {options}" })
                t[$"{Tasks}.{type}..ctor({parameters})"] = newColdTask;
        t["System.Threading.CancellationTokenSource..ctor()"] = (g, _) => g.CallRuntime("csrt_cts_new", g.Module.Llvm.Ptr, []);
        t["System.Threading.CancellationToken..ctor(bool)"] = (g, c) =>
            g.CallRuntime("csrt_token_new", g.Module.Llvm.Ptr, [g.Module.Llvm.I1], CtorArg(g, c, 0));
        t["System.Threading.CancellationTokenSource..ctor(int)"] = (g, c) =>
            g.CallRuntime("csrt_cts_new_after", g.Module.Llvm.Ptr, [g.Module.Llvm.I32], CtorArg(g, c, 0));
        t["System.Threading.CancellationTokenSource..ctor(System.TimeSpan)"] = (g, c) =>
            g.CallRuntime("csrt_cts_new_after", g.Module.Llvm.Ptr, [g.Module.Llvm.I32],
                g.CallCoreLib("CancellationRuntime", "DelayMilliseconds", CtorArg(g, c, 0)));
        t["System.Threading.CancellationTokenSource..ctor(System.TimeSpan, System.TimeProvider)"] = (g, c) =>
            g.CallCoreLib("CancellationRuntime", "CreateWithTimeProvider", CtorArg(g, c, 0), CtorArg(g, c, 1));
        // A non-generic ValueTask over an IValueTaskSource: bridged to a csrt task (corelib/AsyncIterators.cs).
        // ValueTask<TResult> is a struct (corelib/Tasks/ValueTaskOfT.cs) and holds its source as .NET does.
        t[$"{Tasks}.ValueTask..ctor({Tasks}.Sources.IValueTaskSource, short)"] = (g, c) =>
            g.CallCoreLibGeneric("ValueTaskSourceBridge", "Create", [], CtorArg(g, c, 0), CtorArg(g, c, 1));
        // `a..b` compiled to IL: two Index conversions and this constructor.
        t["System.Range..ctor(System.Index, System.Index)"] = (g, c) => g.MakeRange(CtorArg(g, c, 0), CtorArg(g, c, 1));
        t["System.Index..ctor(int, bool)"] = (g, c) => g.MakeIndex(CtorArg(g, c, 0), CtorArg(g, c, 1));
        t["string..ctor(char, int)"] = (g, c) =>
            g.CallRuntime("csrt_string_new_repeat", g.Module.Llvm.Ptr, [g.Module.Llvm.I16, g.Module.Llvm.I32], CtorArg(g, c, 0), CtorArg(g, c, 1));
        // Strings from native memory: new string(char*, int, int) / (char*) / (sbyte*).
        t["string..ctor(char*, int, int)"] = (g, c) =>
        {
            var l = g.Module.Llvm;
            var b = g.Builder;
            var args = new LLVMValueRef[3];
            foreach (var argument in c.Arguments)
                args[argument.Parameter!.Ordinal] = g.Coerce(g.EmitValue(argument.Value), g.TypeOf(argument.Value), g.S(argument.Parameter!.Type));
            var (ptr, start, len) = (args[0], args[1], args[2]);
            g.ThrowLibraryExceptionIf(b.ICmp(LLVMIntPredicate.SLT, start, l.ConstInt(l.I32, 0)),
                "System.ArgumentOutOfRangeException", "Non-negative number required.", "startIndex");
            g.ThrowLibraryExceptionIf(b.ICmp(LLVMIntPredicate.SLT, len, l.ConstInt(l.I32, 0)),
                "System.ArgumentOutOfRangeException", "Non-negative number required.", "length");
            var emptyBlock = g.NewBlock("str.empty");
            var nonEmptyBlock = g.NewBlock("str.nonempty");
            var doneBlock = g.NewBlock("str.done");
            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, len, l.ConstInt(l.I32, 0)), emptyBlock, nonEmptyBlock);
            b.PositionAtEnd(emptyBlock);
            var empty = g.Module.StringLiteral("");
            var emptyEnd = b.InsertBlock;
            b.Br(doneBlock);
            b.PositionAtEnd(nonEmptyBlock);
            g.ThrowLibraryExceptionIf(b.ICmp(LLVMIntPredicate.EQ, ptr, LlvmContext.Null(l.Ptr)),
                "System.ArgumentOutOfRangeException", "Pointer startIndex and length do not refer to a valid string.", "ptr");
            var first = b.InBoundsGep(l.I16, ptr, [b.Cast(LLVMOpcode.SExt, start, l.I64)]);
            var created = g.CallRuntime("csrt_string_new_from_utf16", l.Ptr, [l.Ptr, l.I32], first, len);
            var createdEnd = b.InsertBlock;
            b.Br(doneBlock);
            b.PositionAtEnd(doneBlock);
            var phi = b.Phi(l.Ptr, "str");
            IrBuilder.AddIncoming(phi, empty, emptyEnd);
            IrBuilder.AddIncoming(phi, created, createdEnd);
            return phi;
        };
        t["string..ctor(char*)"] = (g, c) =>
            g.CallRuntime("csrt_pinvoke_string_from_native", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32, g.Module.Llvm.I1],
                CtorArg(g, c, 0), g.Module.Llvm.ConstInt(g.Module.Llvm.I32, ModuleCodeGen.StringUtf16), g.Module.Llvm.False);
        // .NET Core decodes new string(sbyte*) as UTF-8 on every platform (not the ANSI code page).
        t["string..ctor(sbyte*)"] = (g, c) =>
            g.CallRuntime("csrt_pinvoke_string_from_native", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32, g.Module.Llvm.I1],
                CtorArg(g, c, 0), g.Module.Llvm.ConstInt(g.Module.Llvm.I32, ModuleCodeGen.StringUtf8), g.Module.Llvm.False);
        t["string..ctor(sbyte*, int, int)"] = (g, c) =>
        {
            var l = g.Module.Llvm;
            var b = g.Builder;
            var args = new LLVMValueRef[3];
            foreach (var argument in c.Arguments)
                args[argument.Parameter!.Ordinal] = g.Coerce(g.EmitValue(argument.Value), g.TypeOf(argument.Value), g.S(argument.Parameter!.Type));
            var (ptr, start, len) = (args[0], args[1], args[2]);
            g.ThrowLibraryExceptionIf(b.ICmp(LLVMIntPredicate.SLT, start, l.ConstInt(l.I32, 0)),
                "System.ArgumentOutOfRangeException", "Non-negative number required.", "startIndex");
            g.ThrowLibraryExceptionIf(b.ICmp(LLVMIntPredicate.SLT, len, l.ConstInt(l.I32, 0)),
                "System.ArgumentOutOfRangeException", "Non-negative number required.", "length");
            var emptyBlock = g.NewBlock("str.sbyte.empty");
            var nonEmptyBlock = g.NewBlock("str.sbyte.nonempty");
            var doneBlock = g.NewBlock("str.sbyte.done");
            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, len, l.ConstInt(l.I32, 0)), emptyBlock, nonEmptyBlock);
            b.PositionAtEnd(emptyBlock);
            var empty = g.Module.StringLiteral("");
            var emptyEnd = b.InsertBlock;
            b.Br(doneBlock);
            b.PositionAtEnd(nonEmptyBlock);
            g.ThrowLibraryExceptionIf(b.ICmp(LLVMIntPredicate.EQ, ptr, LlvmContext.Null(l.Ptr)),
                "System.ArgumentNullException", "Value cannot be null.", "value");
            var first = b.InBoundsGep(l.I8, ptr, [b.Cast(LLVMOpcode.SExt, start, l.I64)]);
            var sizeType = g.Types.NativeInt;
            var created = g.CallRuntime("csrt_string_from_utf8_n", l.Ptr, [l.Ptr, sizeType], first, b.Cast(LLVMOpcode.SExt, len, sizeType));
            var createdEnd = b.InsertBlock;
            b.Br(doneBlock);
            b.PositionAtEnd(doneBlock);
            var phi = b.Phi(l.Ptr, "str");
            IrBuilder.AddIncoming(phi, empty, emptyEnd);
            IrBuilder.AddIncoming(phi, created, createdEnd);
            return phi;
        };
        t["string..ctor(char[], int, int)"] = (g, c) =>
            g.CallRuntime("csrt_string_new_from_char_range", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr, g.Module.Llvm.I32, g.Module.Llvm.I32],
                CtorArg(g, c, 0), CtorArg(g, c, 1), CtorArg(g, c, 2));
        t["string..ctor(char[])"] = (g, c) =>
            g.CallRuntime("csrt_string_new_from_chars", g.Module.Llvm.Ptr, [g.Module.Llvm.Ptr], CtorArg(g, c, 0));
        return t.ToFrozenDictionary();
    }

    private static FrozenDictionary<string, PropertyHandler> BuildProperties()
    {
        Dictionary<string, PropertyHandler> t = [];
        AddTaskProperties(t);
        t["System.Reflection.Assembly.EntryPoint"] = (g, p) => g.AssemblyEntryPoint(g.EmitValue(p.Instance!), p);
        t["string.Length"] = (g, p) =>
        {
            var s = g.EmitValue(p.Instance!);
            g.NullCheck(s);
            var l = g.Module.Llvm;
            return g.LoadStringLength(s);
        };
        t["string.this[int]"] = (g, p) =>
        {
            var s = g.EmitValue(p.Instance!);
            return g.StringCharAt(s, g.EmitValue(p.Arguments[0].Value));
        };
        t["System.Array.Length"] = (g, p) =>
            g.Builder.Cast(LLVMOpcode.Trunc, g.ArrayLength(g.EmitValue(p.Instance!)), g.Module.Llvm.I32);
        t["System.Array.Rank"] = (g, p) =>
        {
            var array = g.EmitValue(p.Instance!);
            if (g.TypeOf(p.Instance!) is IArrayTypeSymbol a) { g.NullCheck(array); return g.Module.Llvm.ConstInt(g.Module.Llvm.I32, a.Rank); }
            // An `Array`: only the object's method table knows (rectangular tables carry their rank).
            g.NullCheck(array);
            return g.CallRuntime("csrt_array_rank", g.Module.Llvm.I32, [g.Module.Llvm.Ptr], array);
        };
        t["System.Array.LongLength"] = (g, p) => g.ArrayLength(g.EmitValue(p.Instance!));
        t["System.Environment.TickCount64"] = (g, _) =>
            g.CallRuntime("csrt_environment_tick_count64", g.Module.Llvm.I64, []);
        t["System.Collections.Generic.IEnumerator<T>.Current"] = (g, p) =>
            g.ArrayEnumeratorCurrent(g.EmitValue(p.Instance!), g.TypeOf(p)!);
        t["System.Collections.IEnumerator.Current"] = (g, p) =>
        {
            if (!g.TryArrayEnumerator(p.Instance, out var element))
                throw CompileError.Unsupported("IEnumerator.Current on a non-array enumerator", p);
            var value = g.ArrayEnumeratorCurrent(g.EmitValue(p.Instance!), element);
            return element.IsValueType ? g.Box(value, element, p) : value;
        };
        t["System.CharEnumerator.Current"] = (g, p) => g.StringEnumeratorCurrent(g.EmitValue(p.Instance!));
        // Int128 / UInt128 constants (i128; built with shifts since LLVMConstInt takes 64 bits).
        foreach (var type in new[] { "System.Int128", "System.UInt128" })
        {
            var signed = type == "System.Int128";
            LLVMValueRef AllOnes(FunctionCodeGen g) => g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), -1);
            LLVMValueRef TopBit(FunctionCodeGen g) => g.Builder.BinOp(LLVMOpcode.Shl, g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), 1),
                g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), 127));
            t[$"{type}.Zero"] = (g, _) => g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), 0);
            t[$"{type}.One"] = (g, _) => g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), 1);
            t[$"{type}.MinValue"] = (g, _) => signed ? TopBit(g) : g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), 0);
            t[$"{type}.MaxValue"] = (g, _) => signed ? g.Builder.BinOp(LLVMOpcode.LShr, AllOnes(g), g.Module.Llvm.ConstInt(g.Module.Llvm.IntTypeOf(128), 1)) : AllOnes(g);
        }
        t["System.Threading.Thread.ThreadState"] = (g, p) =>
            g.CallRuntime("csrt_thread_get_state", g.Module.Llvm.I32, [g.Module.Llvm.Ptr], g.EmitValue(p.Instance!));
        t["System.Environment.NewLine"] = (g, _) => g.Module.StringLiteral(g.Module.NewLine);
        return t.ToFrozenDictionary();
    }

    // ---- helpers ------------------------------------------------------------------------------

    /// <summary>Receiver for System.Object's virtuals: value types (without an override) are boxed first.</summary>
    /// <summary>
    /// A call of System.Object's own ToString/Equals/GetHashCode in csrt. Method tables declare these with a
    /// generic slot signature, so the call states the real one.
    /// </summary>
    private static LLVMValueRef ObjectDefault(FunctionCodeGen g, string name, LLVMTypeRef ret, LLVMTypeRef[] parameters, params LLVMValueRef[] args)
    {
        var fn = g.Module.Runtime(name, ret, parameters).Fn;
        return g.Builder.Call(g.Module.Llvm.FunctionType(ret, parameters), fn, args);
    }

    private static LLVMValueRef ObjectReceiver(FunctionCodeGen g, IOperation instance)
    {
        var value = g.EmitValue(instance);
        if (g.TypeOf(instance) is { IsValueType: true } valueType) return g.Box(value, valueType, instance);
        g.NullCheck(value);
        return value;
    }

    /// <summary>Which console stream a TextWriter/TextReader receiver is ("Out", "Error", "In").</summary>
    private static string ConsoleStream(IInvocationOperation inv) =>
        inv.Instance is IPropertyReferenceOperation { Property.ContainingType.Name: "Console", Property.Name: var name }
            ? name
            : throw CompileError.Unsupported("TextWriter/TextReader other than Console.Out/Error/In", inv);

    private static void WriteTo(FunctionCodeGen g, IInvocationOperation inv, IOperation? value, bool newline)
    {
        var l = g.Module.Llvm;
        if (ConsoleStream(inv) == "Out")
        {
            if (value is not null) WriteValue(g, value);
            if (newline) NewLine(g);
            else ConsoleFlush(g);
            return;
        }
        var text = value is null ? g.Module.StringLiteral("") : g.ToStringValue(value);
        if (newline) text = g.ConcatStrings(text, g.Module.StringLiteral(g.Module.NewLine));
        g.CallRuntime("csrt_console_error_write_string", l.Void, [l.Ptr], text);
    }

    private static void ConsoleLock(FunctionCodeGen g, bool acquire) =>
        g.CallRuntime(acquire ? "csrt_console_lock" : "csrt_console_unlock", g.Module.Llvm.Void, []);

    /// <summary>Strips the boxing conversion of an enum/integer value passed as Enum/object.</summary>
    private static IOperation UnboxEnum(IOperation op) => UnboxEnum(null, op);

    private static IOperation UnboxEnum(FunctionCodeGen? g, IOperation op)
    {
        while (true)
        {
            // Stop at the enum: `((E)i).HasFlag(f)` converts an int to E first, and the int isn't the enum value's type.
            var type = g is null ? op.Type : g.TypeOf(op);
            if (type is { TypeKind: TypeKind.Enum }) return op;
            if (op is IConversionOperation c && (g is null ? c.Operand.Type : g.TypeOf(c.Operand)) is { IsValueType: true }) op = c.Operand;
            else if (op is IlValueOperation { BoxedFrom: { } boxed }) op = boxed; // IL's `box E`
            else return op;
        }
    }

    /// <summary>Ends a WriteLine: the runtime writes the newline and flushes, as .NET's autoflushing Console.Out.</summary>
    private static void NewLine(FunctionCodeGen g) => g.CallRuntime("csrt_console_newline", g.Module.Llvm.Void, []);

    /// <summary>Ends a Console.Out Write: .NET's console writer autoflushes, so the text reaches stdout before the call returns.</summary>
    internal static void ConsoleFlush(FunctionCodeGen g) => g.CallRuntime("csrt_console_flush", g.Module.Llvm.Void, []);

    private static void WriteValue(FunctionCodeGen g, IOperation argument) => WriteValue(g, argument, null);

    /// <summary>Writes a value; with <paramref name="newline"/> set, the write (+ newline) is atomic w.r.t. other threads.</summary>
    private static void WriteValue(FunctionCodeGen g, IOperation argument, bool? newline)
    {
        var l = g.Module.Llvm;
        var op = FunctionCodeGen.Unbox(argument);
        var type = g.TypeOf(op);
        void Emit(string name, LLVMTypeRef argType, LLVMValueRef value)
        {
            if (newline is null) { g.CallRuntime(name, l.Void, [argType], value); return; }
            ConsoleLock(g, true);
            g.CallRuntime(name, l.Void, [argType], value);
            if (newline == true) NewLine(g);
            else ConsoleFlush(g);
            ConsoleLock(g, false);
        }
        if (op.ConstantValue.HasValue || type is null || type.TypeKind == TypeKind.Enum)
        {
            Emit("csrt_console_write_string", l.Ptr, g.ToStringValue(op));
            return;
        }
        (string Name, LLVMTypeRef Type)? direct = type.SpecialType switch
        {
            SpecialType.System_String => ("csrt_console_write_string", l.Ptr),
            SpecialType.System_Int32 => ("csrt_console_write_i32", l.I32),
            SpecialType.System_Int64 => ("csrt_console_write_i64", l.I64),
            SpecialType.System_UInt32 => ("csrt_console_write_u32", l.I32),
            SpecialType.System_UInt64 => ("csrt_console_write_u64", l.I64),
            SpecialType.System_Double => ("csrt_console_write_f64", l.F64),
            SpecialType.System_Single => ("csrt_console_write_f32", l.F32),
            SpecialType.System_Boolean => ("csrt_console_write_bool", l.I1),
            SpecialType.System_Char => ("csrt_console_write_char", l.I16),
            _ => null,
        };
        if (direct is { } d && type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64)
        {
            // A negative number starts with the current culture's NegativeSign (U+2212 in sv-SE, for
            // instance), as int.ToString() does: only non-negative values take the culture-free digit writer.
            var value = g.EmitValue(op);
            var negative = g.NewBlock("write.negative");
            var digits = g.NewBlock("write.digits");
            var done = g.NewBlock("write.done");
            g.Builder.CondBr(g.Builder.ICmp(LLVMIntPredicate.SLT, value, l.ConstInt(value.Type, 0)), negative, digits);
            g.Builder.PositionAtEnd(negative);
            var wide = value.Type.IntWidth == 64 ? value : g.Builder.Cast(LLVMOpcode.SExt, value, l.I64);
            Emit("csrt_console_write_string", l.Ptr, g.CallCoreLib("Number", "Int64ToDecStr", wide));
            g.Builder.Br(done);
            g.Builder.PositionAtEnd(digits);
            Emit(d.Name, d.Type, value);
            g.Builder.Br(done);
            g.Builder.PositionAtEnd(done);
        }
        else if (direct is { } d2)
            Emit(d2.Name, d2.Type, g.EmitValue(op));
        else
            Emit("csrt_console_write_string", l.Ptr, g.ToStringValue(op));
    }

    /// <summary>
    /// System.MathF, and the System.Math members of the same libm functions: the C runtime's functions as .NET calls them
    /// (sinf, powf, ...), LLVM's exact intrinsics for the IEEE operations. The float versions are the libm's own, so results
    /// are bit for bit those of .NET on the same machine; the members that are plain C# in .NET are in corelib/FloatingPointMath.cs.
    /// </summary>
    private static void AddMathF(Dictionary<string, IntrinsicHandler> t)
    {
        static string Cap(string name) => char.ToUpperInvariant(name[0]) + name[1..];
        foreach (var name in new[] { "acosh", "asinh", "atanh" })
            t[$"System.Math.{Cap(name)}(double)"] = (g, inv) => CallUnaryF64(g, name, Arg(g, inv, 0));
        t["System.Math.FusedMultiplyAdd(double, double, double)"] = (g, inv) => g.EmitFma(Arg(g, inv, 0), Arg(g, inv, 1), Arg(g, inv, 2));
        t["System.Math.CopySign(double, double)"] = (g, inv) => CallBinary(g, "llvm.copysign.f64", g.Module.Llvm.F64, Arg(g, inv, 0), Arg(g, inv, 1));
        foreach (var name in new[] { "acos", "acosh", "asin", "asinh", "atan", "atanh", "cbrt", "cos", "cosh", "exp", "log", "log10", "sin", "sinh", "tan", "tanh" })
            t[$"System.MathF.{Cap(name)}(float)"] = (g, inv) => CallUnary(g, name + "f", g.Module.Llvm.F32, Arg(g, inv, 0));
        foreach (var name in new[] { "pow", "atan2" })
            t[$"System.MathF.{Cap(name)}(float, float)"] = (g, inv) => CallBinary(g, name + "f", g.Module.Llvm.F32, Arg(g, inv, 0), Arg(g, inv, 1));
        foreach (var (name, llvm) in new[] { ("Sqrt", "sqrt"), ("Abs", "fabs"), ("Floor", "floor"), ("Ceiling", "ceil"), ("Truncate", "trunc"),
                     ("Round", "roundeven") /* MidpointRounding.ToEven */, ("Log2", "log2") })
            t[$"System.MathF.{name}(float)"] = (g, inv) => CallUnary(g, $"llvm.{llvm}.f32", g.Module.Llvm.F32, Arg(g, inv, 0));
        t["System.MathF.FusedMultiplyAdd(float, float, float)"] = (g, inv) => g.EmitFma(Arg(g, inv, 0), Arg(g, inv, 1), Arg(g, inv, 2));
        t["System.MathF.CopySign(float, float)"] = (g, inv) => CallBinary(g, "llvm.copysign.f32", g.Module.Llvm.F32, Arg(g, inv, 0), Arg(g, inv, 1));
        // IEEE 754-2019 maximum/minimum, as Math.Max/Min above.
        t["System.MathF.Max(float, float)"] = (g, inv) => g.IeeeMinMax(true, Arg(g, inv, 0), Arg(g, inv, 1));
        t["System.MathF.Min(float, float)"] = (g, inv) => g.IeeeMinMax(false, Arg(g, inv, 0), Arg(g, inv, 1));
        // Math.SinCos / MathF.SinCos: the IL is `IsKnownConstant(x) ? (Sin(x), Cos(x)) : SinCos(x)`, a call RyuJIT expands to the C runtime's
        // sincos; csharpc computes the pair with the same libm sin and cos as Math.Sin and Math.Cos. ConvertToIntegerNative<TInteger> calls
        // itself for a primitive TInteger (FunctionCodeGen.NativeConversions.cs).
        foreach (var (type, sin, cos) in new[] { ("System.Math.SinCos(double)", "sin", "cos"), ("System.MathF.SinCos(float)", "sinf", "cosf") })
            t[type] = (g, inv) =>
            {
                var x = Arg(g, inv, 0);
                var tuple = g.S(inv.TargetMethod.ReturnType);
                var pair = LlvmContext.Null(g.Module.Types.Value(tuple));
                pair = g.Builder.InsertValue(pair, CallUnary(g, sin, x.Type, x), 0);
                return g.Builder.InsertValue(pair, CallUnary(g, cos, x.Type, x), 1);
            };
        foreach (var type in new[] { "double", "float" })
            t[$"{type}.ConvertToIntegerNative({type})"] = (g, inv) => g.ConvertToIntegerNative(inv, Arg(g, inv, 0));
        // [Intrinsic] members whose CoreLib IL only calls itself (RyuJIT expands them; the slicer refuses to copy such a body). .NET leaves
        // the precision of the estimates open (RCPSS / FRECPE where the hardware has them, 1 / x elsewhere); the exact quotient is always within
        // it. MultiplyAddEstimate is a fused multiply-add where NativeAOT's instruction set has FMA (arm64, or an x64 CPU named with --cpu /
        // --features) and a multiply then an add elsewhere (TargetMachine.FusedMultiplyAddEstimate); FusedMultiplyAdd is always fused.
        foreach (var (type, suffix, math) in new[] { ("double", "f64", "System.Math"), ("float", "f32", "System.MathF") })
        {
            LLVMTypeRef F(FunctionCodeGen g) => suffix == "f64" ? g.Module.Llvm.F64 : g.Module.Llvm.F32;
            LLVMValueRef One(FunctionCodeGen g) => LlvmContext.ConstReal(F(g), 1.0);
            t[$"{math}.ReciprocalEstimate({type})"] = t[$"{type}.ReciprocalEstimate({type})"] = (g, inv) =>
                g.Builder.BinOp(LLVMOpcode.FDiv, One(g), Arg(g, inv, 0));
            t[$"{math}.ReciprocalSqrtEstimate({type})"] = t[$"{type}.ReciprocalSqrtEstimate({type})"] = (g, inv) =>
                g.Builder.BinOp(LLVMOpcode.FDiv, One(g), CallUnary(g, $"llvm.sqrt.{suffix}", F(g), Arg(g, inv, 0)));
            t[$"{type}.MultiplyAddEstimate({type}, {type}, {type})"] = (g, inv) => g.Module.Types.Target.FusedMultiplyAddEstimate
                ? g.EmitFma(Arg(g, inv, 0), Arg(g, inv, 1), Arg(g, inv, 2))
                : g.Builder.BinOp(LLVMOpcode.FAdd, g.Builder.BinOp(LLVMOpcode.FMul, Arg(g, inv, 0), Arg(g, inv, 1)), Arg(g, inv, 2));
        }
    }

    private static LLVMValueRef CallUnary(FunctionCodeGen g, string name, LLVMTypeRef type, LLVMValueRef x)
    {
        var f = g.Module.Intrinsic(name, type, type);
        return g.Builder.Call(f.Type, f.Fn, [x]);
    }

    private static LLVMValueRef CallUnaryF64(FunctionCodeGen g, string name, LLVMValueRef x)
    {
        var f = g.Module.Intrinsic(name, g.Module.Llvm.F64, g.Module.Llvm.F64);
        return g.Builder.Call(f.Type, f.Fn, [x]);
    }

    private static LLVMValueRef CallBinary(FunctionCodeGen g, string name, LLVMTypeRef type, LLVMValueRef x, LLVMValueRef y)
    {
        var f = g.Module.Intrinsic(name, type, type, type);
        return g.Builder.Call(f.Type, f.Fn, [x, y]);
    }

    private static LLVMValueRef SelectCompare(FunctionCodeGen g, LLVMValueRef a, LLVMValueRef b, LLVMIntPredicate keepAWhen) =>
        g.Builder.Select(g.Builder.ICmp(keepAWhen, a, b), a, b);
}
