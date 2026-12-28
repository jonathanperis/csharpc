using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Guarded and exhaustive devirtualization of interface calls (closed world). An interface call goes
/// through a stub per interface slot, `ret stub(args..., site cache)`, inlined at every call site, whose
/// body is written once the program's method tables are finished (FinishMethodTables):
/// - Exhaustive (no IDynamicInterfaceCastable, no variant type parameters, no builtin/array/string/enum/
///   primitive/IDisposable receivers, and all constructed classes + boxed structs fit within the guard
///   limits): if all implementers share one callee, emits an unguarded direct call (no mt load, no cmp,
///   no slow stub, site cache dropped by globaldce); if multiple callees exist, checks non-throwing callees
///   first and outlines multiple throwing fallbacks into a cold helper without a site cache.
/// - Non-exhaustive (bounded guarded subset): compares receiver method tables (non-throwing first) and
///   falls back to an out-of-line cold cached dispatch stub.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>
    /// Compares per call before the cached lookup: an interface with more implementing types than this,
    /// or more distinct implementations than <see cref="MaxGuardedCallees"/>, dispatches through the cache.
    /// A compare is a cmp/jne on the method table already loaded; each implementation is a direct call LLVM
    /// may inline into the caller, which is what bounds the second number (the callers' size, and so
    /// whether they are inlined in turn).
    /// </summary>
    private const int MaxGuardedClasses = 8, MaxGuardedCallees = 4;
    private const int MaxPgoGuardedClasses = 16, MaxPgoGuardedCallees = 8;

    private sealed class InterfaceCallStub
    {
        public required INamedTypeSymbol InterfaceSymbol { get; init; }
        public required LLVMValueRef Interface { get; init; }  // the interface's method table
        public required int Index { get; init; }
        public required IMethodSymbol Member { get; init; }
        public required LLVMTypeRef CalleeType { get; init; }  // the interface method's function type
        public required LLVMTypeRef Type { get; init; }        // CalleeType's parameters + the site cache
        public required LLVMValueRef Fn { get; init; }
    }

    private readonly Dictionary<(nint Interface, int Index, nint Type), InterfaceCallStub> _interfaceStubs = [];
    private readonly HashSet<nint> _externalInterfaceReceivers = [];

    /// <summary>
    /// The stub for calls to slot <paramref name="index"/> of <paramref name="itf"/> whose function type is
    /// <paramref name="calleeType"/>: call it with the call's arguments and the site's cache word appended.
    /// </summary>
    internal LoweredFunction InterfaceCallStubFor(INamedTypeSymbol itf, int index, IMethodSymbol member, LLVMTypeRef calleeType)
    {
        var unmapped = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));
        var mt = InterfaceMethodTable(itf);
        var key = (mt.Handle, index, calleeType.Handle);
        if (_interfaceStubs.TryGetValue(key, out var existing)) return new LoweredFunction(existing.Fn, existing.Type);
        var parameters = new LLVMTypeRef[Native.LLVMCountParamTypes(calleeType)];
        if (parameters.Length > 0) Native.LLVMGetParamTypes(calleeType, parameters);
        var type = Llvm.FunctionType(Native.LLVMGetReturnType(calleeType), [.. parameters, Llvm.Ptr]);
        var fn = Module.AddFunction($"csrt.istub.{_interfaceStubs.Count}", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "alwaysinline");
        Llvm.AddFunctionAttribute(fn, "uwtable", 2); // the implementations may throw (ADR 0005)
        _interfaceStubs[key] = new InterfaceCallStub { InterfaceSymbol = unmapped, Interface = mt, Index = index, Member = member, CalleeType = calleeType, Type = type, Fn = fn };
        return new LoweredFunction(fn, type);
    }

    /// <summary>
    /// Writes every stub's body. Runs when the method tables are finished: the constructed classes, boxed
    /// structs, builtin receivers, and the implementations of every dispatched interface slot are final.
    /// </summary>
    private void EmitInterfaceCallStubs()
    {
        if (_interfaceStubs.Count == 0) return;

        var nonExhaustive = new HashSet<nint>(_externalInterfaceReceivers);
        void MarkNonExhaustive(INamedTypeSymbol itf)
        {
            var key = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));
            if (_interfaceTables.TryGetValue(key, out var g)) nonExhaustive.Add(g.Handle);
        }
        foreach (var i in _arrayInterfaces) MarkNonExhaustive(i);
        foreach (var i in _stringInterfaces) MarkNonExhaustive(i);
        foreach (var i in _arraySlotTables.Keys) MarkNonExhaustive(i);
        foreach (var i in _stringSlotTables.Keys) MarkNonExhaustive(i);
        foreach (var k in _sharedTaggedArrayInterfaces.Keys) MarkNonExhaustive(k.Itf);
        foreach (var t in _builtinSlotTables) MarkNonExhaustive(t.Interface);
        foreach (var arr in _taggedArrays)
            foreach (var i in arr.Implemented) MarkNonExhaustive(i);
        if (_mdArrays.Count > 0 || _taggedArrays.Count > 0 || _arrayInterfaces.Count > 0 || _arraySlotTables.Count > 0)
            foreach (var i in Compilation.GetSpecialType(SpecialType.System_Array).AllInterfaces)
                if (!i.IsGenericType) MarkNonExhaustive(i);
        if (Compilation.GetTypeByMetadataName("System.IDisposable") is { } disposable)
            MarkNonExhaustive(disposable);

        // Per interface method table: constructed classes and boxed non-ref-like structs listing it,
        // with their first entry for it (matching csrt_interface_slots).
        var implementers = new Dictionary<nint, List<(LLVMValueRef Global, Func<int, LLVMValueRef> Resolve)>>();
        foreach (var table in _pendingMethodTables)
        {
            if (!IsConstructed(table.Layout)) continue;
            var seen = new HashSet<nint>();
            for (var j = 0; j < table.Interfaces.Count; j++)
            {
                var mt = MapInterfaceMethodTable(table.Interfaces[j].Interface).Handle;
                if (!seen.Add(mt)) continue;
                var entry = j;
                var t = table;
                if (!implementers.TryGetValue(mt, out var list)) implementers[mt] = list = [];
                list.Add((t.Global, index =>
                    index < t.Interfaces[entry].Members.Count && t.RequestedInterfaceSlots.Contains((entry, index))
                        ? ImplementationFor(t.Layout, t.Interfaces[entry].Members[index])
                        : default));
            }
        }
        foreach (var structTable in _pendingStructTables)
        {
            if (!structTable.Constructed || structTable.Layout.Type.IsRefLikeType) continue;
            var seen = new HashSet<nint>();
            for (var j = 0; j < structTable.Interfaces.Count; j++)
            {
                var mt = MapInterfaceMethodTable(structTable.Interfaces[j].Interface).Handle;
                if (!seen.Add(mt)) continue;
                var entry = j;
                var st = structTable;
                if (!implementers.TryGetValue(mt, out var list)) implementers[mt] = list = [];
                list.Add((st.Global, index =>
                    index < st.Interfaces[entry].Members.Count && st.RequestedInterfaceSlots.Contains((entry, index))
                        ? StructInterfaceSlotFunction(st.Layout.Type, st.Interfaces[entry].Members[index])
                        : default));
            }
        }

        var alwaysThrowsCache = new Dictionary<nint, bool>();
        var pgoCountCache = new Dictionary<nint, (bool Found, ulong Count)>();
        bool CachedAlwaysThrows(LLVMValueRef fn)
        {
            if (alwaysThrowsCache.TryGetValue(fn.Handle, out var throws)) return throws;
            return alwaysThrowsCache[fn.Handle] = AlwaysThrows(fn);
        }
        bool TryCachedPgoCount(LLVMValueRef fn, out ulong count)
        {
            if (pgoCountCache.TryGetValue(fn.Handle, out var entry)) { count = entry.Count; return entry.Found; }
            count = 0;
            var found = PgoProfile is { } prof
                && Native.TakeName(fn) is { Length: > 0 } cname
                && prof.TryGetFunctionCount(cname, out count);
            pgoCountCache[fn.Handle] = (found, count);
            return found;
        }
        var lookup = Runtime("csrt_interface_slots_cached", Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var optNoneKind = Native.LLVMGetEnumAttributeKindForName("optnone", 7);
        var alwaysInlineKind = Native.LLVMGetEnumAttributeKindForName("alwaysinline", 12);
        using var b = new IrBuilder(Llvm);
        foreach (var stub in _interfaceStubs.Values)
        {
            var count = (int)Native.LLVMCountParams(stub.Fn);
            var args = Enumerable.Range(0, count - 1).Select(i => stub.Fn.Param((uint)i)).ToArray();
            var self = args[0];
            var site = stub.Fn.Param((uint)(count - 1));
            var returnsVoid = Native.LLVMGetTypeKind(Native.LLVMGetReturnType(stub.CalleeType)) == LLVMTypeKind.Void;
            b.PositionAtEnd(b.AppendBlock(stub.Fn, "entry"));

            var (guards, exhaustive, hasProfileData) = GuardedImplementations(stub, implementers, nonExhaustive, TryCachedPgoCount);
            if (guards.Count == 0)
            {
                var result = CachedDispatch(b, stub, lookup, args, site);
                if (returnsVoid) b.RetVoid(); else b.Ret(result);
                continue;
            }

            var throwCallees = new HashSet<nint>();
            var calleeCounts = new Dictionary<nint, (LLVMValueRef Callee, int Count, ulong ProfileCount)>();
            foreach (var (_, callee) in guards)
            {
                if (calleeCounts.TryGetValue(callee.Handle, out var existing))
                    calleeCounts[callee.Handle] = (callee, existing.Count + 1, existing.ProfileCount);
                else
                {
                    ulong pcount = 0;
                    if (hasProfileData) TryCachedPgoCount(callee, out pcount);
                    calleeCounts[callee.Handle] = (callee, 1, pcount);
                    if (CachedAlwaysThrows(callee))
                    {
                        throwCallees.Add(callee.Handle);
                        if (Native.LLVMGetLinkage(callee) == LLVMLinkage.Internal
                            && Native.LLVMGetEnumAttributeAtIndex(callee, Native.FunctionAttributeIndex, optNoneKind).Handle == 0
                            && Native.LLVMGetEnumAttributeAtIndex(callee, Native.FunctionAttributeIndex, alwaysInlineKind).Handle == 0)
                            MarkColdForSize(callee);
                    }
                }
            }

            // Case 1: Exhaustive closed-world single callee — direct call, zero mt load/cmp/cache/slow stub.
            if (exhaustive && calleeCounts.Count == 1)
            {
                var direct = b.Call(stub.CalleeType, guards[0].Callee, args);
                if (returnsVoid) b.RetVoid(); else b.Ret(direct);
                continue;
            }

            // Reordering guards or pre-attaching !prof weights alters BPI inside LLVM's CFGMST while keeping
            // the same CFG hash, which scrambles pgo-instr-use counters. Renaming lets pgo-instr-use skip the
            // stub cleanly so callers keep their own counters and the stub keeps its exact profile weights.
            if (hasProfileData)
            {
                var pgoName = Native.TakeName(stub.Fn) + ".pgo";
                Native.LLVMSetValueName2(stub.Fn, pgoName, (nuint)System.Text.Encoding.UTF8.GetByteCount(pgoName));
            }

            ulong GuardWeight(LLVMValueRef callee)
            {
                var entry = calleeCounts[callee.Handle];
                return entry.ProfileCount == 0 ? 0 : Math.Max(1UL, entry.ProfileCount / (ulong)Math.Max(1, entry.Count));
            }
            var normalGuards = guards.Where(g => !throwCallees.Contains(g.Callee.Handle)).ToList();
            if (hasProfileData && normalGuards.Count > 1)
                normalGuards = [.. normalGuards.Select((g, idx) => (g, idx)).OrderByDescending(x => GuardWeight(x.g.Callee)).ThenBy(x => x.idx).Select(x => x.g)];
            var throwGuards = guards.Where(g => throwCallees.Contains(g.Callee.Handle)).ToList();
            var distinctThrowCount = throwCallees.Count;

            void SetGuardWeights(LLVMValueRef br, LLVMValueRef callee, int indexInList, List<(LLVMValueRef MethodTable, LLVMValueRef Callee)> list, bool tailIsCold, bool defaultIsThrowFlag, ulong defaultWeight = 0)
            {
                if (throwCallees.Contains(callee.Handle))
                    Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsUnlikely(trueIsCold: true));
                else if (hasProfileData)
                {
                    var hits = GuardWeight(callee);
                    var rest = defaultWeight;
                    for (var k = indexInList + 1; k < list.Count; k++)
                        if (!throwCallees.Contains(list[k].Callee.Handle)) rest += GuardWeight(list[k].Callee);
                    if (hits > 0 || rest > 0)
                        Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsRatio(hits, rest));
                    else if (tailIsCold)
                        Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsUnlikely(trueIsCold: false));
                }
                else if (defaultIsThrowFlag && indexInList == normalGuards.Count - 1)
                    Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsUnlikely(trueIsCold: false));
                else if (tailIsCold)
                    Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsUnlikely(trueIsCold: false));
            }

            var mt = b.Load(Llvm.Ptr, self, "mt");
            Facts.MethodTableLoad(mt);

            // Case 2: Exhaustive closed-world polymorphic dispatch — no slow path, site cache unused.
            if (exhaustive)
            {
                // Subcase 2a: Hot normal callee(s) inline, multiple throwing fallbacks outlined into a cold helper.
                if (normalGuards.Count >= 1 && distinctThrowCount >= 2)
                {
                    var calls = new Dictionary<nint, LLVMBasicBlockRef>();
                    var coldThrow = b.AppendBlock(stub.Fn, "cold.throw");
                    for (var i = 0; i < normalGuards.Count; i++)
                    {
                        var (methodTable, callee) = normalGuards[i];
                        var hit = GetOrCreateDirectBlock(stub, callee, args, returnsVoid, calls);
                        var isLast = i == normalGuards.Count - 1;
                        var next = isLast ? coldThrow : b.AppendBlock(stub.Fn, "next");
                        var br = b.CondBr(b.ICmp(LLVMIntPredicate.EQ, mt, methodTable), hit, next);
                        SetGuardWeights(br, callee, i, normalGuards, tailIsCold: isLast, defaultIsThrowFlag: true);
                        b.PositionAtEnd(next);
                    }
                    var throwHelper = EmitOutlinedThrowDispatch(stub, throwGuards, returnsVoid);
                    var thrown = b.Call(stub.CalleeType, throwHelper, args);
                    if (returnsVoid) b.RetVoid(); else b.Ret(thrown);
                    continue;
                }

                // Subcase 2b: Single throwing fallback (keep inline check for normal guards, cold fallthrough)
                // or dominant-callee fallthrough.
                LLVMValueRef defaultCallee;
                if (normalGuards.Count >= 1 && distinctThrowCount == 1)
                {
                    defaultCallee = throwGuards[0].Callee;
                }
                else
                {
                    defaultCallee = default;
                    var bestCount = -1;
                    var pickColdest = hasProfileData && normalGuards.Count > 2;
                    ulong bestProf = pickColdest ? ulong.MaxValue : 0;
                    var bestIsNormal = false;
                    foreach (var (handle, (callee, hits, pcount)) in calleeCounts)
                    {
                        var isNormal = !throwCallees.Contains(handle);
                        var better = (isNormal && !bestIsNormal)
                            || (isNormal == bestIsNormal && (hasProfileData && pcount != bestProf
                                ? (pickColdest ? pcount < bestProf : pcount > bestProf)
                                : hits >= bestCount));
                        if (better)
                        {
                            bestCount = hits;
                            bestProf = pcount;
                            bestIsNormal = isNormal;
                            defaultCallee = callee;
                        }
                    }
                }

                var ordered = normalGuards.Concat(throwGuards).Where(g => g.Callee.Handle != defaultCallee.Handle).ToList();
                var defaultIsThrow = throwCallees.Contains(defaultCallee.Handle);
                var defaultWeight = !defaultIsThrow && hasProfileData ? calleeCounts[defaultCallee.Handle].ProfileCount : 0;
                var calls2 = new Dictionary<nint, LLVMBasicBlockRef>();
                for (var i = 0; i < ordered.Count; i++)
                {
                    var (methodTable, callee) = ordered[i];
                    var hit = GetOrCreateDirectBlock(stub, callee, args, returnsVoid, calls2);
                    var next = b.AppendBlock(stub.Fn, "next");
                    var br = b.CondBr(b.ICmp(LLVMIntPredicate.EQ, mt, methodTable), hit, next);
                    SetGuardWeights(br, callee, i, ordered, tailIsCold: false, defaultIsThrowFlag: defaultIsThrow, defaultWeight: defaultWeight);
                    b.PositionAtEnd(next);
                }
                var fallback = b.Call(stub.CalleeType, defaultCallee, args);
                if (returnsVoid) b.RetVoid(); else b.Ret(fallback);
                continue;
            }

            // Case 3: Non-exhaustive guarded dispatch — non-throwing guards first, cold out-of-line cache fallback.
            {
                var ordered = normalGuards.Concat(throwGuards).ToList();
                var calls = new Dictionary<nint, LLVMBasicBlockRef>();
                for (var i = 0; i < ordered.Count; i++)
                {
                    var (methodTable, callee) = ordered[i];
                    var hit = GetOrCreateDirectBlock(stub, callee, args, returnsVoid, calls);
                    var next = b.AppendBlock(stub.Fn, "next");
                    var br = b.CondBr(b.ICmp(LLVMIntPredicate.EQ, mt, methodTable), hit, next);
                    SetGuardWeights(br, callee, i, ordered, tailIsCold: i == normalGuards.Count - 1, defaultIsThrowFlag: true);
                    b.PositionAtEnd(next);
                }
            }
            // With guards, the cached dispatch is out of line (and cold): inlined at every call site it made
            // the callers too large for LLVM to inline them in turn (Dictionary<string, int>'s Hash and
            // KeysEqual stopped being inlined into wordfreq's loop: +24 % executed instructions).
            var slow = Module.AddFunction($"csrt.istub.slow.{_interfaceSlowPaths++}", stub.Type);
            Native.LLVMSetLinkage(slow, LLVMLinkage.Internal);
            MarkColdForSize(slow);
            Llvm.AddFunctionAttribute(slow, "uwtable", 2);
            using (var sb = new IrBuilder(Llvm))
            {
                sb.PositionAtEnd(sb.AppendBlock(slow, "entry"));
                var slowArgs = Enumerable.Range(0, count - 1).Select(i => slow.Param((uint)i)).ToArray();
                var result = CachedDispatch(sb, stub, lookup, slowArgs, slow.Param((uint)(count - 1)));
                if (returnsVoid) sb.RetVoid(); else sb.Ret(result);
            }
            var viaSlow = b.Call(stub.Type, slow, [.. args, site]);
            if (returnsVoid) b.RetVoid(); else b.Ret(viaSlow);
        }
    }

    private LLVMBasicBlockRef GetOrCreateDirectBlock(
        InterfaceCallStub stub, LLVMValueRef callee, LLVMValueRef[] args, bool returnsVoid, Dictionary<nint, LLVMBasicBlockRef> calls)
    {
        if (calls.TryGetValue(callee.Handle, out var hit)) return hit;
        calls[callee.Handle] = hit = Native.LLVMAppendBasicBlockInContext(Llvm.Ref, stub.Fn, "direct");
        using var hb = new IrBuilder(Llvm);
        hb.PositionAtEnd(hit);
        var direct = hb.Call(stub.CalleeType, callee, args);
        if (returnsVoid) hb.RetVoid(); else hb.Ret(direct);
        return hit;
    }

    private LLVMValueRef EmitOutlinedThrowDispatch(
        InterfaceCallStub stub, List<(LLVMValueRef MethodTable, LLVMValueRef Callee)> throwGuards, bool returnsVoid)
    {
        var helper = Module.AddFunction($"csrt.istub.throw.{_interfaceSlowPaths++}", stub.CalleeType);
        Native.LLVMSetLinkage(helper, LLVMLinkage.Internal);
        MarkColdForSize(helper);
        Llvm.AddFunctionAttribute(helper, "uwtable", 2);
        var count = (int)Native.LLVMCountParams(helper);
        var args = Enumerable.Range(0, count).Select(i => helper.Param((uint)i)).ToArray();
        var defaultCallee = throwGuards[^1].Callee;
        using var hb = new IrBuilder(Llvm);
        hb.PositionAtEnd(hb.AppendBlock(helper, "entry"));
        var mt = hb.Load(Llvm.Ptr, args[0], "mt");
        Facts.MethodTableLoad(mt);
        var calls = new Dictionary<nint, LLVMBasicBlockRef>();
        foreach (var (methodTable, callee) in throwGuards)
        {
            if (callee.Handle == defaultCallee.Handle) continue;
            if (!calls.TryGetValue(callee.Handle, out var hit))
            {
                calls[callee.Handle] = hit = hb.AppendBlock(helper, "throw");
                using var tb = new IrBuilder(Llvm);
                tb.PositionAtEnd(hit);
                var res = tb.Call(stub.CalleeType, callee, args);
                if (returnsVoid) tb.RetVoid(); else tb.Ret(res);
            }
            var next = hb.AppendBlock(helper, "next");
            hb.CondBr(hb.ICmp(LLVMIntPredicate.EQ, mt, methodTable), hit, next);
            hb.PositionAtEnd(next);
        }
        var last = hb.Call(stub.CalleeType, defaultCallee, args);
        if (returnsVoid) hb.RetVoid(); else hb.Ret(last);
        return helper;
    }

    private static bool HasVariantTypeParameters(INamedTypeSymbol itf)
    {
        for (var cur = itf; cur is not null; cur = cur.ContainingType)
            if (cur.IsGenericType && cur.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None))
                return true;
        return false;
    }

    private static bool AlwaysThrows(LLVMValueRef fn)
    {
        if (Native.LLVMIsDeclaration(fn) != 0) return false;
        const int MaxBlocks = 32;
        var blocks = new List<LLVMBasicBlockRef>();
        var blockIndex = new Dictionary<nint, int>();
        var hasExit = false;
        for (var bb = Native.LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = Native.LLVMGetNextBasicBlock(bb))
        {
            if (blocks.Count >= MaxBlocks) return false;
            blockIndex[bb.Handle] = blocks.Count;
            blocks.Add(bb);
            var term = Native.LLVMGetBasicBlockTerminator(bb);
            if (term.IsNull) return false;
            var op = Native.LLVMGetInstructionOpcode(term);
            if (op == LLVMOpcode.Ret) return false;
            if (op is LLVMOpcode.Unreachable or LLVMOpcode.Resume) hasExit = true;
        }
        if (blocks.Count == 0 || !hasExit) return false;

        // Require an acyclic CFG so an infinite loop with a throw branch is not misclassified as always-throwing.
        var color = new byte[blocks.Count]; // 0 = unvisited, 1 = visiting, 2 = done
        bool IsAcyclic(int u)
        {
            color[u] = 1;
            var term = Native.LLVMGetBasicBlockTerminator(blocks[u]);
            var succCount = Native.LLVMGetNumSuccessors(term);
            for (uint s = 0; s < succCount; s++)
            {
                var succ = Native.LLVMGetSuccessor(term, s);
                if (!blockIndex.TryGetValue(succ.Handle, out var v) || color[v] == 1) return false;
                if (color[v] == 0 && !IsAcyclic(v)) return false;
            }
            color[u] = 2;
            return true;
        }
        return IsAcyclic(0);
    }

    private int _interfaceSlowPaths;

    /// <summary>A runtime built with -DCSRT_ALLOC_PROFILE (Toolchain's $CSHARPC_RUNTIME_CFLAGS) counts dispatches.</summary>
    private static readonly bool s_profilingRuntime =
        Environment.GetEnvironmentVariable("CSHARPC_RUNTIME_CFLAGS")?.Contains("CSRT_ALLOC_PROFILE", StringComparison.Ordinal) == true;

    /// <summary>
    /// The call through the receiver's interface map, found with the call site's cache. The cache's hit
    /// (csrt_interface_slots_cached's first test: word = method table | map index &lt;&lt; 48) is inline, so a
    /// monomorphic site makes no runtime call; a miss, or an empty word (0 matches no method table), calls
    /// the runtime, which scans the map and refills the word. Profiling runtimes count every dispatch
    /// there, so their builds always call it.
    /// </summary>
    private LLVMValueRef CachedDispatch(IrBuilder b, InterfaceCallStub stub, LoweredFunction lookup, LLVMValueRef[] args, LLVMValueRef site)
    {
        LLVMValueRef slots;
        if (s_profilingRuntime) slots = b.Call(lookup.Type, lookup.Fn, [args[0], stub.Interface, site]);
        else
        {
            var function = Native.LLVMGetBasicBlockParent(b.InsertBlock);
            var word = b.Load(Llvm.I64, site, "icache");
            Native.LLVMSetOrdering(word, LLVMAtomicOrdering.Monotonic);
            Native.LLVMSetAlignment(word, 8);
            var mt = b.Load(Llvm.Ptr, args[0], "mt");
            Facts.MethodTableLoad(mt);
            var mtBits = b.Cast(LLVMOpcode.PtrToInt, mt, Llvm.I64);
            var cached = b.BinOp(LLVMOpcode.And, word, Llvm.ConstInt(Llvm.I64, (1L << 48) - 1));
            var hit = b.AppendBlock(function, "icache.hit");
            var miss = b.AppendBlock(function, "icache.miss");
            var done = b.AppendBlock(function, "icache.done");
            var br = b.CondBr(b.ICmp(LLVMIntPredicate.EQ, cached, mtBits), hit, miss);
            Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsUnlikely(trueIsCold: false));
            b.PositionAtEnd(hit);
            var map = b.Load(Llvm.Ptr, b.StructGep(Types.MethodTableHeader, mt, 4), "imap");
            Facts.InvariantLoad(map);
            var index = b.BinOp(LLVMOpcode.LShr, word, Llvm.ConstInt(Llvm.I64, 48));
            var entry = b.InBoundsGep(Llvm.Struct(Llvm.Ptr, Llvm.Ptr), map, [index], "ientry");
            var fast = b.Load(Llvm.Ptr, b.StructGep(Llvm.Struct(Llvm.Ptr, Llvm.Ptr), entry, 1), "islots");
            Facts.InvariantLoad(fast);
            b.Br(done);
            b.PositionAtEnd(miss);
            var slow = b.Call(lookup.Type, lookup.Fn, [args[0], stub.Interface, site]);
            b.Br(done);
            b.PositionAtEnd(done);
            slots = b.Phi(Llvm.Ptr, "slots");
            IrBuilder.AddIncoming(slots, fast, hit);
            IrBuilder.AddIncoming(slots, slow, miss);
        }
        var slot = b.InBoundsGep(Llvm.I8, slots, [Llvm.ConstInt(Llvm.I64, (long)((ulong)stub.Index * Types.PointerSize))], "islot");
        var fn = b.Load(Llvm.Ptr, slot, "ifn");
        Facts.InvariantLoad(fn);
        return b.Call(stub.CalleeType, fn, args);
    }

    /// <summary>
    /// (method table, implementation) for each constructed class or boxed struct implementing the stub's
    /// interface, when there are at most MaxGuardedClasses (with at most MaxGuardedCallees distinct
    /// implementations) and each slot holds a function of the call's type; else none. Also reports whether
    /// that set is exhaustive (no runtime/builtin, variant, or IDynamicInterfaceCastable receivers possible).
    /// </summary>
    private delegate bool PgoCountLookup(LLVMValueRef fn, out ulong count);

    private (List<(LLVMValueRef MethodTable, LLVMValueRef Callee)> Guards, bool Exhaustive, bool HasProfileData) GuardedImplementations(
        InterfaceCallStub stub,
        Dictionary<nint, List<(LLVMValueRef Global, Func<int, LLVMValueRef> Resolve)>> implementers,
        HashSet<nint> nonExhaustive,
        PgoCountLookup tryGetPgoCount)
    {
        if (!implementers.TryGetValue(stub.Interface.Handle, out var tables)) return ([], false, false);
        var maxClasses = PgoProfile is not null ? MaxPgoGuardedClasses : MaxGuardedClasses;
        var maxCallees = PgoProfile is not null ? MaxPgoGuardedCallees : MaxGuardedCallees;
        if (tables.Count > maxClasses) return ([], false, false);
        List<(LLVMValueRef, LLVMValueRef)> guards = [];
        var callees = new HashSet<nint>();
        var hasProfileData = false;
        var hasHotProfile = false;
        foreach (var (mtGlobal, resolve) in tables)
        {
            var callee = resolve(stub.Index);
            if (callee.IsNull || Native.LLVMIsAFunction(callee).IsNull || Native.LLVMGlobalGetValueType(callee).Handle != stub.CalleeType.Handle) return ([], false, false);
            guards.Add((mtGlobal, callee));
            if (callees.Add(callee.Handle) && callees.Count > maxCallees) return ([], false, false);
            if (PgoProfile is { } prof && tryGetPgoCount(callee, out var pc) && pc > 0)
            {
                hasProfileData = true;
                if (prof.IsHot(pc)) hasHotProfile = true;
            }
        }
        // Only lift static caps above 8/4 when profile data shows the site is genuinely hot.
        if ((tables.Count > MaxGuardedClasses || callees.Count > MaxGuardedCallees) && !hasHotProfile)
            return ([], false, false);
        var exhaustive = !_dynamicCastableTriggered
            && _pendingDynamicImplTables.Count == 0
            && !nonExhaustive.Contains(stub.Interface.Handle)
            && !HasVariantTypeParameters(stub.InterfaceSymbol);
        return (guards, exhaustive, hasProfileData);
    }
}
