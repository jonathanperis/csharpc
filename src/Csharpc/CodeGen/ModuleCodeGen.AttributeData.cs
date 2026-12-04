using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// CustomAttributeData as constant data (csrt_AttributeData, csrt.h). It used to be a generated function per application that
/// allocated every array, box and Type list inline, about 1 KB of code each: 200 KB in a program whose event sources are described.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private bool _attributeDataUsed;
    private readonly Dictionary<string, LLVMValueRef> _attributeShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<(SpecialType Type, long Bits), LLVMValueRef> _attributeBoxes = [];

    /// <summary>The program builds CustomAttributeData objects (the corelib's ReflectionRuntime.AttributeData is lowered).</summary>
    internal LLVMValueRef NoteAttributeDataUsed()
    {
        _attributeDataUsed = true;
        return Llvm.True;
    }

    private LLVMValueRef AttributeData(AttributeInstance instance)
    {
        instance = AsNativeAot(instance);
        var values = instance.Fixed.Concat(instance.Named.Select(n => n.Value)).Select(AttributeValueConstant).ToList();
        return Constant("csharpc.attribute.data", Llvm.ConstStruct([AttributeShape(instance), .. values]));
    }

    /// <summary>
    /// NativeAOT's metadata has no array-of-Type constant apart from a declared Type[]: a Type[] given where object is declared (a parameter,
    /// a named member, an element of an object[]) reads back as an object[] whose elements carry their types.
    /// </summary>
    private AttributeInstance AsNativeAot(AttributeInstance instance)
    {
        var objectType = Compilation.GetSpecialType(SpecialType.System_Object);
        AttributeValue Boxed(AttributeValue value)
        {
            if (value is not { Value: ImmutableArray<AttributeValue> elements, Type: IArrayTypeSymbol { ElementType: var element } }) return value;
            if (element is INamedTypeSymbol { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
                return new AttributeValue(Compilation.CreateArrayTypeSymbol(objectType), elements.Select(e => e.Value is null ? e with { Type = objectType } : e).ToImmutableArray());
            return element.SpecialType == SpecialType.System_Object ? value with { Value = elements.Select(Boxed).ToImmutableArray() } : value;
        }
        ITypeSymbol? DeclaredType(string name, bool isField)
        {
            for (INamedTypeSymbol? t = instance.Constructor.ContainingType; t is not null; t = t.BaseType)
                foreach (var member in t.GetMembers(name))
                    if (isField ? member is IFieldSymbol : member is IPropertySymbol) return (member as IFieldSymbol)?.Type ?? ((IPropertySymbol)member).Type;
            return null;
        }
        // The elements of a declared object[] are object locations too.
        AttributeValue In(ITypeSymbol? declared, AttributeValue value) =>
            declared is { SpecialType: SpecialType.System_Object } or IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object } ? Boxed(value) : value;
        return instance with
        {
            Fixed = [.. instance.Fixed.Select((v, i) => In(i < instance.Constructor.Parameters.Length ? instance.Constructor.Parameters[i].Type : null, v))],
            Named = [.. instance.Named.Select(n => (n.Name, n.IsField, In(DeclaredType(n.Name, n.IsField), n.Value)))],
        };
    }

    private LLVMValueRef AttributeShape(AttributeInstance instance)
    {
        var ctor = instance.Constructor;
        var types = ctor.Parameters.Select(p => p.Type).Concat(instance.Fixed.Select(AttributeValueType)).Select(AttributeTypeTable).ToList();
        var named = instance.Named.Select(n => (Name: (n.IsField ? "F:" : "P:") + n.Name, Type: AttributeTypeTable(AttributeValueType(n.Value)))).ToList();
        var key = Mangler.Method(ctor) + "|" + string.Join(",", types.Select(t => t.Handle)) + "|" + string.Join(",", named.Select(n => n.Name + "=" + n.Type.Handle));
        if (_attributeShapes.TryGetValue(key, out var existing)) return existing;
        var type = AttributeTypeTable(ctor.ContainingType);
        return _attributeShapes[key] = Constant("csharpc.attribute.shape", Llvm.ConstStruct([type, Llvm.ConstInt(Llvm.I32, ctor.Parameters.Length),
            Llvm.ConstInt(Llvm.I32, instance.Fixed.Length), Llvm.ConstInt(Llvm.I32, named.Count), Llvm.ConstInt(Llvm.I32, 0),
            .. types, .. named.SelectMany(n => new[] { StringLiteral(n.Name), n.Type })]));
    }

    private LLVMValueRef AttributeTypeTable(ITypeSymbol type)
    {
        FunctionCodeGen.NoteTypeObject(this, type);
        return MetadataMethodTable(type);
    }

    /// <summary>The type reflection reports for a value: a null object argument is encoded (and read back) as a null string.</summary>
    private ITypeSymbol AttributeValueType(AttributeValue value) =>
        value is { Value: null, Type.SpecialType: SpecialType.System_Object } ? Compilation.GetSpecialType(SpecialType.System_String) : value.Type;

    private LLVMValueRef AttributeValueConstant(AttributeValue value)
    {
        switch (value.Value)
        {
            case null: return LlvmContext.Null(Llvm.Ptr);
            case string text: return StringLiteral(text);
            case ITypeSymbol type: return Tagged(AttributeTypeTable(type), 1);
            case ImmutableArray<AttributeValue> elements:
                // object[]: each element reports its own type, not object.
                var typed = value.Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object };
                var items = elements.SelectMany(e => typed ? new[] { AttributeTypeTable(AttributeValueType(e)), AttributeValueConstant(e) } : [AttributeValueConstant(e)]);
                return Tagged(Constant("csharpc.attribute.array", Llvm.ConstStruct([Llvm.ConstInt(Types.NativeInt, elements.Length), .. items])), typed ? 3 : 2);
            case var primitive:
                var bits = primitive switch
                {
                    bool b => b ? 1L : 0L,
                    char c => c,
                    sbyte n => n,
                    byte n => n,
                    short n => n,
                    ushort n => n,
                    int n => n,
                    uint n => n,
                    long n => n,
                    ulong n => unchecked((long)n),
                    float f => BitConverter.SingleToUInt32Bits(f),
                    double d => BitConverter.DoubleToInt64Bits(d),
                    _ => throw CompileError.Unsupported($"attribute argument of type {primitive.GetType().Name}", (ISymbol?)null!),
                };
                var boxed = FunctionCodeGen.ConstantTypeOf(Compilation, primitive);
                if (_attributeBoxes.TryGetValue((boxed.SpecialType, bits), out var box)) return box;
                return _attributeBoxes[(boxed.SpecialType, bits)] = Constant("csharpc.attribute.box", Llvm.ConstStruct(MetadataMethodTable(boxed), Llvm.ConstInt(Llvm.I64, bits)));
        }
    }

    private LLVMValueRef Constant(string name, LLVMValueRef init) // 8-aligned: the low bits of its address are free for tags
    {
        var global = Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetAlignment(global, 8);
        return global;
    }

    private LLVMValueRef Tagged(LLVMValueRef pointer, int tag) => Native.LLVMConstInBoundsGEP2(Llvm.I8, pointer, [Llvm.ConstInt(Llvm.I64, tag)], 1);
}
