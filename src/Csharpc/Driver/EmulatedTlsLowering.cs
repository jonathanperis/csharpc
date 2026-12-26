using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Rewrites LLVM <c>thread_local</c> globals into compiler-rt / libgcc emulated TLS calls
/// (<c>__emutls_v.&lt;name&gt;</c> control descriptors + <c>__emutls_get_address</c>) for Android.
/// Android API &lt; 29 (and .NET 11's NativeAOT Android runtime pack) do not provide ELF TLS
/// <c>__tls_get_addr</c>; lowering in IR lets libLLVM 18-20 emit emulated TLS even though the
/// C API does not expose <c>TargetOptions::EmulatedTLS</c>, and routes allocations through
/// <c>gc.c</c>'s GC-tracked <c>__emutls_get_address</c>.
/// </summary>
public static unsafe class EmulatedTlsLowering
{
    private const int GlobalUnnamedAddr = 2;

    public static int Run(LlvmModule module, LlvmContext llvm, TargetMachine target)
    {
        List<LLVMValueRef> tlsGlobals = [];
        for (var g = LLVMGetFirstGlobal(module.Ref); !g.IsNull; g = LLVMGetNextGlobal(g))
        {
            if (LLVMIsThreadLocal(g) != 0)
                tlsGlobals.Add(g);
        }
        if (tlsGlobals.Count == 0) return 0;

        var ptrTy = llvm.Ptr;
        var ptrSize = target.SizeOf(ptrTy);
        var wordTy = ptrSize == 4 ? llvm.I32 : llvm.I64;
        var ptrAlign = (uint)ptrSize;
        var ctrlTy = llvm.Struct(wordTy, wordTy, ptrTy, ptrTy);
        var getAddrTy = llvm.FunctionType(ptrTy, ptrTy);
        var getAddr = module.GetFunction("__emutls_get_address");
        if (getAddr.IsNull)
        {
            getAddr = module.AddFunction("__emutls_get_address", getAddrTy);
            LLVMSetVisibility(getAddr, HiddenVisibility);
            llvm.AddFunctionAttribute(getAddr, "nounwind");
        }

        Dictionary<nint, LLVMValueRef> tlsMap = new(tlsGlobals.Count);
        HashSet<nint> tlsHandles = new(tlsGlobals.Count);
        for (var i = 0; i < tlsGlobals.Count; i++)
        {
            var g = tlsGlobals[i];
            var name = TakeName(g);
            if (name.Length == 0) name = $"anon.{i}";
            var valTy = LLVMGlobalGetValueType(g);
            var isDecl = LLVMIsDeclaration(g) != 0;
            var linkage = LLVMGetLinkage(g);
            var vis = LLVMGetVisibility(g);
            var size = target.SizeOf(valTy);
            var align = Math.Max(LLVMGetAlignment(g), Math.Max(target.AlignOf(valTy), 1u));

            var ctrl = LLVMAddGlobal(module.Ref, ctrlTy, "__emutls_v." + name);
            LLVMSetAlignment(ctrl, ptrAlign);
            LLVMSetLinkage(ctrl, linkage);
            LLVMSetVisibility(ctrl, vis);

            if (!isDecl)
            {
                var init = LLVMGetInitializer(g);
                var tmplPtr = LlvmContext.Null(ptrTy);
                if (!init.IsNull && LLVMIsNull(init) == 0)
                {
                    var tmpl = LLVMAddGlobal(module.Ref, valTy, "__emutls_t." + name);
                    LLVMSetInitializer(tmpl, init);
                    LLVMSetGlobalConstant(tmpl, 1);
                    LLVMSetLinkage(tmpl, LLVMLinkage.Private);
                    LLVMSetUnnamedAddress(tmpl, GlobalUnnamedAddr);
                    LLVMSetAlignment(tmpl, align);
                    tmplPtr = tmpl;
                }
                LLVMSetInitializer(ctrl, llvm.ConstStruct(
                    llvm.ConstUInt(wordTy, size),
                    llvm.ConstUInt(wordTy, align),
                    LlvmContext.Null(ptrTy),
                    tmplPtr));
            }

            tlsMap[g.Handle] = ctrl;
            tlsHandles.Add(g.Handle);
        }

        Dictionary<nint, bool> refsMemo = [];
        for (var g = LLVMGetFirstGlobal(module.Ref); !g.IsNull; g = LLVMGetNextGlobal(g))
        {
            if (tlsHandles.Contains(g.Handle) || LLVMIsDeclaration(g) != 0) continue;
            var init = LLVMGetInitializer(g);
            if (!init.IsNull && ReferencesTls(init, tlsHandles, refsMemo))
                throw new InvalidOperationException($"non-TLS global '{TakeName(g)}' initializer references a thread_local global, which Android emulated TLS cannot represent");
        }

        ReadOnlySpan<string> staleAttrNames = ["memory", "nofree", "nosync", "norecurse", "speculatable"];
        Span<uint> staleAttrKinds = stackalloc uint[staleAttrNames.Length];
        for (var i = 0; i < staleAttrNames.Length; i++)
            staleAttrKinds[i] = LLVMGetEnumAttributeKindForName(staleAttrNames[i], (nuint)staleAttrNames[i].Length);

        List<LLVMValueRef> deadTlsIntrinsics = [];
        for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0)
            {
                if (IsThreadLocalAddressIntrinsicFn(fn))
                    deadTlsIntrinsics.Add(fn);
                continue;
            }
            using var builder = new IrBuilder(llvm);
            var fnModified = false;

