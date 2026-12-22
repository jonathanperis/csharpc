using System.Text;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// DWARF debug info (`csharpc -g`), built with LLVM's DIBuilder (docs/13-debugging.md).
///
/// - One compile unit per program; DW_LANG_C_plus_plus (there is no DWARF code for C#), producer "csharpc".
/// - Every function lowered from C# gets a DISubprogram named like the C# member ("Program.Fib", "Circle.Area")
///   (no linkage name: debuggers would mis-demangle _CN… symbols); synthesized functions get none.
/// - Line/column locations come from each IOperation's syntax as it is lowered.
/// - Locals/parameters are described with dbg.declare on their allocas; strings, arrays and classes are
///   pointers to structs mirroring the runtime layout (tools/gdb/csharpc.py pretty-prints them).
/// </summary>
public sealed partial class DebugInfo : IDisposable
{
    private const int DwAteBoolean = 0x02, DwAteFloat = 0x04, DwAteSigned = 0x05, DwAteSignedChar = 0x06,
        DwAteUnsigned = 0x07, DwAteUnsignedChar = 0x08, DwAteUtf = 0x10;
    private const int FlagArtificial = 1 << 6, FlagPrototyped = 1 << 8, FlagObjectPointer = 1 << 10;
    private const uint DwTagStructureType = 0x13;
    private const ulong DwOpDeref = 0x06, DwOpPlusUconst = 0x23, DwOpDerefSize = 0x94, DwOpStackValue = 0x9f;
    private const int LanguageCPlusPlus = 3; // index into LLVMDWARFSourceLanguage, not the DWARF code

    private readonly ModuleCodeGen _m;
    private readonly LLVMDIBuilderRef _di;
    private readonly LLVMMetadataRef _unit;
    private readonly LLVMMetadataRef _unitFile;
    private readonly Dictionary<string, LLVMMetadataRef> _files = [];
    private readonly Dictionary<ITypeSymbol, LLVMMetadataRef> _types = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, LLVMMetadataRef> _classPointers = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, LLVMMetadataRef> _structTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _inProgress = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, LLVMMetadataRef> _named = [];
    private readonly Dictionary<(nint Scope, string Name, uint ArgNo, uint Line, nint DiType, bool IsThis, int Ordinal), (LLVMMetadataRef Scope, LLVMMetadataRef Var)> _localVars = [];
    private readonly Dictionary<string, LLVMMetadataRef> _envTypes = [];
    private readonly List<(INamedTypeSymbol Mapped, string Name, string Uid, LLVMMetadataRef Placeholder)> _deferredClasses = [];
    private readonly List<(INamedTypeSymbol Mapped, string Name, string Uid, LLVMMetadataRef Placeholder)> _deferredStructs = [];
    private readonly HashSet<string> _staticFields = [];
    private LLVMMetadataRef _emptySubroutine;
    private LLVMMetadataRef _objectStruct;
    private bool _finalizing;

    public DebugInfo(ModuleCodeGen module, string mainFile, bool optimized)
    {
        _m = module;
        _di = LLVMCreateDIBuilder(module.Module.Ref);
        _unitFile = File(Path.GetFullPath(mainFile));
        _unit = LLVMDIBuilderCreateCompileUnit(_di, LanguageCPlusPlus, _unitFile, "csharpc", (nuint)"csharpc".Length,
            optimized ? 1 : 0, "", 0, 0, "", 0, 1 /* FullDebug */, 0, 0, 0, "", 0, "", 0);
        var i32 = module.Llvm.I32;
        LLVMAddModuleFlag(module.Module.Ref, 1 /* Warning */, "Debug Info Version", 18, LLVMValueAsMetadata(module.Llvm.ConstInt(i32, 3)));
        LLVMAddModuleFlag(module.Module.Ref, 1, "Dwarf Version", 13, LLVMValueAsMetadata(module.Llvm.ConstInt(i32, 4))); // gdb ignores LLVM's DWARF 5 .debug_names
    }

    private static nuint Len(string s) => (nuint)Encoding.UTF8.GetByteCount(s);

    public LLVMMetadataRef File(string path)
    {
        if (_files.TryGetValue(path, out var f)) return f;
        var name = Path.GetFileName(path);
        var dir = Path.GetDirectoryName(path) ?? "";
        return _files[path] = LLVMDIBuilderCreateFile(_di, name, Len(name), dir, Len(dir));
    }

    public LLVMMetadataRef Location(int line, int column, LLVMMetadataRef scope) =>
        LLVMDIBuilderCreateDebugLocation(_m.Llvm.Ref, (uint)Math.Max(line, 0), (uint)Math.Max(column, 0), scope, default);

    /// <summary>Attaches a DISubprogram to a function lowered from C# (null for synthesized code).</summary>
    public FunctionDebug? BeginFunction(LLVMValueRef fn, IMethodSymbol? method)
    {
        if (method is null) return null;
        var location = method.Locations.FirstOrDefault(l => l.IsInSource);
        if (location is null) return BeginIlFunction(fn, method);
        var span = location.GetLineSpan();
        var file = File(Path.GetFullPath(span.Path));
        var line = (uint)(span.StartLinePosition.Line + 1);
        if (LLVMGetSubprogram(fn) is { IsNull: false } existing) return new FunctionDebug(this, existing, file, (int)line);
        var name = ReadableName(method);
        // No DW_AT_linkage_name: gdb would try to demangle our _CN… symbols (not Itanium) into garbage.
        var linkage = "";
        _emptySubroutine = _emptySubroutine.IsNull
            ? LLVMDIBuilderCreateSubroutineType(_di, _unitFile, [], 0, 0)
            : _emptySubroutine;
        var sp = LLVMDIBuilderCreateFunction(_di, file, name, Len(name), linkage, Len(linkage), file, line, _emptySubroutine,
            1, 1, line, FlagPrototyped, 0);
        LLVMSetSubprogram(fn, sp);
        return new FunctionDebug(this, sp, file, (int)line);
    }

