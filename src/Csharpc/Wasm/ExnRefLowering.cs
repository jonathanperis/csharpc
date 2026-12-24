using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Wasm;

/// <summary>
/// Finalized WebAssembly exception handling (<c>exnref</c> / <c>try_table</c> + <c>throw</c>) for LLVM 20+
/// targets (wasm32-wasip1 and wasm32-wasip2).
///
/// Codegen keeps standard Itanium <c>invoke</c>/<c>landingpad</c>/<c>resume</c> IR through the full
/// optimization pipeline (<c>default&lt;O2&gt;</c>, CoroSplit, SimplifyCFG, IPSCCP) so no funclet operand
/// bundles constrain inlining or SROA. Immediately before <see cref="RootSpilling"/>, <see cref="Run"/>
/// rewrites each landingpad into a minimal funclet stub (<c>catchswitch -&gt; catchpad [ptr null] -&gt;
/// llvm.wasm.get.exception -&gt; catchret -&gt; L</c>) that exits the funclet immediately so all handler,
/// finally, and stack-trace code stays outside funclet scope without operand bundles.
/// </summary>
public static class ExnRefLowering
{
    public const string ThrowHelper = "csrt_wasm_throw";

    private static readonly HashSet<string> s_catching =
        ["csrt_call_catching_void", "csrt_call_catching_ptr", "csrt_trap_call"];

    /// <summary>
    /// Enabled by default on LLVM 20+. Falls back to <see cref="ExceptionLowering"/> on LLVM 18–19 or
    /// when <c>CSHARPC_WASM_EH=polling</c> is set.
    /// </summary>
    public static bool IsEnabled =>
        LlvmVersion.Major >= 20
        && !string.Equals(Environment.GetEnvironmentVariable("CSHARPC_WASM_EH"), "polling", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs right after <c>RuntimeLto.LinkInto</c> and before <c>globaldce</c> / optimization:
    /// wraps <c>main</c> so unhandled exceptions route to <c>csrt_unhandled_exception</c>, drops unused
    /// filter records, and strips Clang's <c>nounwind</c> from runtime functions that can reach
    /// <see cref="ThrowHelper"/> (preserving <c>noreturn</c>, since <c>llvm.wasm.throw</c> never returns).
    /// </summary>
    public static void PrepareForOpt(LlvmModule module, LlvmContext llvm)
    {
        var m = module.Ref;
        WrapMainForUnhandled(module, llvm);
        ExceptionLowering.StripUnneededEhRecords(m);
        TraceShadowStack.Run(module, llvm);

        var wasmThrow = LLVMGetNamedFunction(m, ThrowHelper);
        if (wasmThrow.IsNull) return;
        var nounwindKind = Ir.KindOf("nounwind");
        if (nounwindKind == 0) return;

        LLVMRemoveEnumAttributeAtIndex(wasmThrow, FunctionAttributeIndex, nounwindKind);
        var graph = new Ir.CallGraph(m);
        var catching = Ir.DefinedFunctions(m)
            .Where(fn => s_catching.Contains(Ir.Name(fn)))
            .Select(fn => fn.Handle)
            .ToHashSet();
        var mayThrow = graph.Reaching([wasmThrow.Handle], except: catching);

        foreach (var fn in Ir.DefinedFunctions(m))
        {
            if (mayThrow.Contains(fn.Handle))
                LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, nounwindKind);
            foreach (var bb in Ir.Blocks(fn))
                foreach (var inst in Ir.Instructions(bb))
                {
                    if (!Ir.IsCall(inst) || Ir.IsInlineAsmCall(inst)) continue;
                    var callee = Ir.DirectCallee(inst);
                    var callMayThrow = !callee.IsNull
                        ? mayThrow.Contains(callee.Handle)
                        : graph.ResolveClosedCall(inst) is not { } targets || targets.Any(t => mayThrow.Contains(t));
                    if (callMayThrow)
                        LLVMRemoveCallSiteEnumAttribute(inst, FunctionAttributeIndex, nounwindKind);
                }
        }
    }

