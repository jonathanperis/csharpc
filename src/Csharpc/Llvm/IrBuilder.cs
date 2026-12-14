using static Csharpc.Llvm.Native;

namespace Csharpc.Llvm;

/// <summary>Thin wrapper over LLVMBuilderRef. Mirrors llvm::IRBuilder naming.</summary>
public sealed class IrBuilder(LlvmContext context) : IDisposable
{
    public LLVMBuilderRef Ref { get; } = LLVMCreateBuilderInContext(context.Ref);
    public LlvmContext Context { get; } = context;

    public LLVMBasicBlockRef InsertBlock => LLVMGetInsertBlock(Ref);

    public unsafe LLVMBasicBlockRef AppendBlock(LLVMValueRef fn, string name)
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMAppendBasicBlockInContextPtr(Context.Ref, fn, empty); }
        return LLVMAppendBasicBlockInContext(Context.Ref, fn, name);
    }

    public void PositionAtEnd(LLVMBasicBlockRef block) => LLVMPositionBuilderAtEnd(Ref, block);
    public void PositionBefore(LLVMValueRef instruction) => LLVMPositionBuilderBefore(Ref, instruction);

    /// <summary>Positions at the start of a block (before its first instruction, if any).</summary>
    public void PositionAtStart(LLVMBasicBlockRef block)
    {
        var first = LLVMGetFirstInstruction(block);
        if (first.IsNull) LLVMPositionBuilderAtEnd(Ref, block);
        else LLVMPositionBuilderBefore(Ref, first);
    }

    // Control flow
    public LLVMValueRef Ret(LLVMValueRef value)
    {
        // A function returning an x87-free carrier (LlvmContext.ReturnCarrier, #619) returns its value through it.
        if (Context.HasCarriedReturnTypes)
        {
            var returnType = LLVMGetReturnType(LLVMGlobalGetValueType(LLVMGetBasicBlockParent(InsertBlock)));
            if (Context.TryGetCarried(returnType, out _) && value.Type.Handle != returnType.Handle) value = Recast(value, returnType);
        }
        return LLVMBuildRet(Ref, value);
    }

    /// <summary>
    /// <paramref name="value"/> as <paramref name="type"/>, a type of the same layout whose float and double members are integers of
    /// their width or the other way round (an x87-free return carrier): member by member, each scalar bitcast, so every bit survives.
    /// </summary>
    public LLVMValueRef Recast(LLVMValueRef value, LLVMTypeRef type)
    {
        var from = value.Type;
        if (from.Handle == type.Handle) return value;
        // ReturnCarrier wraps an Array return type (e.g. [4 x float]) in a 1-field named struct { [4 x i32] }
        // because LLVM has no named array types. Unwrap/wrap that single field when crossing Array <-> Struct.
        if (from.Kind == LLVMTypeKind.Array && type.Kind == LLVMTypeKind.Struct && LLVMCountStructElementTypes(type) == 1)
            return LLVMBuildInsertValue(Ref, LLVMConstNull(type), Recast(value, LLVMStructGetTypeAtIndex(type, 0)), 0, "");
        if (from.Kind == LLVMTypeKind.Struct && type.Kind == LLVMTypeKind.Array && LLVMCountStructElementTypes(from) == 1)
            return Recast(LLVMBuildExtractValue(Ref, value, 0, ""), type);
        switch (type.Kind)
        {
            case LLVMTypeKind.Struct:
            {
                var result = LLVMConstNull(type);
                for (uint i = 0, n = LLVMCountStructElementTypes(type); i < n; i++)
                    result = LLVMBuildInsertValue(Ref, result, Recast(LLVMBuildExtractValue(Ref, value, i, ""), LLVMStructGetTypeAtIndex(type, i)), i, "");
                return result;
            }
            case LLVMTypeKind.Array:
            {
                var result = LLVMConstNull(type);
                var element = LLVMGetElementType(type);
                for (uint i = 0, n = (uint)LLVMGetArrayLength2(type); i < n; i++)
                    result = LLVMBuildInsertValue(Ref, result, Recast(LLVMBuildExtractValue(Ref, value, i, ""), element), i, "");
                return result;
            }
            default:
                return Cast(LLVMOpcode.BitCast, value, type);
        }
    }
    public LLVMValueRef RetVoid() => LLVMBuildRetVoid(Ref);
    public LLVMValueRef Br(LLVMBasicBlockRef dest) => LLVMBuildBr(Ref, dest);
    public LLVMValueRef CondBr(LLVMValueRef cond, LLVMBasicBlockRef then, LLVMBasicBlockRef @else) =>
        LLVMBuildCondBr(Ref, cond, then, @else);
    public LLVMValueRef Unreachable() => LLVMBuildUnreachable(Ref);

    public LLVMValueRef Switch(LLVMValueRef value, LLVMBasicBlockRef @default, IReadOnlyList<(LLVMValueRef Value, LLVMBasicBlockRef Dest)> cases)
    {
        var sw = LLVMBuildSwitch(Ref, value, @default, (uint)cases.Count);
        foreach (var (v, dest) in cases) LLVMAddCase(sw, v, dest);
        return sw;
    }

    // Arithmetic
    public unsafe LLVMValueRef BinOp(LLVMOpcode op, LLVMValueRef lhs, LLVMValueRef rhs, string name = "")
    {
        if (op is LLVMOpcode.FAdd or LLVMOpcode.FSub or LLVMOpcode.FMul or LLVMOpcode.FDiv
            && Csharpc.CodeGen.NanFolding.LiteralIdentity(op, lhs, rhs) is var (identity, negate) && !identity.IsNull)
            return negate ? FNeg(identity) : identity;
        LLVMValueRef result;
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) result = LLVMBuildBinOpPtr(Ref, op, lhs, rhs, empty); }
        else result = LLVMBuildBinOp(Ref, op, lhs, rhs, name);
        // Two constant operands: LLVM folded it, with its own NaN rules rather than the target's (#538).
        if (op is LLVMOpcode.FAdd or LLVMOpcode.FSub or LLVMOpcode.FMul or LLVMOpcode.FDiv or LLVMOpcode.FRem)
        {
            if (LLVMIsAInstruction(result).IsNull) return Csharpc.CodeGen.NanFolding.FixFolded(result, op == LLVMOpcode.FRem, lhs, rhs);
            Context.NoteNanGuardCandidate(LLVMGetBasicBlockParent(InsertBlock));
        }
        return result;
    }
    public unsafe LLVMValueRef Neg(LLVMValueRef v) { fixed (byte* empty = "\0"u8) return LLVMBuildNegPtr(Ref, v, empty); }
    public unsafe LLVMValueRef FNeg(LLVMValueRef v) { fixed (byte* empty = "\0"u8) return LLVMBuildFNegPtr(Ref, v, empty); }
    public unsafe LLVMValueRef Not(LLVMValueRef v) { fixed (byte* empty = "\0"u8) return LLVMBuildNotPtr(Ref, v, empty); }
    public unsafe LLVMValueRef ICmp(LLVMIntPredicate op, LLVMValueRef lhs, LLVMValueRef rhs, string name = "")
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildICmpPtr(Ref, op, lhs, rhs, empty); }
        return LLVMBuildICmp(Ref, op, lhs, rhs, name);
    }
    public unsafe LLVMValueRef FCmp(LLVMRealPredicate op, LLVMValueRef lhs, LLVMValueRef rhs, string name = "")
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildFCmpPtr(Ref, op, lhs, rhs, empty); }
        return LLVMBuildFCmp(Ref, op, lhs, rhs, name);
    }
    // A float the builder folds from constant bits is held as .NET holds a float constant: a signaling NaN quieted (#551).
    public unsafe LLVMValueRef Cast(LLVMOpcode op, LLVMValueRef value, LLVMTypeRef dest)
    {
        LLVMValueRef cast;
        fixed (byte* empty = "\0"u8) cast = LLVMBuildCastPtr(Ref, op, value, dest, empty);
        if (op == LLVMOpcode.BitCast && dest.Handle == Context.F32.Handle && value.Type.Kind == LLVMTypeKind.Integer)
        {
            if (LLVMIsAInstruction(cast).IsNull) return Csharpc.CodeGen.NanFolding.QuietScalarFloat(cast);
            Context.NoteNanGuardCandidate(LLVMGetBasicBlockParent(InsertBlock));
        }
        return cast;
    }
    public unsafe LLVMValueRef Select(LLVMValueRef cond, LLVMValueRef then, LLVMValueRef @else)
    {
        fixed (byte* empty = "\0"u8) return LLVMBuildSelectPtr(Ref, cond, then, @else, empty);
    }

    // Vectors
    public unsafe LLVMValueRef ExtractElement(LLVMValueRef vector, LLVMValueRef index)
    {
        LLVMValueRef elem;
        fixed (byte* empty = "\0"u8) elem = LLVMBuildExtractElementPtr(Ref, vector, index, empty);
        if (elem.Type.Handle == Context.F32.Handle)
        {
            if (LLVMIsAInstruction(elem).IsNull) return Csharpc.CodeGen.NanFolding.QuietScalarFloat(elem);
            Context.NoteNanGuardCandidate(LLVMGetBasicBlockParent(InsertBlock));
        }
        return elem;
    }
    public unsafe LLVMValueRef InsertElement(LLVMValueRef vector, LLVMValueRef element, LLVMValueRef index)
    {
        fixed (byte* empty = "\0"u8) return LLVMBuildInsertElementPtr(Ref, vector, element, index, empty);
    }
    public unsafe LLVMValueRef ShuffleVector(LLVMValueRef v1, LLVMValueRef v2, LLVMValueRef mask)
    {
        fixed (byte* empty = "\0"u8) return LLVMBuildShuffleVectorPtr(Ref, v1, v2, mask, empty);
    }

    // Aggregates (structs, Nullable<T>, ValueTuple)
    public unsafe LLVMValueRef ExtractValue(LLVMValueRef aggregate, uint index, string name = "")
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildExtractValuePtr(Ref, aggregate, index, empty); }
        return LLVMBuildExtractValue(Ref, aggregate, index, name);
    }
    public unsafe LLVMValueRef InsertValue(LLVMValueRef aggregate, LLVMValueRef element, uint index, string name = "")
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildInsertValuePtr(Ref, aggregate, element, index, empty); }
        return LLVMBuildInsertValue(Ref, aggregate, element, index, name);
    }

    // Memory
    public unsafe LLVMValueRef Alloca(LLVMTypeRef type, string? name = "")
    {
        if (Context.DiscardValueNames || string.IsNullOrEmpty(name)) { fixed (byte* empty = "\0"u8) return LLVMBuildAllocaPtr(Ref, type, empty); }
        return LLVMBuildAlloca(Ref, type, name); // synthesized locals (e.g. lock's lockTaken) have null names
    }

    public unsafe LLVMValueRef Load(LLVMTypeRef type, LLVMValueRef ptr, string name = "")
    {
        LLVMValueRef load;
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) load = LLVMBuildLoad2Ptr(Ref, type, ptr, empty); }
        else load = LLVMBuildLoad2(Ref, type, ptr, name);
        if (type.Handle == Context.F32.Handle) Context.NoteFloatLoad(LLVMGetBasicBlockParent(InsertBlock));
        var align = Context.SpecialAlignment(type);
        if (align != 0) LLVMSetAlignment(load, align);
        return load;
    }

    // --gc-nursery write barriers are added over the finished module (ModuleCodeGen.WriteBarriers.cs).
    public LLVMValueRef Store(LLVMValueRef value, LLVMValueRef ptr)
    {
        var store = LLVMBuildStore(Ref, value, ptr);
        var align = Context.SpecialAlignment(value.Type);
        if (align != 0) LLVMSetAlignment(store, align);
        return store;
    }
    public unsafe LLVMValueRef StructGep(LLVMTypeRef type, LLVMValueRef ptr, uint index, string name = "")
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildStructGEP2Ptr(Ref, type, ptr, index, empty); }
        return LLVMBuildStructGEP2(Ref, type, ptr, index, name);
    }
    public unsafe LLVMValueRef InBoundsGep(LLVMTypeRef type, LLVMValueRef ptr, ReadOnlySpan<LLVMValueRef> indices, string name = "")
    {
        fixed (LLVMValueRef* p = indices)
        {
            if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildInBoundsGEP2Ptr(Ref, type, ptr, p, (uint)indices.Length, empty); }
            var utf8 = System.Text.Encoding.UTF8.GetByteCount(name);
            Span<byte> buf = utf8 < 128 ? stackalloc byte[utf8 + 1] : new byte[utf8 + 1];
            System.Text.Encoding.UTF8.GetBytes(name, buf);
            buf[utf8] = 0;
            fixed (byte* np = buf) return LLVMBuildInBoundsGEP2Ptr(Ref, type, ptr, p, (uint)indices.Length, np);
        }
    }

    /// <summary>A GEP without `inbounds`: byref arithmetic that may leave the object (Unsafe.Add on a null ref, pointer bounds).</summary>
    public unsafe LLVMValueRef Gep(LLVMTypeRef type, LLVMValueRef ptr, ReadOnlySpan<LLVMValueRef> indices, string name = "")
    {
        fixed (LLVMValueRef* p = indices)
        {
            if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildGEP2Ptr(Ref, type, ptr, p, (uint)indices.Length, empty); }
            var utf8 = System.Text.Encoding.UTF8.GetByteCount(name);
            Span<byte> buf = utf8 < 128 ? stackalloc byte[utf8 + 1] : new byte[utf8 + 1];
            System.Text.Encoding.UTF8.GetBytes(name, buf);
            buf[utf8] = 0;
            fixed (byte* np = buf) return LLVMBuildGEP2Ptr(Ref, type, ptr, p, (uint)indices.Length, np);
        }
    }

    // Calls

    /// <summary>
    /// While set (inside a try region), calls that may throw become `invoke`s unwinding to this
    /// landing pad; the builder then continues in the normal-return block.
    /// </summary>
    public LLVMBasicBlockRef UnwindDest { get; set; }

    /// <summary>Decides whether a callee may throw (null: assume it may).</summary>
    public Func<LLVMValueRef, bool>? MayThrow { get; set; }

    /// <summary>
    /// Maps <see cref="UnwindDest"/> (possibly null) to the landing pad a may-throw call actually
    /// unwinds to: stack-trace recording gives every call site its own pad (FunctionCodeGen.StackTraces.cs).
    /// </summary>
    public Func<LLVMBasicBlockRef, LLVMBasicBlockRef>? UnwindHook { get; set; }

    public unsafe LLVMValueRef Call(LLVMTypeRef fnType, LLVMValueRef fn, ReadOnlySpan<LLVMValueRef> args, string name = "")
    {
        LLVMValueRef result;
        var unwind = MayThrow?.Invoke(fn) == false ? default : UnwindHook is { } hook ? hook(UnwindDest) : UnwindDest;
        if (LLVMGetIntrinsicID(fn) != 0)
        {
            var retTy = LLVMGetReturnType(fnType);
            if (retTy.Kind is LLVMTypeKind.Float or LLVMTypeKind.Double or LLVMTypeKind.Vector)
                Context.NoteNanGuardCandidate(LLVMGetBasicBlockParent(InsertBlock));
        }
        fixed (LLVMValueRef* ap = args)
        {
            if (unwind.IsNull)
            {
                if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) result = LLVMBuildCall2Ptr(Ref, fnType, fn, ap, (uint)args.Length, empty); }
                else
                {
                    var utf8 = System.Text.Encoding.UTF8.GetByteCount(name);
                    Span<byte> buf = utf8 < 128 ? stackalloc byte[utf8 + 1] : new byte[utf8 + 1];
                    System.Text.Encoding.UTF8.GetBytes(name, buf);
                    buf[utf8] = 0;
                    fixed (byte* np = buf) result = LLVMBuildCall2Ptr(Ref, fnType, fn, ap, (uint)args.Length, np);
                }
            }
            else
            {
                var normal = AppendBlock(LLVMGetBasicBlockParent(InsertBlock), "invoke.cont");
                if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) result = LLVMBuildInvoke2Ptr(Ref, fnType, fn, ap, (uint)args.Length, normal, unwind, empty); }
                else
                {
                    var utf8 = System.Text.Encoding.UTF8.GetByteCount(name);
                    Span<byte> buf = utf8 < 128 ? stackalloc byte[utf8 + 1] : new byte[utf8 + 1];
                    System.Text.Encoding.UTF8.GetBytes(name, buf);
                    buf[utf8] = 0;
                    fixed (byte* np = buf) result = LLVMBuildInvoke2Ptr(Ref, fnType, fn, ap, (uint)args.Length, normal, unwind, np);
                }
                LLVMPositionBuilderAtEnd(Ref, normal);
            }
        }
        // An x87-free return carrier (LlvmContext.ReturnCarrier, #619): the callers get the value it stands for.
        return Context.HasCarriedReturnTypes && Context.TryGetCarried(LLVMGetReturnType(fnType), out var carried)
            ? Recast(result, carried) : result;
    }

    public LLVMValueRef LandingPad(LLVMTypeRef type, LLVMValueRef personality, IReadOnlyList<LLVMValueRef> clauses, bool cleanup)
    {
        var pad = LLVMBuildLandingPad(Ref, type, personality, (uint)clauses.Count, "lpad");
        foreach (var clause in clauses) LLVMAddClause(pad, clause);
        LLVMSetCleanup(pad, cleanup ? 1 : 0);
        return pad;
    }

    public LLVMValueRef Resume(LLVMValueRef exception) => LLVMBuildResume(Ref, exception);

    public unsafe LLVMValueRef Phi(LLVMTypeRef type, string name = "")
    {
        if (Context.DiscardValueNames || name.Length == 0) { fixed (byte* empty = "\0"u8) return LLVMBuildPhiPtr(Ref, type, empty); }
        return LLVMBuildPhi(Ref, type, name);
    }

    public static unsafe void AddIncoming(LLVMValueRef phi, LLVMValueRef value, LLVMBasicBlockRef block) =>
        LLVMAddIncomingPtr(phi, &value, &block, 1);

    public void Dispose() => LLVMDisposeBuilder(Ref);
}