    /// <summary>Artificial subprogram for compiler-generated functions (e.g. the native main shim).</summary>
    public FunctionDebug? BeginSynthetic(LLVMValueRef fn, string name, ISymbol near)
    {
        var location = near.Locations.FirstOrDefault(l => l.IsInSource);
        var file = location is null ? _unitFile : File(Path.GetFullPath(location.GetLineSpan().Path));
        _emptySubroutine = _emptySubroutine.IsNull ? LLVMDIBuilderCreateSubroutineType(_di, _unitFile, [], 0, 0) : _emptySubroutine;
        var sp = LLVMDIBuilderCreateFunction(_di, file, name, Len(name), "", 0, file, 0, _emptySubroutine, 0, 1, 0,
            FlagPrototyped | FlagArtificial, 0);
        LLVMSetSubprogram(fn, sp);
        return new FunctionDebug(this, sp, file, 0);
    }

    /// <summary>"Program.Fib", "Shapes.Circle.Area", "Program.&lt;Main&gt;$.Square" (local function).</summary>
    public static string ReadableName(IMethodSymbol method)
    {
        var name = method.MethodKind switch
        {
            MethodKind.Constructor => method.ContainingType.Name,
            MethodKind.StaticConstructor => "cctor",
            MethodKind.AnonymousFunction => "<lambda>",
            _ => method.Name,
        };
        return method.ContainingSymbol switch
        {
            IMethodSymbol outer => ReadableName(outer) + "." + name,
            INamedTypeSymbol type => type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(
                SymbolDisplayMiscellaneousOptions.UseSpecialTypes)) + "." + name,
            _ => name,
        };
    }

    // ==================================================================================
    // Variables
    // ==================================================================================

    public void DeclareVariable(FunctionDebug f, LLVMValueRef storage, string name, ITypeSymbol type, Location? location,
        uint argNo, LLVMBasicBlockRef block)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith('<')) return;
        var diType = TypeOf(type);
        if (diType.IsNull) return;
        var span = location is { IsInSource: true } ? location.GetLineSpan() : default;
        var line = location is { IsInSource: true } ? span.StartLinePosition.Line + 1 : f.Line;
        var column = location is { IsInSource: true } ? span.StartLinePosition.Character + 1 : 0;
        var lineKey = (uint)Math.Max(line, 0);
        var ordinal = f.NextVarOrdinal(name, argNo, lineKey, diType.Handle, false);
        var key = (f.Scope.Handle, name, argNo, lineKey, diType.Handle, false, ordinal);
        if (!_localVars.TryGetValue(key, out var entry))
        {
            var varScope = ordinal > 0 && argNo == 0
                ? LLVMDIBuilderCreateLexicalBlock(_di, f.Scope, f.File, lineKey, (uint)Math.Max(column, 0))
                : f.Scope;
            var variable = argNo > 0
                ? LLVMDIBuilderCreateParameterVariable(_di, varScope, name, Len(name), argNo, f.File, lineKey, diType, 1, 0)
                : LLVMDIBuilderCreateAutoVariable(_di, varScope, name, Len(name), f.File, lineKey, diType, 1, 0, 0);
            _localVars[key] = entry = (varScope, variable);
        }
        var expr = LLVMDIBuilderCreateExpression(_di, null, 0);
        LLVMDIBuilderInsertDeclareAtEnd(_di, storage, entry.Var, expr, Location(line, column, entry.Scope), block);
    }

    /// <summary>`this`: an SSA parameter (not an alloca), described with dbg.value.</summary>
    public void DeclareThis(FunctionDebug f, LLVMValueRef self, ITypeSymbol type, LLVMBasicBlockRef block)
    {
        var diType = type.IsValueType && TypeOf(type) is { IsNull: false } valueType ? Pointer(valueType) : TypeOf(type);
        if (diType.IsNull) return;
        var lineKey = (uint)Math.Max(f.Line, 0);
        var ordinal = f.NextVarOrdinal("this", 1u, lineKey, diType.Handle, true);
        var key = (f.Scope.Handle, "this", 1u, lineKey, diType.Handle, true, ordinal);
        if (!_localVars.TryGetValue(key, out var entry))
        {
            var variable = LLVMDIBuilderCreateParameterVariable(_di, f.Scope, "this", 4, 1, f.File, lineKey, diType, 1,
                FlagArtificial | FlagObjectPointer);
            _localVars[key] = entry = (f.Scope, variable);
        }
        LLVMDIBuilderInsertDbgValueAtEnd(_di, self, entry.Var, LLVMDIBuilderCreateExpression(_di, null, 0), Location(f.Line, 0, entry.Scope), block);
    }

    /// <summary>Describes a closure environment pointer and its captured variables via DWARF offset expressions (zero extra IR instructions).</summary>
    public void DeclareEnvScope(FunctionDebug f, LLVMValueRef envSlot, EnvScope scope, TypeSubstitution subst, LLVMBasicBlockRef block)
    {
        var envPtrType = EnvStructPointer(scope, subst);
        if (envPtrType.IsNull) return;
        var lineKey = (uint)Math.Max(f.Line, 0);
        var envKey = (f.Scope.Handle, "__env", 0u, lineKey, envPtrType.Handle, false, f.NextVarOrdinal("__env", 0u, lineKey, envPtrType.Handle, false));
        if (!_localVars.TryGetValue(envKey, out var envEntry))
        {
            var variable = LLVMDIBuilderCreateAutoVariable(_di, f.Scope, "__env", 5, f.File, lineKey, envPtrType, 1, FlagArtificial, 0);
            _localVars[envKey] = envEntry = (f.Scope, variable);
        }
        LLVMDIBuilderInsertDeclareAtEnd(_di, envSlot, envEntry.Var, LLVMDIBuilderCreateExpression(_di, null, 0), Location(f.Line, 0, envEntry.Scope), block);
        DeclareCapturedMembers(f, envSlot, scope, subst, block, isAlloca: true);
    }

    /// <summary>Describes a nested function's incoming closure environment parameter and visible captured variables.</summary>
    public void DeclareIncomingEnv(FunctionDebug f, LLVMValueRef envValue, EnvScope scope, TypeSubstitution subst, LLVMBasicBlockRef block)
    {
        var envPtrType = EnvStructPointer(scope, subst);
        if (envPtrType.IsNull) return;
        var lineKey = (uint)Math.Max(f.Line, 0);
        var envKey = (f.Scope.Handle, "__env", 1u, lineKey, envPtrType.Handle, false, f.NextVarOrdinal("__env", 1u, lineKey, envPtrType.Handle, false));
        if (!_localVars.TryGetValue(envKey, out var envEntry))
        {
            var variable = LLVMDIBuilderCreateParameterVariable(_di, f.Scope, "__env", 5, 1, f.File, lineKey, envPtrType, 1, FlagArtificial);
            _localVars[envKey] = envEntry = (f.Scope, variable);
        }
        LLVMDIBuilderInsertDbgValueAtEnd(_di, envValue, envEntry.Var, LLVMDIBuilderCreateExpression(_di, null, 0), Location(f.Line, 0, envEntry.Scope), block);
        DeclareCapturedMembers(f, envValue, scope, subst, block, isAlloca: false);
    }

    private void DeclareCapturedMembers(FunctionDebug f, LLVMValueRef envRef, EnvScope scope, TypeSubstitution subst, LLVMBasicBlockRef block, bool isAlloca)
    {
        var td = _m.Types.Target.DataLayout;
        var lineKey = (uint)Math.Max(f.Line, 0);
        if (isAlloca)
        {
            var envType = scope.TypeFor(subst);
            foreach (var v in scope.Vars)
            {
                if (string.IsNullOrEmpty(v.Name) || v.Name.StartsWith('<')) continue;
                if (!scope.FieldIndex.TryGetValue(v, out var fieldIdx)) continue;
                var rawType = v switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => null };
                if (rawType is null) continue;
                var symType = subst.Apply(rawType);
                var diType = TypeOf(symType);
                if (diType.IsNull) continue;
                var offset = LLVMOffsetOfElement(td, envType, fieldIdx);
                var key = (f.Scope.Handle, v.Name, 0u, lineKey, diType.Handle, false, f.NextVarOrdinal(v.Name, 0u, lineKey, diType.Handle, false));
                if (!_localVars.TryGetValue(key, out var entry))
                {
                    var variable = LLVMDIBuilderCreateAutoVariable(_di, f.Scope, v.Name, Len(v.Name), f.File, lineKey, diType, 1, 0, 0);
                    _localVars[key] = entry = (f.Scope, variable);
                }
                ulong[] ops = offset == 0 ? [DwOpDeref] : [DwOpDeref, DwOpPlusUconst, offset];
                var expr = LLVMDIBuilderCreateExpression(_di, ops, (nuint)ops.Length);
                LLVMDIBuilderInsertDeclareAtEnd(_di, envRef, entry.Var, expr, Location(f.Line, 0, entry.Scope), block);
            }
            return;
        }
        // Walk the incoming environment and its __parent chain so nested closures see outer captures by name.
        HashSet<string> declaredNames = new(StringComparer.Ordinal);
        HashSet<EnvScope> seenScopes = [];
        List<ulong> prefix = [];
        for (var cur = scope; cur is not null && seenScopes.Add(cur); cur = cur.Parent)
        {
            var envType = cur.TypeFor(subst);
            foreach (var v in cur.Vars)
            {
                if (string.IsNullOrEmpty(v.Name) || v.Name.StartsWith('<')) continue;
                if (!cur.FieldIndex.TryGetValue(v, out var fieldIdx)) continue;
                if (!declaredNames.Add(v.Name)) continue;
                var rawType = v switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => null };
                if (rawType is null) continue;
                var symType = subst.Apply(rawType);
                if (!(symType.IsReferenceType
                    || symType.TypeKind == TypeKind.Enum
                    || symType is IPointerTypeSymbol or IFunctionPointerTypeSymbol
                    || symType.SpecialType is not (SpecialType.None or SpecialType.System_Decimal)))
                    continue;
                var byteSize = _m.Types.Target.SizeOf(_m.Types.Storage(symType));
                if (byteSize is not (1 or 2 or 4 or 8) || byteSize > _m.Types.PointerSize) continue;
                var diType = TypeOf(symType);
                if (diType.IsNull) continue;
                var offset = LLVMOffsetOfElement(td, envType, fieldIdx);
                var key = (f.Scope.Handle, v.Name, 0u, lineKey, diType.Handle, false, f.NextVarOrdinal(v.Name, 0u, lineKey, diType.Handle, false));
                if (!_localVars.TryGetValue(key, out var entry))
                {
                    var variable = LLVMDIBuilderCreateAutoVariable(_di, f.Scope, v.Name, Len(v.Name), f.File, lineKey, diType, 1, 0, 0);
                    _localVars[key] = entry = (f.Scope, variable);
                }
                // End with DW_OP_stack_value so LLVM FastISel loads %env first instead of treating trailing DW_OP_deref as indirect.
                List<ulong> ops = [.. prefix];
                if (offset != 0) { ops.Add(DwOpPlusUconst); ops.Add(offset); }
                ops.Add(DwOpDerefSize);
                ops.Add(byteSize);
                ops.Add(DwOpStackValue);
                var expr = LLVMDIBuilderCreateExpression(_di, [.. ops], (nuint)ops.Count);
                LLVMDIBuilderInsertDbgValueAtEnd(_di, envRef, entry.Var, expr, Location(f.Line, 0, entry.Scope), block);
            }
            if (cur.Parent is not null)
            {
                var parentOff = LLVMOffsetOfElement(td, envType, EnvScope.ParentField);
                if (parentOff != 0) { prefix.Add(DwOpPlusUconst); prefix.Add(parentOff); }
                prefix.Add(DwOpDerefSize);
                prefix.Add(_m.Types.PointerSize);
            }
        }
    }

    private string EnvKey(EnvScope scope, TypeSubstitution subst, HashSet<EnvScope>? visiting = null)
    {
        visiting ??= [];
        var parentKey = scope.Parent is { } parent && visiting.Add(parent) ? EnvKey(parent, subst, visiting) : "none";
        var vars = string.Join(",", scope.Vars.Select(v =>
        {
            var raw = v switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => null };
            var ty = raw is null ? "?" : Mangler.Type(subst.Apply(raw));
            var idx = scope.FieldIndex.TryGetValue(v, out var fi) ? fi.ToString() : "?";
            return $"{v.Name}:{ty}@{idx}";
        }));
        var owner = scope.Owner.Symbol is { } sym ? Mangler.Method(sym) : "fn";
        return $"env:{owner}:{scope.Region.Kind}:{subst.Key}:{scope.ThisField}:{vars}:p({parentKey})";
    }

    private LLVMMetadataRef EnvStructPointer(EnvScope scope, TypeSubstitution subst)
    {
        var envType = scope.TypeFor(subst);
        var key = EnvKey(scope, subst);
        if (_envTypes.TryGetValue(key, out var cached)) return cached;
        var td = _m.Types.Target.DataLayout;
        List<LLVMMetadataRef> members =
        [
            Member(_unit, "__mt", PointerBits, LLVMOffsetOfElement(td, envType, 0) * 8, OpaqueMethodTablePointer, FlagArtificial),
            Member(_unit, "__parent", PointerBits, LLVMOffsetOfElement(td, envType, EnvScope.ParentField) * 8,
                scope.Parent is { } parent ? EnvStructPointer(parent, subst) : ObjectPointer, FlagArtificial),
        ];
        if (scope.ThisField is { } thisIdx && scope.Owner.Symbol?.ContainingType is { } ownerType)
        {
            var thisDi = ownerType.IsValueType && TypeOf(ownerType) is { IsNull: false } vt ? Pointer(vt) : TypeOf(ownerType);
            if (!thisDi.IsNull)
                members.Add(Member(_unit, "this", PointerBits, LLVMOffsetOfElement(td, envType, thisIdx) * 8, thisDi, FlagArtificial));
        }
        foreach (var v in scope.Vars)
        {
            if (string.IsNullOrEmpty(v.Name) || v.Name.StartsWith('<')) continue;
            if (!scope.FieldIndex.TryGetValue(v, out var fieldIdx)) continue;
            var rawType = v switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => null };
            if (rawType is null) continue;
            var symType = subst.Apply(rawType);
            var diType = TypeOf(symType);
            if (diType.IsNull) continue;
            members.Add(Member(_unit, v.Name, _m.Types.Target.SizeOf(_m.Types.Storage(symType)) * 8,
                LLVMOffsetOfElement(td, envType, fieldIdx) * 8, diType));
        }
        var name = $"<closure_env_{_envTypes.Count}>";
        return _envTypes[key] = Pointer(Struct(name, _m.Types.Target.SizeOf(envType) * 8, [.. members], key));
    }

    /// <summary>Attaches a DIGlobalVariableExpression to a static field global (source types only, excluding ThreadStatic).</summary>
    public void DeclareStaticField(LLVMValueRef global, IFieldSymbol field)
    {
        if (field.ContainingType.IsAnonymousType) return;
        var location = field.Locations.FirstOrDefault(l => l.IsInSource);
        if (location is null) return;
        var diType = TypeOf(field.Type);
        if (diType.IsNull) return;
        var displayName = field.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes)) + "." + FieldName(field);
        var linkage = Mangler.StaticField(field);
        if (!_staticFields.Add(linkage)) return;
        var span = location.GetLineSpan();
        var file = File(Path.GetFullPath(span.Path));
        var line = (uint)(span.StartLinePosition.Line + 1);
        var expr = LLVMDIBuilderCreateExpression(_di, null, 0);
        var gv = LLVMDIBuilderCreateGlobalVariableExpression(_di, _unit, displayName, Len(displayName),
            linkage, Len(linkage), file, line, diType, 1, expr, default, 0);
        var dbgKind = LLVMGetMDKindIDInContext(_m.Llvm.Ref, "dbg", 3);
        LLVMGlobalSetMetadata(global, dbgKind, gv);
    }

    // ==================================================================================
    // Types
    // ==================================================================================

    private ulong PointerBits => _m.Types.PointerSize * 8;

    private LLVMMetadataRef Basic(string name, ulong bits, int encoding)
    {
        var key = "basic:" + name;
        if (_named.TryGetValue(key, out var t)) return t;
        return _named[key] = LLVMDIBuilderCreateBasicType(_di, name, Len(name), bits, (uint)encoding, 0);
    }

    private LLVMMetadataRef Pointer(LLVMMetadataRef pointee, string name = "") =>
        LLVMDIBuilderCreatePointerType(_di, pointee, PointerBits, 0, 0, name, Len(name));

    private LLVMMetadataRef Member(LLVMMetadataRef scope, string name, ulong bits, ulong offsetBits, LLVMMetadataRef type, int flags = 0) =>
        LLVMDIBuilderCreateMemberType(_di, scope, name, Len(name), _unitFile, 0, bits, 0, offsetBits, flags, type);

    private LLVMMetadataRef Struct(string name, ulong bits, LLVMMetadataRef[] members, string? uniqueId = null) =>
        LLVMDIBuilderCreateStructType(_di, _unit, name, Len(name), _unitFile, 0, bits, 0, 0, default, members, (uint)members.Length,
            0, default, uniqueId ?? name, Len(uniqueId ?? name));

    private LLVMMetadataRef OpaqueMethodTablePointer => _named.TryGetValue("mtptr", out var t)
        ? t
        : _named["mtptr"] = Pointer(Struct("csrt_MethodTable", 0, []));

    /// <summary>A pointer to System.Object: { __mt }.</summary>
    private LLVMMetadataRef ObjectStruct => !_objectStruct.IsNull
        ? _objectStruct
        : _objectStruct = Struct("System.Object", PointerBits, [Member(_unit, "__mt", PointerBits, 0, OpaqueMethodTablePointer, FlagArtificial)]);

    private LLVMMetadataRef ObjectPointer => _named.TryGetValue("object*", out var t)
        ? t
        : _named["object*"] = Pointer(ObjectStruct);

    public LLVMMetadataRef TypeOf(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { IsTupleType: true } tuple && !TypeSubstitution.IsOpen(tuple))
            return TupleStruct(tuple);
        if (_types.TryGetValue(type, out var cached)) return cached;
        if (TryBuildSpecial(type, out var special))
            return _types[type] = special;
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class } cls && !cls.IsAnonymousType && !TypeSubstitution.IsOpen(cls)
            && _m.IsUserType(_m.CoreLib.TryMap(cls) ?? cls))
            return ClassPointer(cls);
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Struct } st && !TypeSubstitution.IsOpen(st)
            && !TypeMapper.IsNullable(st) && !TypeMapper.IsSpan(st) && !TypeMapper.IsSystemStruct(st, "ValueTuple`1")
            && _m.IsUserType(_m.CoreLib.TryMap(st) ?? st))
            return StructValue(st);
        if (!_inProgress.Add(type)) return default;
        try
        {
            var result = Build(type);
            _types[type] = result;
            return result;
        }
        finally
        {
            _inProgress.Remove(type);
        }
    }

    private bool TryBuildSpecial(ITypeSymbol type, out LLVMMetadataRef result)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: result = Basic("bool", 8, DwAteBoolean); return true;
            case SpecialType.System_Char: result = Basic("char", 16, DwAteUtf); return true;
            case SpecialType.System_SByte: result = Basic("sbyte", 8, DwAteSignedChar); return true;
            case SpecialType.System_Byte: result = Basic("byte", 8, DwAteUnsignedChar); return true;
            case SpecialType.System_Int16: result = Basic("short", 16, DwAteSigned); return true;
            case SpecialType.System_UInt16: result = Basic("ushort", 16, DwAteUnsigned); return true;
            case SpecialType.System_Int32: result = Basic("int", 32, DwAteSigned); return true;
            case SpecialType.System_UInt32: result = Basic("uint", 32, DwAteUnsigned); return true;
            case SpecialType.System_Int64: result = Basic("long", 64, DwAteSigned); return true;
            case SpecialType.System_UInt64: result = Basic("ulong", 64, DwAteUnsigned); return true;
            case SpecialType.System_IntPtr: result = Basic("nint", PointerBits, DwAteSigned); return true;
            case SpecialType.System_UIntPtr: result = Basic("nuint", PointerBits, DwAteUnsigned); return true;
            case SpecialType.System_Single: result = Basic("float", 32, DwAteFloat); return true;
            case SpecialType.System_Double: result = Basic("double", 64, DwAteFloat); return true;
            case SpecialType.System_Decimal: result = DecimalStruct(); return true;
            case SpecialType.System_String: result = StringPointer(); return true;
            case SpecialType.System_Object: result = ObjectPointer; return true;
            default: result = default; return false;
        }
    }

    private LLVMMetadataRef Build(ITypeSymbol type)
    {
        switch (type)
        {
            case INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } enumType:
                return EnumType(enumType, underlying);
            case INamedTypeSymbol nullable when TypeMapper.IsNullable(nullable) && !TypeSubstitution.IsOpen(nullable):
                return NullableStruct(nullable);
            case INamedTypeSymbol span when TypeMapper.IsSpan(span) && !TypeSubstitution.IsOpen(span):
                return SpanStruct(span);
            case INamedTypeSymbol tuple when tuple.IsTupleType && !TypeSubstitution.IsOpen(tuple):
                return TupleStruct(tuple);
            case INamedTypeSymbol vt1 when TypeMapper.IsSystemStruct(vt1, "ValueTuple`1") && !TypeSubstitution.IsOpen(vt1):
                return SingleTupleStruct(vt1);
            case IArrayTypeSymbol { Rank: 1 } array:
                return ArrayPointer(array);
            case IPointerTypeSymbol pointer:
                return TypeOf(pointer.PointedAtType) is { IsNull: false } pointee ? Pointer(pointee) : Pointer(Basic("void", 8, DwAteUnsigned));
            case { IsReferenceType: true }:
                return ObjectPointer;
            default:
                return default;
        }
    }

    private LLVMMetadataRef EnumType(INamedTypeSymbol enumType, INamedTypeSymbol underlying)
    {
        var underlyingDi = TypeOf(underlying);
        var isUnsigned = underlying.SpecialType is SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64;
        var bits = _m.Types.Target.SizeOf(_m.Types.Storage(underlying)) * 8;
        List<LLVMMetadataRef> enumerators = [];
        foreach (var field in enumType.GetMembers().OfType<IFieldSymbol>().Where(f => f is { IsConst: true, HasConstantValue: true, ConstantValue: not null }))
        {
            var value = isUnsigned ? unchecked((long)Convert.ToUInt64(field.ConstantValue)) : Convert.ToInt64(field.ConstantValue);
            enumerators.Add(LLVMDIBuilderCreateEnumerator(_di, field.Name, Len(field.Name), value, isUnsigned ? 1 : 0));
        }
        var loc = enumType.Locations.FirstOrDefault(l => l.IsInSource);
        var file = loc is null ? _unitFile : File(Path.GetFullPath(loc.GetLineSpan().Path));
        var line = loc is null ? 0u : (uint)(loc.GetLineSpan().StartLinePosition.Line + 1);
        var name = enumType.ToDisplayString();
        return LLVMDIBuilderCreateEnumerationType(_di, _unit, name, Len(name), file, line, bits, 0,
            [.. enumerators], (uint)enumerators.Count, underlyingDi);
    }

    private LLVMMetadataRef DecimalStruct()
    {
        if (_named.TryGetValue("decimal", out var t)) return t;
        var llvmType = _m.Types.Value(_m.Compilation.GetSpecialType(SpecialType.System_Decimal));
        var td = _m.Types.Target.DataLayout;
        return _named["decimal"] = Struct("System.Decimal", _m.Types.Target.SizeOf(llvmType) * 8,
        [
            Member(_unit, "_flags", 32, LLVMOffsetOfElement(td, llvmType, 0) * 8, Basic("int", 32, DwAteSigned)),
            Member(_unit, "_hi", 32, LLVMOffsetOfElement(td, llvmType, 1) * 8, Basic("uint", 32, DwAteUnsigned)),
            Member(_unit, "_lo", 64, LLVMOffsetOfElement(td, llvmType, 2) * 8, Basic("ulong", 64, DwAteUnsigned)),
        ]);
    }

    private LLVMMetadataRef NullableStruct(INamedTypeSymbol nullable)
    {
        var llvmType = _m.Types.Value(nullable);
        var td = _m.Types.Target.DataLayout;
        var underlyingType = TypeMapper.NullableUnderlying(nullable);
        var valueDi = TypeOf(underlyingType);
        List<LLVMMetadataRef> members = [Member(_unit, "HasValue", 8, LLVMOffsetOfElement(td, llvmType, 0) * 8, Basic("bool", 8, DwAteBoolean))];
        if (!valueDi.IsNull)
            members.Add(Member(_unit, "Value", _m.Types.Target.SizeOf(_m.Types.Storage(underlyingType)) * 8, LLVMOffsetOfElement(td, llvmType, 1) * 8, valueDi));
        return Struct(nullable.ToDisplayString(), _m.Types.Target.SizeOf(llvmType) * 8, [.. members], Mangler.Type(nullable));
    }

    private LLVMMetadataRef SpanStruct(INamedTypeSymbol span)
    {
        var llvmType = _m.Types.Value(span);
        var td = _m.Types.Target.DataLayout;
        var elemDi = TypeOf(span.TypeArguments[0]);
        var ptrDi = Pointer(elemDi.IsNull ? Basic("byte", 8, DwAteUnsignedChar) : elemDi);
        return Struct(span.ToDisplayString(), _m.Types.Target.SizeOf(llvmType) * 8,
        [
            Member(_unit, "_pointer", PointerBits, LLVMOffsetOfElement(td, llvmType, 0) * 8, ptrDi),
            Member(_unit, "_length", 32, LLVMOffsetOfElement(td, llvmType, 1) * 8, Basic("int", 32, DwAteSigned)),
        ], Mangler.Type(span));
    }

    private LLVMMetadataRef TupleStruct(INamedTypeSymbol tuple)
    {
        var uid = Mangler.Type(tuple) + ":" + string.Join(",", tuple.TupleElements.Select(e => e.Name));
        var key = "tuple:" + uid;
        if (_named.TryGetValue(key, out var cached)) return cached;
        var shape = _m.Types.TupleLayout(tuple);
        List<LLVMMetadataRef> members = [];
        for (var i = 0; i < tuple.TupleElements.Length; i++)
        {
            var elem = tuple.TupleElements[i];
            var elemDi = TypeOf(elem.Type);
            if (elemDi.IsNull) continue;
            var offsetBits = shape.Offsets[shape.Slots[i]] * 8;
            var sizeBits = _m.Types.Target.SizeOf(_m.Types.Storage(elem.Type)) * 8;
            var fieldName = !string.IsNullOrEmpty(elem.Name) ? elem.Name : $"Item{i + 1}";
            members.Add(Member(_unit, fieldName, sizeBits, offsetBits, elemDi));
        }
        return _named[key] = Struct(tuple.ToDisplayString(), shape.Size * 8, [.. members], uid);
    }

    private LLVMMetadataRef SingleTupleStruct(INamedTypeSymbol tuple)
    {
        var shape = _m.Types.TupleLayout([tuple.TypeArguments[0]]);
        var elemDi = TypeOf(tuple.TypeArguments[0]);
        LLVMMetadataRef[] members = elemDi.IsNull ? [] :
            [Member(_unit, "Item1", _m.Types.Target.SizeOf(_m.Types.Storage(tuple.TypeArguments[0])) * 8, shape.Offsets[shape.Slots[0]] * 8, elemDi)];
        return Struct(tuple.ToDisplayString(), shape.Size * 8, members, Mangler.Type(tuple));
    }

    // System.String: { __mt, int Length, char chars[Length] }
    private LLVMMetadataRef StringPointer()
    {
        if (_named.TryGetValue("string*", out var t)) return t;
        var charType = Basic("char", 16, DwAteUtf);
        var chars = LLVMDIBuilderCreateArrayType(_di, 0, 16, charType, [LLVMDIBuilderGetOrCreateSubrange(_di, 0, 0)], 1);
        var header = _m.Types.StringHeader;
        var td = _m.Types.Target.DataLayout;
        var s = Struct("System.String", _m.Types.Target.SizeOf(header) * 8,
        [
            Member(_unit, "__mt", PointerBits, 0, OpaqueMethodTablePointer, FlagArtificial),
            Member(_unit, "Length", 32, LLVMOffsetOfElement(td, header, 1) * 8, Basic("int", 32, DwAteSigned)),
            Member(_unit, "chars", 0, LLVMOffsetOfElement(td, header, 2) * 8, chars),
        ]);
        return _named["string*"] = Pointer(s, "string");
    }

    // T[]: { __mt, long Length, T data[Length] }
    private LLVMMetadataRef ArrayPointer(IArrayTypeSymbol array)
    {
        var element = TypeOf(array.ElementType);
        if (element.IsNull) element = Basic("byte", 8, DwAteUnsignedChar);
        var storage = _m.Types.Storage(array.ElementType);
        var header = _m.Types.ArrayHeader(storage);
        var td = _m.Types.Target.DataLayout;
        var data = LLVMDIBuilderCreateArrayType(_di, 0, 0, element, [LLVMDIBuilderGetOrCreateSubrange(_di, 0, 0)], 1);
        var name = array.ToDisplayString();
        var s = Struct(name, _m.Types.Target.SizeOf(header) * 8,
        [
            Member(_unit, "__mt", PointerBits, 0, OpaqueMethodTablePointer, FlagArtificial),
            Member(_unit, "Length", 64, LLVMOffsetOfElement(td, header, 1) * 8, Basic("long", 64, DwAteSigned)),
            Member(_unit, "data", 0, LLVMOffsetOfElement(td, header, 2) * 8, data),
        ], Mangler.Type(array));
        return Pointer(s);
    }

    // class C: pointer to { __mt, fields... } (inherited fields first, as laid out by ClassLayout).
    // Uses read-only layout lookup and defers unseen layouts to Finish() so -g never alters codegen or reflection roots.
    private LLVMMetadataRef ClassPointer(INamedTypeSymbol cls)
    {
        var mapped = TypeSubstitution.EraseTupleNames(_m.CoreLib.TryMap(cls) ?? cls, _m.Compilation);
        if (_classPointers.TryGetValue(mapped, out var existing)) return existing;
        var layout = _m.TryExistingLayout(mapped);
        if (layout is null && _finalizing) return _classPointers[mapped] = ObjectPointer;
        var name = cls.ToDisplayString();
        var uid = Mangler.Type(mapped);
        // Classes can refer to themselves (Node.Next): describe through a replaceable placeholder.
        var placeholder = LLVMDIBuilderCreateReplaceableCompositeType(_di, DwTagStructureType, name, Len(name), _unit, _unitFile, 0, 0,
            layout is null ? PointerBits : _m.Types.Target.SizeOf(layout.InstanceType) * 8, 0, 0, uid, Len(uid));
        var pointer = Pointer(placeholder);
        _classPointers[mapped] = pointer;
        if (layout is null)
        {
            _deferredClasses.Add((mapped, name, uid, placeholder));
            return pointer;
        }
        var real = BuildClassStruct(layout, name, uid);
        if (placeholder.Handle != real.Handle)
            LLVMMetadataReplaceAllUsesWith(placeholder, real);
        pointer = Pointer(real);
        return _classPointers[mapped] = pointer;
    }

    private LLVMMetadataRef BuildClassStruct(ClassLayout layout, string name, string uid)
    {
        var td = _m.Types.Target.DataLayout;
        List<LLVMMetadataRef> members = [Member(_unit, "__mt", PointerBits, 0, OpaqueMethodTablePointer, FlagArtificial)];
        foreach (var field in layout.Fields)
        {
            if (!layout.FieldIndex.TryGetValue(field, out var index)) continue;
            var fieldType = TypeOf(field.Type);
            if (fieldType.IsNull) continue;
            var storage = _m.Types.Storage(field.Type);
            members.Add(Member(_unit, FieldName(field), _m.Types.Target.SizeOf(storage) * 8, LLVMOffsetOfElement(td, layout.InstanceType, index) * 8, fieldType));
        }
        return Struct(name, _m.Types.Target.SizeOf(layout.InstanceType) * 8, [.. members], uid);
    }

    // struct S: by value { fields... }
    private LLVMMetadataRef StructValue(INamedTypeSymbol st)
    {
        var mapped = TypeSubstitution.EraseTupleNames(_m.CoreLib.TryMap(st) ?? st, _m.Compilation);
        if (_structTypes.TryGetValue(mapped, out var existing)) return existing;
        var name = st.ToDisplayString();
        var uid = Mangler.Type(mapped);
        var layout = _m.TryExistingStructLayout(mapped);
        if (layout is null && _finalizing) return default;
        var placeholder = LLVMDIBuilderCreateReplaceableCompositeType(_di, DwTagStructureType, name, Len(name), _unit, _unitFile, 0, 0,
            layout is null ? 0 : _m.Types.Target.SizeOf(layout.LlvmType) * 8, 0, 0, uid, Len(uid));
        _structTypes[mapped] = placeholder;
        if (layout is null)
        {
            _deferredStructs.Add((mapped, name, uid, placeholder));
            return placeholder;
        }
        var real = BuildStructType(layout, mapped, name, uid);
        if (placeholder.Handle != real.Handle)
            LLVMMetadataReplaceAllUsesWith(placeholder, real);
        return _structTypes[mapped] = real;
    }

    private LLVMMetadataRef BuildStructType(StructLayout layout, INamedTypeSymbol mapped, string name, string uid)
    {
        var td = _m.Types.Target.DataLayout;
        List<LLVMMetadataRef> members = [];
        foreach (var field in mapped.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst))
        {
            if (!layout.FieldIndex.TryGetValue(field, out var index)) continue;
            var fieldType = TypeOf(field.Type);
            if (fieldType.IsNull) continue;
            members.Add(Member(_unit, FieldName(field), _m.Types.Target.SizeOf(_m.Types.Storage(field.Type)) * 8,
                LLVMOffsetOfElement(td, layout.LlvmType, index) * 8, fieldType));
        }
        return Struct(name, _m.Types.Target.SizeOf(layout.LlvmType) * 8, [.. members], uid);
    }

    /// <summary>Auto-property backing fields are shown under the property's name.</summary>
    private static string FieldName(IFieldSymbol field) =>
        field.AssociatedSymbol is IPropertySymbol p ? p.Name
        : field.Name.StartsWith('<') && field.Name.EndsWith(">P") ? field.Name[1..^2] // captured primary-ctor parameter
        : field.Name;

    public void Finish()
    {
        _finalizing = true;
        for (var i = 0; i < _deferredClasses.Count; i++)
        {
            var (mapped, name, uid, placeholder) = _deferredClasses[i];
            var real = _m.TryExistingLayout(mapped) is { } layout
                ? BuildClassStruct(layout, name, uid)
                : Struct(name, PointerBits, [Member(_unit, "__mt", PointerBits, 0, OpaqueMethodTablePointer, FlagArtificial)], uid);
            if (placeholder.Handle != real.Handle)
                LLVMMetadataReplaceAllUsesWith(placeholder, real);
            var canonical = Pointer(real);
            _classPointers[mapped] = canonical;
        }
        _deferredClasses.Clear();
        for (var i = 0; i < _deferredStructs.Count; i++)
        {
            var (mapped, name, uid, placeholder) = _deferredStructs[i];
            var real = _m.TryExistingStructLayout(mapped) is { } layout
                ? BuildStructType(layout, mapped, name, uid)
                : Struct(name, 0, [], uid);
            if (placeholder.Handle != real.Handle)
                LLVMMetadataReplaceAllUsesWith(placeholder, real);
            _structTypes[mapped] = real;
        }
        _deferredStructs.Clear();
        LLVMDIBuilderFinalize(_di);
    }

    public void Dispose()
    {
        DisposePdbs();
        LLVMDisposeDIBuilder(_di);
    }
}

