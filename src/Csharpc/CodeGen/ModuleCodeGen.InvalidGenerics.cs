using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// MakeGenericType / MakeGenericMethod argument lists that violate the definition's constraints. The closure
/// (ModuleCodeGen.MakeGeneric.cs) compiles only valid instantiations; an argument list it sees that the CLR would reject is listed
/// here, so the call throws the ArgumentException .NET throws ("GenericArguments[0], 'System.Int32', on 'G`1[T]' violates the constraint
/// of type 'T'.") rather than csharpc's NotSupportedException for an instantiation it didn't compile.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private LLVMValueRef _invalidGenericTypesTable;
    private readonly List<LLVMValueRef> _invalidGenericTypeEntries = [];
    private readonly List<(LLVMValueRef DefId, List<LLVMValueRef> ArgMts, int Index, string Parameter)> _invalidGenericMethods = [];
    private readonly HashSet<string> _invalidGenericKeys = new(StringComparer.Ordinal);

    /// <summary>The argument lists csrt_type_make_generic rejects: { count, { definition, arguments, count, index, parameter name }* }.</summary>
    internal LLVMValueRef InvalidGenericTypesTable()
    {
        if (_invalidGenericTypesTable.IsNull)
            _invalidGenericTypesTable = Module.AddGlobal("csharpc.invalidgenerics", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _invalidGenericTypesTable;
    }

    /// <summary>The first type parameter whose constraints the argument at its position violates (-1: none).</summary>
    private int FirstConstraintViolation(ImmutableArray<ITypeParameterSymbol> typeParameters, ImmutableArray<ITypeSymbol> arguments)
    {
        var subst = TypeSubstitution.Identity.With(typeParameters, arguments, Compilation);
        for (var i = 0; i < typeParameters.Length; i++)
        {
            if (!SatisfiesParameterBasics(typeParameters[i], arguments[i])) return i;
            foreach (var constraint in typeParameters[i].ConstraintTypes)
                if (!SatisfiesConstraintType(arguments[i], subst.Apply(constraint))) return i;
        }
        return -1;
    }

    /// <summary>MakeGenericType of <paramref name="definition"/> over <paramref name="arguments"/> violates a constraint.</summary>
    private void NoteInvalidGenericType(INamedTypeSymbol definition, ImmutableArray<ITypeSymbol> arguments)
    {
        if (_invalidGenericTypesTable.IsNull) return; // no MakeGenericType call reads it
        var typeParams = ChainTypeParameters(definition);
        if (typeParams.Length != arguments.Length) return;
        var index = FirstConstraintViolation(typeParams, arguments);
        if (index < 0 || !_invalidGenericKeys.Add("T:" + IdentityKey(definition) + "<" + string.Join(",", arguments.Select(IdentityKey)) + ">")) return;
        try
        {
            var defMt = TypeMethodTable(definition.OriginalDefinition, null!);
            var argMts = arguments.Select(a => TypeMethodTable(a, null!)).ToList();
            _invalidGenericTypeEntries.Add(Llvm.ConstStruct(defMt, ConstTable("csharpc.invalidgeneric.args", Llvm.Ptr, argMts),
                Llvm.ConstInt(Llvm.I32, argMts.Count), Llvm.ConstInt(Llvm.I32, index), CString(typeParams[index].Name)));
        }
        catch (CompileError) { }
    }

    /// <summary>MakeGenericMethod of <paramref name="definition"/> over <paramref name="arguments"/> violates a constraint.</summary>
    private void NoteInvalidGenericMethod(IMethodSymbol definition, ImmutableArray<ITypeSymbol> arguments)
    {
        var index = FirstConstraintViolation(definition.TypeParameters, arguments);
        if (index < 0 || !_invalidGenericKeys.Add("M:" + IdentityKey(definition.ContainingType) + "." + definition.Name + "`" + definition.Arity
                + "(" + string.Join(",", definition.Parameters.Select(p => IdentityKey(p.Type))) + ")<" + string.Join(",", arguments.Select(IdentityKey)) + ">"))
            return;
        try
        {
            var argMts = arguments.Select(a => MetadataMethodTable(a)).ToList();
            DeferredMethodRecordGlobal(definition);
            _invalidGenericMethods.Add((MemberIdentity(definition), argMts, index, definition.TypeParameters[index].Name));
        }
        catch (CompileError) { }
    }

    private void FinishInvalidGenericTypes()
    {
        if (_invalidGenericTypesTable.IsNull) return;
        var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.Ptr);
        Native.LLVMSetInitializer(_invalidGenericTypesTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, _invalidGenericTypeEntries.Count),
            ConstTable("csharpc.invalidgenerics.entries", entryType, _invalidGenericTypeEntries)));
    }
}