            // Pass A: non-PHI instructions (materialized right before each instruction, cached per block).
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            {
                Dictionary<nint, LLVMValueRef>? bbCache = null;
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; )
                {
                    var next = LLVMGetNextInstruction(inst);
                    var opcode = LLVMGetInstructionOpcode(inst);
                    if (opcode == LLVMOpcode.PHI)
                    {
                        inst = next;
                        continue;
                    }
                    if (opcode == LLVMOpcode.Call && IsThreadLocalAddressIntrinsic(inst)
                        && LLVMGetNumArgOperands(inst) >= 1
                        && ReferencesTls(LLVMGetOperand(inst, 0), tlsHandles, refsMemo))
                    {
                        builder.PositionBefore(inst);
                        bbCache ??= [];
                        var mat = Materialize(LLVMGetOperand(inst, 0), builder, bbCache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo);
                        LLVMReplaceAllUsesWith(inst, mat);
                        LLVMInstructionEraseFromParent(inst);
                        fnModified = true;
                        inst = next;
                        continue;
                    }
                    var numOps = LLVMGetNumOperands(inst);
                    for (uint i = 0; i < (uint)numOps; i++)
                    {
                        var op = LLVMGetOperand(inst, i);
                        if (!ReferencesTls(op, tlsHandles, refsMemo)) continue;
                        builder.PositionBefore(inst);
                        bbCache ??= [];
                        var mat = Materialize(op, builder, bbCache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo);
                        LLVMSetOperand(inst, i, mat);
                        fnModified = true;
                    }
                    inst = next;
                }
            }

            // Pass B: PHI instructions (materialized before each predecessor's terminator, cached per predecessor).
            Dictionary<nint, Dictionary<nint, LLVMValueRef>>? edgeCaches = null;
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            {
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.PHI) continue;
                    var count = LLVMCountIncoming(inst);
                    for (uint i = 0; i < count; i++)
                    {
                        var val = LLVMGetIncomingValue(inst, i);
                        if (!ReferencesTls(val, tlsHandles, refsMemo)) continue;
                        var pred = LLVMGetIncomingBlock(inst, i);
                        var term = LLVMGetBasicBlockTerminator(pred);
                        builder.PositionBefore(term);
                        edgeCaches ??= [];
                        if (!edgeCaches.TryGetValue(pred.Handle, out var predCache))
                            edgeCaches[pred.Handle] = predCache = [];
                        var mat = Materialize(val, builder, predCache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo);
                        LLVMSetOperand(inst, i, mat);
                        fnModified = true;
                    }
                }
            }

            if (fnModified)
            {
                // Drop Clang-inferred effect attributes so optimization re-infers accurate effects
                // for the inserted __emutls_get_address calls.
                foreach (var kind in staleAttrKinds)
                    if (kind != 0)
                        LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, kind);
            }
        }

        foreach (var g in tlsGlobals)
        {
            LLVMReplaceAllUsesWith(g, LLVMGetUndef(LLVMTypeOf(g)));
            LLVMDeleteGlobal(g);
        }
        foreach (var dead in deadTlsIntrinsics)
        {
            if (LLVMGetFirstUse(dead) == 0)
                LLVMDeleteFunction(dead);
        }
        return tlsGlobals.Count;
    }

    private static bool IsThreadLocalAddressIntrinsic(LLVMValueRef inst)
    {
        var called = LLVMGetCalledValue(inst);
        return !called.IsNull && IsThreadLocalAddressIntrinsicFn(called);
    }

    private static bool IsThreadLocalAddressIntrinsicFn(LLVMValueRef fn) =>
        LLVMGetIntrinsicID(fn) != 0 && TakeName(fn).StartsWith("llvm.threadlocal.address", StringComparison.Ordinal);

    private static bool ReferencesTls(LLVMValueRef value, HashSet<nint> tlsHandles, Dictionary<nint, bool> memo)
    {
        if (value.IsNull) return false;
        if (tlsHandles.Contains(value.Handle)) return true;
        if (memo.TryGetValue(value.Handle, out var cached)) return cached;
        var ce = LLVMIsAConstantExpr(value);
        if (ce.IsNull && (LLVMIsConstant(value) == 0 || !LLVMIsAGlobalValue(value).IsNull || !LLVMIsABasicBlock(value).IsNull))
        {
            memo[value.Handle] = false;
            return false;
        }
        var targetVal = ce.IsNull ? value : ce;
        var found = false;
        var numOps = LLVMGetNumOperands(targetVal);
        for (uint i = 0; i < (uint)numOps; i++)
        {
            if (ReferencesTls(LLVMGetOperand(targetVal, i), tlsHandles, memo))
            {
                found = true;
                break;
            }
        }
        memo[value.Handle] = found;
        return found;
    }

    private static LLVMValueRef Materialize(
        LLVMValueRef value,
        IrBuilder builder,
        Dictionary<nint, LLVMValueRef> cache,
        Dictionary<nint, LLVMValueRef> tlsMap,
        LLVMTypeRef getAddrTy,
        LLVMValueRef getAddr,
        HashSet<nint> tlsHandles,
        Dictionary<nint, bool> refsMemo)
    {
        if (tlsMap.TryGetValue(value.Handle, out var ctrl))
        {
            if (cache.TryGetValue(value.Handle, out var existing))
                return existing;
            var call = builder.Call(getAddrTy, getAddr, [ctrl]);
            cache[value.Handle] = call;
            return call;
        }

        var ce = LLVMIsAConstantExpr(value);
        if (ce.IsNull)
        {
            if (ReferencesTls(value, tlsHandles, refsMemo))
                throw new InvalidOperationException($"unsupported constant value referencing a thread_local global in Android emulated TLS lowering");
            return value;
        }
        if (!ReferencesTls(ce, tlsHandles, refsMemo)) return value;

        LLVMValueRef Op(uint index) =>
            Materialize(LLVMGetOperand(ce, index), builder, cache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo);

        var op = LLVMGetConstOpcode(ce);
        return op switch
        {
            LLVMOpcode.GetElementPtr => MaterializeGep(ce, builder, cache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo),
            LLVMOpcode.BitCast or LLVMOpcode.PtrToInt or LLVMOpcode.IntToPtr or LLVMOpcode.AddrSpaceCast
                or LLVMOpcode.Trunc or LLVMOpcode.ZExt or LLVMOpcode.SExt => builder.Cast(op, Op(0), value.Type),
            LLVMOpcode.Add or LLVMOpcode.Sub or LLVMOpcode.Mul or LLVMOpcode.And or LLVMOpcode.Or or LLVMOpcode.Xor
                or LLVMOpcode.Shl or LLVMOpcode.LShr or LLVMOpcode.AShr => builder.BinOp(op, Op(0), Op(1)),
            LLVMOpcode.ICmp => builder.ICmp(LLVMGetICmpPredicate(ce), Op(0), Op(1)),
            LLVMOpcode.Select => builder.Select(Op(0), Op(1), Op(2)),
            _ => throw new InvalidOperationException($"unsupported ConstantExpr opcode '{op}' referencing a thread_local global in Android emulated TLS lowering"),
        };
    }

    private static LLVMValueRef MaterializeGep(
        LLVMValueRef ce,
        IrBuilder builder,
        Dictionary<nint, LLVMValueRef> cache,
        Dictionary<nint, LLVMValueRef> tlsMap,
        LLVMTypeRef getAddrTy,
        LLVMValueRef getAddr,
        HashSet<nint> tlsHandles,
        Dictionary<nint, bool> refsMemo)
    {
        var elemTy = LLVMGetGEPSourceElementType(ce);
        var ptr = Materialize(LLVMGetOperand(ce, 0), builder, cache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo);
        var numIndices = LLVMGetNumOperands(ce) - 1;
        var indices = numIndices <= 8 ? stackalloc LLVMValueRef[numIndices] : new LLVMValueRef[numIndices];
        for (var i = 0; i < numIndices; i++)
            indices[i] = Materialize(LLVMGetOperand(ce, (uint)(i + 1)), builder, cache, tlsMap, getAddrTy, getAddr, tlsHandles, refsMemo);
        return LLVMIsInBounds(ce) != 0
            ? builder.InBoundsGep(elemTy, ptr, indices)
            : builder.Gep(elemTy, ptr, indices);
    }
}