/// <summary>Debug state of one function being lowered.</summary>
public sealed class FunctionDebug(DebugInfo owner, LLVMMetadataRef scope, LLVMMetadataRef file, int line)
{
    /// <summary>For a function lowered from IL: its sequence points and local names from the assembly's PDB.</summary>
    internal IlMethodLines? Il { get; init; }
    private readonly Dictionary<string, LLVMMetadataRef> _documentScopes = [];
    private readonly Dictionary<(string Name, uint ArgNo, uint Line, nint DiType, bool IsThis), int> _varOrdinals = [];

    /// <summary>
    /// Per-lowering occurrence index so distinct locals sharing a name/type/line in one function get distinct
    /// DILocalVariables, while a GatedBranches re-lowering (with a fresh FunctionDebug on the same DISubprogram)
    /// reuses them 1-to-1.
    /// </summary>
    internal int NextVarOrdinal(string name, uint argNo, uint line, nint diType, bool isThis)
    {
        var key = (name, argNo, line, diType, isThis);
        _varOrdinals.TryGetValue(key, out var ordinal);
        _varOrdinals[key] = ordinal + 1;
        return ordinal;
    }

    /// <summary>-g, IL front-end: the instruction at <paramref name="ilOffset"/> gets the line of the sequence point covering it (line 0 for hidden ones).</summary>
    internal void SetIlLocation(IrBuilder builder, int ilOffset)
    {
        var point = Il!.Find(ilOffset);
        var scope = Scope;
        if (point.Document is { } document && !string.Equals(document, Il.Document, StringComparison.Ordinal))
        {
            // #line directives: code of another file inside the method.
            if (!_documentScopes.TryGetValue(document, out scope))
                _documentScopes[document] = scope = Owner.DocumentScope(Scope, document);
        }
        LLVMSetCurrentDebugLocation2(builder.Ref, Owner.Location(point.Line, point.Column, scope));
    }

    public DebugInfo Owner { get; } = owner;
    public LLVMMetadataRef Scope { get; } = scope;
    public LLVMMetadataRef File { get; } = file;
    public int Line { get; } = line;

    public void SetLocation(IrBuilder builder, int line, int column) =>
        LLVMSetCurrentDebugLocation2(builder.Ref, Owner.Location(line, column, Scope));
}
