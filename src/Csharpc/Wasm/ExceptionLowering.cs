using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Wasm;

/// <summary>
/// Exceptions without an unwinder (docs/adr/0011-wasm32.md). Codegen emits the same Itanium-style IR
/// on every target: `invoke` + `landingpad` inside try regions, `call csrt_throw_object` +
/// `unreachable` for a throw. WASI has no unwinder, so on wasm32 this pass turns that IR into
/// explicit error propagation over the whole program (user code, corelib and the C runtime, which is
/// always linked in as bitcode on wasm):
///
///  * throwing stores the exception in the global <c>csrt_pending_exception</c> and returns normally;
///  * after every call that may throw, the caller tests the global: an `invoke` branches to its
///    landing-pad block (which reads and clears the global in csrt_begin_catch) or its normal
///    destination; a plain call branches to the function's propagate block, which returns at once
///    (the return value is never looked at: every caller tests the global first);
///  * in <c>main</c> the propagate block reports the unhandled exception.
///
/// Handler selection and finally blocks are unchanged: they are ordinary code in the landing-pad
/// blocks. `when` filters run when the exception is raised (src/runtime/eh.c walks the try records). Only calls whose callee can reach csrt_throw_object (or makes an indirect call)
/// get a test; after inlining LLVM folds the tests for code that provably doesn't throw.
/// </summary>
public static class ExceptionLowering
{
    public const string PendingGlobal = "csrt_pending_exception";

    /// <summary>C runtime functions that catch: they call something and then take the pending
    /// exception themselves (src/runtime/eh.c, async.c). Their calls are not tested. Also the
    /// stack-trace recorders, which landing-pad code calls while the exception is still pending
    /// (before csrt_begin_catch takes it): a test after them would propagate it past its handler.</summary>
    private static readonly HashSet<string> s_catching =
        ["csrt_trap_call", "csrt_call_catching_void", "csrt_call_catching_ptr", "csrt_trace_frame", "csrt_trace_finally", "csrt_trace_shadow_push", "csrt_trace_shadow_pop"];