    private static void WrapMainForUnhandled(LlvmModule module, LlvmContext llvm)
    {
        var mainFn = module.GetFunction("main");
        if (mainFn.IsNull || LLVMIsDeclaration(mainFn) != 0) return;
        var beginCatch = module.GetFunction("csrt_begin_catch");
        var unhandled = module.GetFunction("csrt_unhandled_exception");
        if (beginCatch.IsNull || unhandled.IsNull) return;

        var mainType = LLVMGlobalGetValueType(mainFn);
        var retType = LLVMGetReturnType(mainType);
        var paramCount = LLVMCountParams(mainFn);

        mainFn.SetName("__csharpc_main_body");
        LLVMSetLinkage(mainFn, LLVMLinkage.Internal);

        var wrapper = module.AddFunction("main", mainType);
        var personality = module.GetOrDeclare("csrt_personality", llvm.FunctionType(llvm.I32));
        LLVMSetPersonalityFn(wrapper, personality);

        using var b = new IrBuilder(llvm);
        var entry = b.AppendBlock(wrapper, "entry");
        var lpad = b.AppendBlock(wrapper, "lpad");

        var args = new LLVMValueRef[paramCount];
        for (var i = 0u; i < paramCount; i++) args[i] = LLVMGetParam(wrapper, i);

        b.PositionAtEnd(entry);
        b.UnwindDest = lpad;
        var res = b.Call(mainType, mainFn, args);
        b.UnwindDest = default;
        if (retType.IsVoid) b.RetVoid();
        else b.Ret(res);

        b.PositionAtEnd(lpad);
        var lp = b.LandingPad(llvm.Struct(llvm.Ptr, llvm.I32), personality, [LlvmContext.Null(llvm.Ptr)], cleanup: false);
        var ex = b.Call(LLVMGlobalGetValueType(beginCatch), beginCatch, [b.ExtractValue(lp, 0)]);
        b.Call(LLVMGlobalGetValueType(unhandled), unhandled, [ex]);
        b.Unreachable();
    }

    /// <summary>
    /// Lowers every surviving Itanium <c>landingpad</c> and <c>resume</c> in <paramref name="module"/>
    /// to Wasm <c>exnref</c> funclet IR and defines <see cref="ThrowHelper"/> via <c>@llvm.wasm.throw</c>.
    /// Must run after optimization and before <see cref="RootSpilling.Run"/>.
    /// </summary>
    public static unsafe void Run(LlvmModule module, LlvmContext llvm)
    {
        var m = module.Ref;
        LLVMValueRef wasmThrowFn = default, getExFn = default, wasmPersonality = default;
        LLVMTypeRef wasmThrowType = default, getExType = default;

        LLVMValueRef GetWasmThrow()
        {
            if (!wasmThrowFn.IsNull) return wasmThrowFn;
            wasmThrowType = llvm.FunctionType(llvm.Void, llvm.I32, llvm.Ptr);
            wasmThrowFn = module.GetOrDeclare("llvm.wasm.throw", wasmThrowType);
            llvm.AddFunctionAttribute(wasmThrowFn, "noreturn");
            return wasmThrowFn;
        }

        LLVMValueRef GetWasmException()
        {
            if (!getExFn.IsNull) return getExFn;
            getExType = llvm.FunctionType(llvm.Ptr, llvm.Token);
            getExFn = module.GetOrDeclare("llvm.wasm.get.exception", getExType);
            return getExFn;
        }

        LLVMValueRef GetWasmPersonality()
        {
            if (!wasmPersonality.IsNull) return wasmPersonality;
            var persType = LLVMFunctionType(llvm.I32, [], 0, 1);
            wasmPersonality = module.GetOrDeclare("__gxx_wasm_personality_v0", persType);
            return wasmPersonality;
        }

        using var b = new IrBuilder(llvm);

        var throwHelper = LLVMGetNamedFunction(m, ThrowHelper);
        if (!throwHelper.IsNull && LLVMIsDeclaration(throwHelper) != 0)
        {
            var nounwindKind = Ir.KindOf("nounwind");
            if (nounwindKind != 0)
                LLVMRemoveEnumAttributeAtIndex(throwHelper, FunctionAttributeIndex, nounwindKind);
            LLVMSetLinkage(throwHelper, LLVMLinkage.Internal);
            var entry = b.AppendBlock(throwHelper, "entry");
            b.PositionAtEnd(entry);
            var throwFn = GetWasmThrow();
            b.Call(wasmThrowType, throwFn, [llvm.ConstInt(llvm.I32, 0), LLVMGetParam(throwHelper, 0)]);
            b.Unreachable();
        }

        var tagZero = llvm.ConstInt(llvm.I32, 0);
        foreach (var fn in Ir.DefinedFunctions(m))
        {
            List<(LLVMBasicBlockRef Block, LLVMValueRef Inst)> landingPads = [];
            List<LLVMValueRef> resumes = [];
            Dictionary<nint, List<LLVMValueRef>> invokesByUnwind = [];

            foreach (var bb in Ir.Blocks(fn))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    switch (Ir.Opcode(inst))
                    {
                        case LLVMOpcode.LandingPad:
                            landingPads.Add((bb, inst));
                            break;
                        case LLVMOpcode.Resume:
                            resumes.Add(inst);
                            break;
                        case LLVMOpcode.Invoke:
                            var unwind = LLVMGetUnwindDest(inst);
                            if (!invokesByUnwind.TryGetValue(unwind.Handle, out var list))
                                invokesByUnwind[unwind.Handle] = list = [];
                            list.Add(inst);
                            break;
                    }
                }

            if (landingPads.Count == 0 && resumes.Count == 0)
            {
                if (LLVMHasPersonalityFn(fn) != 0) LLVMSetPersonalityFn(fn, default);
                continue;
            }

            var usedWasmPersonality = false;
            foreach (var (landingBlock, lp) in landingPads)
            {
                var loc = LLVMInstructionGetDebugLoc(lp);
                if (!invokesByUnwind.TryGetValue(landingBlock.Handle, out var invokes) || invokes.Count == 0)
                {
                    LLVMReplaceAllUsesWith(lp, LLVMConstNull(LLVMTypeOf(lp)));
                    LLVMInstructionEraseFromParent(lp);
                    continue;
                }

                usedWasmPersonality = true;
                (LLVMBasicBlockRef Cs, LLVMBasicBlockRef Pad, LLVMValueRef Ex) EmitCatchStub()
                {
                    var csBB = LLVMInsertBasicBlockInContext(llvm.Ref, landingBlock, "wasm.cs");
                    var padBB = LLVMInsertBasicBlockInContext(llvm.Ref, landingBlock, "wasm.pad");

                    b.PositionAtEnd(csBB);
                    var sw = LLVMBuildCatchSwitch(b.Ref, default, default, 1, "cs");
                    LLVMAddHandler(sw, padBB);

                    b.PositionAtEnd(padBB);
                    var nullPtr = LlvmContext.Null(llvm.Ptr);
                    var cp = LLVMBuildCatchPad(b.Ref, sw, &nullPtr, 1, "cp");
                    var exFn = GetWasmException();
                    var ex = b.Call(getExType, exFn, [cp], "ex");
                    var cr = LLVMBuildCatchRet(b.Ref, cp, landingBlock);

                    if (!loc.IsNull)
                    {
                        LLVMInstructionSetDebugLoc(sw, loc);
                        LLVMInstructionSetDebugLoc(cp, loc);
                        LLVMInstructionSetDebugLoc(ex, loc);
                        LLVMInstructionSetDebugLoc(cr, loc);
                    }
                    return (csBB, padBB, ex);
                }

                var firstInst = LLVMGetFirstInstruction(landingBlock);
                var hasPhis = !firstInst.IsNull && Ir.Opcode(firstInst) == LLVMOpcode.PHI;
                // Emit one (catchswitch, catchpad) stub per invoke even when landingBlock has no PHIs.
                // Sharing a stub across invokes inside and outside an irreducible coroutine loop gives
                // the catchpad in-degree >= 2, triggering an LLVM 20 WebAssemblyFixIrreducibleControlFlow
                // bug that routes a br_table to both the result-i32 catchpad and void blocks.
                Dictionary<nint, LLVMBasicBlockRef> predToPad = new(invokes.Count);
                var exValues = new LLVMValueRef[invokes.Count];
                var padBlocks = new LLVMBasicBlockRef[invokes.Count];
                for (var i = 0; i < invokes.Count; i++)
                {
                    var invoke = invokes[i];
                    var predBB = LLVMGetInstructionParent(invoke);
                    var (csBB, padBB, ex) = EmitCatchStub();
                    LLVMSetUnwindDest(invoke, csBB);
                    predToPad[predBB.Handle] = padBB;
                    exValues[i] = ex;
                    padBlocks[i] = padBB;
                }

                if (hasPhis)
                {
                    List<LLVMValueRef> phis = [];
                    for (var inst = LLVMGetFirstInstruction(landingBlock); !inst.IsNull && Ir.Opcode(inst) == LLVMOpcode.PHI; inst = LLVMGetNextInstruction(inst))
                        phis.Add(inst);
                    foreach (var oldPhi in phis)
                    {
                        var count = LLVMCountIncoming(oldPhi);
                        var values = new LLVMValueRef[count];
                        var blocks = new LLVMBasicBlockRef[count];
                        for (var i = 0u; i < count; i++)
                        {
                            values[i] = LLVMGetIncomingValue(oldPhi, i);
                            var inBB = LLVMGetIncomingBlock(oldPhi, i);
                            blocks[i] = predToPad.TryGetValue(inBB.Handle, out var mapped) ? mapped : inBB;
                        }
                        var name = Ir.Name(oldPhi);
                        var phiLoc = LLVMInstructionGetDebugLoc(oldPhi);
                        b.PositionBefore(oldPhi);
                        var newPhi = LLVMBuildPhi(b.Ref, LLVMTypeOf(oldPhi), "");
                        fixed (LLVMValueRef* pv = values)
                        fixed (LLVMBasicBlockRef* pb = blocks)
                            LLVMAddIncomingPtr(newPhi, pv, pb, count);
                        if (!phiLoc.IsNull) LLVMInstructionSetDebugLoc(newPhi, phiLoc);
                        LLVMReplaceAllUsesWith(oldPhi, newPhi);
                        LLVMInstructionEraseFromParent(oldPhi);
                        if (name.Length > 0) newPhi.SetName(name);
                    }
                }

                LLVMValueRef exVal;
                if (invokes.Count == 1)
                {
                    exVal = exValues[0];
                }
                else
                {
                    b.PositionBefore(LLVMGetFirstInstruction(landingBlock));
                    var exPhi = LLVMBuildPhi(b.Ref, llvm.Ptr, "wasm.ex");
                    fixed (LLVMValueRef* pv = exValues)
                    fixed (LLVMBasicBlockRef* pb = padBlocks)
                        LLVMAddIncomingPtr(exPhi, pv, pb, (uint)invokes.Count);
                    if (!loc.IsNull) LLVMInstructionSetDebugLoc(exPhi, loc);
                    exVal = exPhi;
                }

                b.PositionBefore(lp);
                var lpVal = b.InsertValue(LLVMConstNull(LLVMTypeOf(lp)), exVal, 0, "lp");
                if (!loc.IsNull && !LLVMIsAInstruction(lpVal).IsNull) LLVMInstructionSetDebugLoc(lpVal, loc);
                LLVMReplaceAllUsesWith(lp, lpVal);
                LLVMInstructionEraseFromParent(lp);
            }

            foreach (var resume in resumes)
            {
                var loc = LLVMInstructionGetDebugLoc(resume);
                b.PositionBefore(resume);
                var ex = b.ExtractValue(LLVMGetOperand(resume, 0), 0, "rethrow.ex");
                var throwFn = GetWasmThrow();
                var call = b.Call(wasmThrowType, throwFn, [tagZero, ex]);
                var unreach = b.Unreachable();
                if (!loc.IsNull)
                {
                    if (!LLVMIsAInstruction(ex).IsNull) LLVMInstructionSetDebugLoc(ex, loc);
                    LLVMInstructionSetDebugLoc(call, loc);
                    LLVMInstructionSetDebugLoc(unreach, loc);
                }
                LLVMInstructionEraseFromParent(resume);
            }

            if (usedWasmPersonality) LLVMSetPersonalityFn(fn, GetWasmPersonality());
            else if (LLVMHasPersonalityFn(fn) != 0) LLVMSetPersonalityFn(fn, default);
        }

        var oldPersonality = LLVMGetNamedFunction(m, "csrt_personality");
        if (!oldPersonality.IsNull && LLVMIsDeclaration(oldPersonality) != 0 && LLVMGetFirstUse(oldPersonality) == 0)
            LLVMDeleteFunction(oldPersonality);
    }
}