    /// <summary>
    /// Runs lightweight constant propagation and CFG cleanup before <see cref="Run"/> on <c>-O1+</c> builds
    /// so dead throw branches behind compile-time constants (e.g. feature switches or constant bounds) are
    /// pruned before the may-throw call graph is built.
    ///
    /// Clang compiles <c>src/runtime/*.c</c> on <c>__wasm__</c> without <c>-fexceptions</c> and marks throwing
    /// helpers <c>nounwind</c>, while csharpc declares <c>csrt_throw*</c> as <c>noreturn</c>. Both attributes
    /// are stripped from may-throw functions and their call/invoke sites before <c>ipsccp,simplifycfg,globaldce</c>
    /// runs so <c>simplifycfg</c> keeps <c>invoke</c> unwind edges intact and does not treat returning Wasm throw
    /// helpers as <c>noreturn</c> UB.
    /// </summary>
    public static void PruneDeadThrows(LlvmModule module, TargetMachine target)
    {
        var m = module.Ref;
        var pending = LLVMGetNamedGlobal(m, PendingGlobal);
        if (pending.IsNull) return;
        var catching = Ir.DefinedFunctions(m).Where(fn => s_catching.Contains(Ir.Name(fn))).Select(fn => fn.Handle).ToHashSet();
        var throwers = Ir.DefinedFunctions(m).Where(fn => StoresException(fn, pending)).Select(fn => fn.Handle).ToList();
        if (throwers.Count == 0) return;

        var graph = new Ir.CallGraph(m);
        var mayThrow = graph.Reaching(throwers, except: catching);
        uint[] stalePreAttrs = [.. new[] { "nounwind", "noreturn", "speculatable" }.Select(Ir.KindOf).Where(k => k != 0)];
        if (stalePreAttrs.Length > 0)
        {
            foreach (var fn in Ir.DefinedFunctions(m))
            {
                if (mayThrow.Contains(fn.Handle))
                    foreach (var kind in stalePreAttrs)
                        LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, kind);
                foreach (var bb in Ir.Blocks(fn))
                    foreach (var inst in Ir.Instructions(bb))
                    {
                        if (!Ir.IsCall(inst) || Ir.IsInlineAsmCall(inst)) continue;
                        var callee = Ir.DirectCallee(inst);
                        var callMayThrow = !callee.IsNull
                            ? mayThrow.Contains(callee.Handle)
                            : graph.ResolveClosedCall(inst) is not { } targets || targets.Any(t => mayThrow.Contains(t));
                        if (callMayThrow)
                            foreach (var kind in stalePreAttrs)
                                LLVMRemoveCallSiteEnumAttribute(inst, FunctionAttributeIndex, kind);
                    }
            }
        }
        module.RunPasses("ipsccp,simplifycfg,globaldce", target);
    }

    public static void Run(LlvmModule module, LlvmContext llvm)
    {
        var m = module.Ref;
        StripUnneededEhRecords(m);
        // Throwing = storing an exception into the pending global. After clang's inlining that store
        // can be anywhere in the runtime (csrt_rethrow, the csrt_throw_* helpers), so look for it. A
        // program whose code never stores one (the global is gone) can't throw at all.
        var pending = LLVMGetNamedGlobal(m, PendingGlobal);
        var catching = Ir.DefinedFunctions(m).Where(fn => s_catching.Contains(Ir.Name(fn))).Select(fn => fn.Handle).ToHashSet();
        var throwers = pending.IsNull ? [] : Ir.DefinedFunctions(m).Where(fn => StoresException(fn, pending)).Select(fn => fn.Handle).ToList();
        var graph = new Ir.CallGraph(m);
        var mayThrow = throwers.Count == 0 ? [] : graph.Reaching(throwers, except: catching);
        bool CallMayThrow(LLVMValueRef call)
        {
            if (throwers.Count == 0 || Ir.IsInlineAsmCall(call)) return false;
            var callee = Ir.DirectCallee(call);
            if (!callee.IsNull) return mayThrow.Contains(callee.Handle); // declarations (libc, WASI) never throw
            if (graph.ResolveClosedCall(call) is { } targets)
                return targets.Any(t => mayThrow.Contains(t));
            return true;                                                 // unknown virtual / delegate / fn ptr
        }

        using var b = new IrBuilder(llvm);
        HashSet<nint> propagated = [];
        foreach (var fn in Ir.DefinedFunctions(m))
            if (!catching.Contains(fn.Handle) || HasLandingPads(fn))
                new FunctionLowering(fn, llvm, b, pending, CallMayThrow, catching.Contains(fn.Handle), propagated).Run();

        // Nothing unwinds any more: throwing functions return, so `noreturn` (on the C helpers and
        // on csharpc's declarations of csrt_throw*) would now be a lie that deletes the tests.
        // Memory-effect summaries (csharpc annotates runtime declarations) must not hide the write.
        // Return-value and `returned` parameter attributes must also be stripped on functions that
        // may throw (and their call sites): Propagate() returns a zero/null value on an exceptional
        // exit, which would violate `nonnull`/`dereferenceable`/`range`/`noundef`/`returned` and let
        // post-lowering -O2 (IPSCCP/SimplifyCFG) treat exceptional propagation as UB.
        uint[] staleFn = [.. new[] { "noreturn", "memory", "speculatable" }.Select(Ir.KindOf).Where(k => k != 0)];
        uint[] staleRet = [.. new[] { "noundef", "nonnull", "dereferenceable", "dereferenceable_or_null", "range" }.Select(Ir.KindOf).Where(k => k != 0)];
        var returnedKind = Ir.KindOf("returned");
        var nounwindKind = Ir.KindOf("nounwind");
        foreach (var fn in Ir.Functions(m))
        {
            if (LLVMHasPersonalityFn(fn) != 0) LLVMSetPersonalityFn(fn, default);
            if (mayThrow.Contains(fn.Handle) || propagated.Contains(fn.Handle))
            {
                foreach (var kind in staleFn) LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, kind);
                foreach (var kind in staleRet) LLVMRemoveEnumAttributeAtIndex(fn, ReturnAttributeIndex, kind);
                if (returnedKind != 0)
                {
                    var paramCount = LLVMCountParams(fn);
                    for (var i = 1u; i <= paramCount; i++)
                        LLVMRemoveEnumAttributeAtIndex(fn, i, returnedKind);
                }
            }
            else if (LLVMIsDeclaration(fn) == 0 && nounwindKind != 0 && !Ir.HasEnumAttribute(fn, "nounwind"))
            {
                LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(llvm.Ref, nounwindKind, 0));
            }
            if (LLVMIsDeclaration(fn) != 0) continue;
            foreach (var bb in Ir.Blocks(fn))
                foreach (var inst in Ir.Instructions(bb))
                    if (Ir.Opcode(inst) == LLVMOpcode.Call && CallMayThrow(inst))
                    {
                        foreach (var kind in staleFn) LLVMRemoveCallSiteEnumAttribute(inst, FunctionAttributeIndex, kind);
                        foreach (var kind in staleRet) LLVMRemoveCallSiteEnumAttribute(inst, ReturnAttributeIndex, kind);
                        if (returnedKind != 0)
                        {
                            var argCount = LLVMGetNumArgOperands(inst);
                            for (var i = 1u; i <= argCount; i++)
                                LLVMRemoveCallSiteEnumAttribute(inst, i, returnedKind);
                        }
                    }
        }
    }

    private static bool HasLandingPads(LLVMValueRef fn) => LLVMHasPersonalityFn(fn) != 0;

    /// <summary>
    /// The runtime's first pass walks the try records (FunctionCodeGen.Filters.cs) to run `when`
    /// filters; every try with a catch links one in here, since the walk must stop at a catch. In a
    /// program without filters (no `csharpc.ehfilter.*` clause survived) nothing reads them: drop the
    /// linking, and the optimizer drops the records.
    /// </summary>
    internal static void StripUnneededEhRecords(LLVMModuleRef m)
    {
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
            if (Ir.Name(g).StartsWith("csharpc.ehfilter.", StringComparison.Ordinal)) return;
        List<LLVMValueRef> calls = [];
        foreach (var fn in Ir.DefinedFunctions(m))
            foreach (var bb in Ir.Blocks(fn))
                foreach (var inst in Ir.Instructions(bb))
                    if (Ir.Opcode(inst) == LLVMOpcode.Call && Ir.DirectCallee(inst) is { IsNull: false } callee
                        && Ir.Name(callee) is "csrt_eh_push" or "csrt_eh_enter" or "csrt_eh_pop")
                        calls.Add(inst);
        foreach (var call in calls) LLVMInstructionEraseFromParent(call);
    }

    private static bool StoresException(LLVMValueRef fn, LLVMValueRef pending)
    {
        // Track aliases of csrt_pending_exception within `fn` so stores through select/phi/gep/cast
        // or helper pointers are still recognized as exception throws.
        HashSet<nint> aliases = [];
        Stack<LLVMValueRef> work = new();
        void AddAlias(LLVMValueRef v)
        {
            if (aliases.Add(v.Handle)) work.Push(v);
        }
        AddAlias(pending);
        while (work.TryPop(out var cur))
        {
            for (var use = LLVMGetFirstUse(cur); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (!LLVMIsAConstantExpr(user).IsNull)
                {
                    AddAlias(user);
                    continue;
                }
                if (LLVMIsAInstruction(user).IsNull) continue;
                var bb = LLVMGetInstructionParent(user);
                if (bb.IsNull || LLVMGetBasicBlockParent(bb) != fn) continue;
                switch (Ir.Opcode(user))
                {
                    case LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast or LLVMOpcode.AddrSpaceCast
                        or LLVMOpcode.Freeze or LLVMOpcode.PHI:
                        AddAlias(user);
                        break;
                    case LLVMOpcode.Select when LLVMGetOperand(user, 1) == cur || LLVMGetOperand(user, 2) == cur:
                        AddAlias(user);
                        break;
                    case LLVMOpcode.Store:
                        if (LLVMGetOperand(user, 0) == cur) return true;
                        if (LLVMGetOperand(user, 1) == cur && LLVMIsNull(LLVMGetOperand(user, 0)) == 0) return true;
                        break;
                    case LLVMOpcode.AtomicRMW or LLVMOpcode.AtomicCmpXchg:
                        if (LLVMGetOperand(user, 0) == cur) return true;
                        break;
                    case LLVMOpcode.Ret:
                        return true;
                    case LLVMOpcode.Call or LLVMOpcode.Invoke:
                        if (!IsBenignPendingUse(user)) return true;
                        break;
                    case LLVMOpcode.Load or LLVMOpcode.ICmp:
                        break;
                    default:
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsBenignPendingUse(LLVMValueRef call)
    {
        if (Ir.IsInlineAsmCall(call)) return false;
        var callee = Ir.DirectCallee(call);
        if (callee.IsNull) return false;
        var name = Ir.Name(callee);
        return name.StartsWith("llvm.dbg.", StringComparison.Ordinal)
            || name.StartsWith("llvm.lifetime.", StringComparison.Ordinal)
            || name.StartsWith("llvm.invariant.", StringComparison.Ordinal);
    }

    private sealed class FunctionLowering(LLVMValueRef fn, LlvmContext llvm, IrBuilder b, LLVMValueRef pending, Func<LLVMValueRef, bool> mayThrow, bool catching, HashSet<nint> propagated)
    {
        private LLVMBasicBlockRef _propagate;

        public void Run()
        {
            foreach (var bb in Ir.Blocks(fn))
            {
                var block = bb;
                for (var inst = LLVMGetFirstInstruction(block); !inst.IsNull;)
                {
                    var next = LLVMGetNextInstruction(inst);
                    switch (Ir.Opcode(inst))
                    {
                        case LLVMOpcode.Invoke:
                            LowerInvoke(inst);
                            break;
                        case LLVMOpcode.LandingPad:
                            // Pass a defined zeroinitializer instead of poison: csrt_begin_catch takes
                            // a noundef pointer (ignored on wasm), so poison would be UB at -O2.
                            LLVMReplaceAllUsesWith(inst, LLVMConstNull(LLVMTypeOf(inst)));
                            LLVMInstructionEraseFromParent(inst);
                            break;
                        case LLVMOpcode.Resume:
                            var propagate = Propagate(); // (repositions the builder)
                            b.PositionBefore(inst);
                            b.Br(propagate);
                            LLVMInstructionEraseFromParent(inst);
                            break;
                        case LLVMOpcode.Call when !catching && mayThrow(inst):
                            // Everything up to and including the call moves to a new block that tests
                            // the pending exception; `block` keeps the rest (and its terminator, so the
                            // successors' phis stay valid).
                            SplitAfter(block, inst);
                            break;
                    }
                    inst = next;
                }
            }
        }

        private LLVMValueRef TestPending()
        {
            var exception = b.Load(llvm.Ptr, pending, "pending");
            return b.ICmp(LLVMIntPredicate.NE, exception, LlvmContext.Null(llvm.Ptr), "threw");
        }

        private void LowerInvoke(LLVMValueRef invoke)
        {
            var normal = LLVMGetNormalDest(invoke);
            var unwind = LLVMGetUnwindDest(invoke);
            var parent = LLVMGetInstructionParent(invoke);
            b.PositionBefore(invoke);
            var call = CallLike(invoke);
            LLVMReplaceAllUsesWith(invoke, call);
            if (mayThrow(call)) b.CondBr(TestPending(), unwind, normal);
            else
            {
                if (unwind != normal) RemoveIncomingPredecessor(unwind, parent);
                b.PositionBefore(invoke);
                b.Br(normal);
            }
            var name = Ir.Name(invoke);
            LLVMInstructionEraseFromParent(invoke); // last: the builder's position was before it
            if (name.Length > 0) call.SetName(name);
        }

        /// <summary>
        /// Removes all incoming edges from <paramref name="pred"/> in every PHI node of
        /// <paramref name="target"/>. Handles duplicate predecessor entries and degenerate PHIs
        /// whose last incoming edge was removed so the IR remains valid.
        /// </summary>
        private unsafe void RemoveIncomingPredecessor(LLVMBasicBlockRef target, LLVMBasicBlockRef pred)
        {
            for (var inst = LLVMGetFirstInstruction(target); !inst.IsNull && Ir.Opcode(inst) == LLVMOpcode.PHI;)
            {
                var next = LLVMGetNextInstruction(inst);
                var count = LLVMCountIncoming(inst);
                var kept = 0u;
                var removed = false;
                for (var i = 0u; i < count; i++)
                    if (LLVMGetIncomingBlock(inst, i) == pred) removed = true;
                    else kept++;
                if (!removed) { inst = next; continue; }

                if (kept == 0)
                {
                    LLVMReplaceAllUsesWith(inst, LLVMConstNull(LLVMTypeOf(inst)));
                    LLVMInstructionEraseFromParent(inst);
                }
                else
                {
                    var values = new LLVMValueRef[kept];
                    var blocks = new LLVMBasicBlockRef[kept];
                    var dst = 0u;
                    for (var i = 0u; i < count; i++)
                    {
                        var incomingBlock = LLVMGetIncomingBlock(inst, i);
                        if (incomingBlock == pred) continue;
                        values[dst] = LLVMGetIncomingValue(inst, i);
                        blocks[dst] = incomingBlock;
                        dst++;
                    }
                    var name = Ir.Name(inst);
                    b.PositionBefore(inst);
                    var replacement = LLVMBuildPhi(b.Ref, LLVMTypeOf(inst), "");
                    fixed (LLVMValueRef* pv = values)
                    fixed (LLVMBasicBlockRef* pb = blocks)
                        LLVMAddIncomingPtr(replacement, pv, pb, kept);
                    LLVMReplaceAllUsesWith(inst, replacement);
                    LLVMInstructionEraseFromParent(inst);
                    if (name.Length > 0) replacement.SetName(name);
                }
                inst = next;
            }
        }

        /// <summary>A `call` with the invoke's callee, arguments, calling convention, attributes and location.</summary>
        private unsafe LLVMValueRef CallLike(LLVMValueRef invoke)
        {
            var argCount = LLVMGetNumArgOperands(invoke);
            var args = new LLVMValueRef[argCount];
            for (var i = 0u; i < argCount; i++) args[i] = LLVMGetOperand(invoke, i);
            var call = LLVMBuildCall2(b.Ref, LLVMGetCalledFunctionType(invoke), LLVMGetCalledValue(invoke), args, argCount, "");
            LLVMSetInstructionCallConv(call, LLVMGetInstructionCallConv(invoke));
            foreach (var index in (uint[])[FunctionAttributeIndex, ReturnAttributeIndex, .. Enumerable.Range(1, (int)argCount).Select(i => (uint)i)])
            {
                var count = LLVMGetCallSiteAttributeCount(invoke, index);
                if (count == 0) continue;
                var attributes = new LLVMAttributeRef[count];
                fixed (LLVMAttributeRef* p = attributes) LLVMGetCallSiteAttributes(invoke, index, p);
                foreach (var attribute in attributes) LLVMAddCallSiteAttribute(call, index, attribute);
            }
            var location = LLVMInstructionGetDebugLoc(invoke);
            if (!location.IsNull) LLVMInstructionSetDebugLoc(call, location);
            return call;
        }

        /// <summary>
        /// Moves the instructions of <paramref name="block"/> up to <paramref name="call"/> into a new block
        /// placed before it (predecessors are redirected there; phis move along with their incoming
        /// blocks unchanged), and ends that block with the pending-exception test.
        /// </summary>
        private void SplitAfter(LLVMBasicBlockRef block, LLVMValueRef call)
        {
            var head = LLVMInsertBasicBlockInContext(llvm.Ref, block, "");
            // Redirect the predecessors' branches (not RAUW: that would also rewrite the phis of
            // `block`'s successors, whose incoming edge still comes from `block`).
            List<LLVMValueRef> branches = [];
            for (var use = LLVMGetFirstUse(LLVMBasicBlockAsValue(block)); use != 0; use = LLVMGetNextUse(use))
                branches.Add(LLVMGetUser(use));
            foreach (var branch in branches.Distinct())
                if (!LLVMIsAInstruction(branch).IsNull && Ir.Opcode(branch) is LLVMOpcode.Br or LLVMOpcode.Switch or LLVMOpcode.IndirectBr or LLVMOpcode.Invoke or LLVMOpcode.CallBr)
                    for (var i = 0u; i < LLVMGetNumSuccessors(branch); i++)
                        if (LLVMGetSuccessor(branch, i) == block) LLVMSetSuccessor(branch, i, head);
            b.PositionAtEnd(head);
            for (var inst = LLVMGetFirstInstruction(block); ;)
            {
                var next = LLVMGetNextInstruction(inst);
                var name = Ir.Name(inst);
                LLVMInstructionRemoveFromParent(inst);
                LLVMInsertIntoBuilderWithName(b.Ref, inst, name);
                if (inst == call) break;
                inst = next;
            }
            b.CondBr(TestPending(), Propagate(), block);
        }

        /// <summary>Returns to the caller, which tests the pending exception itself.</summary>
        private LLVMBasicBlockRef Propagate()
        {
            if (!_propagate.IsNull) return _propagate;
            var saved = b.InsertBlock;
            _propagate = b.AppendBlock(fn, "propagate");
            b.PositionAtEnd(_propagate);
            var returnType = LLVMGetReturnType(LLVMGlobalGetValueType(fn));
            if (Ir.Name(fn) == "main" || Ir.HasEnumAttribute(fn, "presplitcoroutine"))
            {
                // Nothing above to return to: the exception is unhandled. (A coroutine body catches
                // everything itself; only its allocation can fail before that.)
                var report = LLVMGetNamedFunction(LLVMGetGlobalParent(fn), "csrt_unhandled_pending");
                b.Call(llvm.FunctionType(llvm.Void), report, []);
                b.Unreachable();
            }
            else if (returnType.IsVoid)
            {
                propagated.Add(fn.Handle);
                b.RetVoid();
            }
            else
            {
                propagated.Add(fn.Handle);
                b.Ret(LLVMConstNull(returnType));
            }
            if (!saved.IsNull) b.PositionAtEnd(saved);
            return _propagate;
        }
    }
}
