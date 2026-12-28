using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Guarded closed-world devirtualization for class virtual calls, matching
/// <see cref="EmitInterfaceCallStubs"/>: a virtual call site on a closed-world user class hierarchy
/// calls a per-(method-table, slot, function-type) stub whose body is emitted once all constructed
/// subclasses and slot implementations are known in <see cref="FinishMethodTables"/>.
///
/// When only one constructed subclass resolves the slot (RTA monomorphic), the stub becomes an
/// `alwaysinline` direct call. When a small set of constructed classes resolves to a small set of
/// distinct implementations, it becomes a guarded `mt == MT_k` dispatch chain calling those
/// targets directly, eliminating indirect branch predictor / BTB aliasing across code layouts and
/// allowing LLVM to inline small overrides and CSE `mt` across consecutive virtual calls.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int MaxGuardedVirtualClasses = 8, MaxGuardedVirtualCallees = 4, MaxGuardedCalleeInstructions = 64;
    private const int MaxPgoGuardedVirtualClasses = 16, MaxPgoGuardedVirtualCallees = 8;

    private sealed class VirtualCallStub
    {
        public required ClassLayout Layout { get; init; }
        public required int Slot { get; init; }
        public required LLVMTypeRef CalleeType { get; init; }
        public required LLVMValueRef Fn { get; init; }
    }

    private readonly Dictionary<(nint MethodTable, int Slot, nint Type), VirtualCallStub> _virtualStubs = [];

    /// <summary>
    /// True for types belonging to the program or non-framework user IL libraries, excluding CoreLib
    /// (source or precompiled), the CsharpcUpstream CoreLib slice, and shared-framework IL assemblies.
    /// </summary>
    internal bool IsUserCodeType(INamedTypeSymbol type)
    {
        var def = type.OriginalDefinition;
        if (CoreLib.IsCoreLib(def)) return false;
        if (SymbolEqualityComparer.Default.Equals(def.ContainingAssembly, Compilation.Assembly)) return true;
        return Il.OwnerOf(def) is { IsFramework: false, IsCoreLib: false } owner && owner.Name != "CsharpcUpstream";
    }

    internal bool IsUserCodeMethod(IMethodSymbol? method) =>
        method?.ContainingType is { } owner && IsUserCodeType(owner);

    /// <summary>
    /// Whether a virtual call statically targeting <paramref name="layout"/> can safely go through a
    /// closed-world virtual call stub (program/package class hierarchy with closed non-canonical layouts).
    /// CoreLib, CsharpcUpstream, and shared-framework IL hierarchies and callers stay on direct vtable dispatch
    /// so dead constant-folded framework subclasses (such as SymbolicRegexRunnerFactory) remain strippable
    /// by globaldce and BCL/crypto code avoids stub/inlining growth.
    /// </summary>
    internal bool CanUseVirtualStub(ClassLayout layout, IMethodSymbol? caller)
    {
        if (layout.IsLibrary || layout.MethodTable.IsNull || !IsUserType(layout.Type)) return false;
        if (IsCanonDependent(layout.Type) || TypeSubstitution.IsOpen(layout.Type)) return false;
        if (LibraryBaseOf(layout) is not null || IsMemberInfoHierarchy(layout)) return false;
        return IsUserCodeMethod(caller);
    }

    private bool IsMemberInfoHierarchy(ClassLayout layout)
    {
        for (var l = layout; l is not null; l = l.Base)
            if (IsType(CoreLib.Unmap(l.Type), "System.Reflection", "MemberInfo", arity: 0))
                return true;
        return false;
    }

    /// <summary>
    /// The stub for virtual calls to slot <paramref name="slot"/> on receivers statically typed as
    /// <paramref name="layout"/> with function signature <paramref name="calleeType"/>.
    /// </summary>
    internal LoweredFunction VirtualCallStubFor(ClassLayout layout, int slot, LLVMTypeRef calleeType)
    {
        var key = (layout.MethodTable.Handle, slot, calleeType.Handle);
        if (_virtualStubs.TryGetValue(key, out var existing)) return new LoweredFunction(existing.Fn, existing.CalleeType);
        var fn = Module.AddFunction($"csrt.vstub.{_virtualStubs.Count}", calleeType);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        _virtualStubs[key] = new VirtualCallStub { Layout = layout, Slot = slot, CalleeType = calleeType, Fn = fn };
        return new LoweredFunction(fn, calleeType);
    }

    /// <summary>
    /// Emits bodies for all virtual call stubs once every constructed class and dispatched slot has
    /// reached its fixed point in <see cref="FinishMethodTables"/>.
    /// </summary>
    private void EmitVirtualCallStubs()
    {
        if (_virtualStubs.Count == 0) return;

        var byBase = new Dictionary<ClassLayout, List<PendingMethodTable>>();
        foreach (var table in _pendingMethodTables)
        {
            if (!IsConstructed(table.Layout)) continue;
            for (var l = table.Layout; l is not null; l = l.Base)
            {
                if (!byBase.TryGetValue(l, out var list)) byBase[l] = list = [];
                list.Add(table);
            }
        }

        var pgoCountCache = new Dictionary<nint, (bool Found, ulong Count)>();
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
        using var b = new IrBuilder(Llvm);
        foreach (var stub in _virtualStubs.Values)
        {
            var count = (int)Native.LLVMCountParams(stub.Fn);
            var args = Enumerable.Range(0, count).Select(i => stub.Fn.Param((uint)i)).ToArray();
            var self = args[0];
            var returnsVoid = Native.LLVMGetTypeKind(Native.LLVMGetReturnType(stub.CalleeType)) == LLVMTypeKind.Void;
            b.PositionAtEnd(b.AppendBlock(stub.Fn, "entry"));

            void EmitVTableDispatch(LLVMValueRef mtVal)
            {
                var offset = Types.Target.SizeOf(Types.MethodTableHeader) + (ulong)stub.Slot * Types.PointerSize;
                var slotAddress = b.InBoundsGep(Llvm.I8, mtVal, [Llvm.ConstUInt(Llvm.I64, offset)], "slot");
                var fn = b.Load(Llvm.Ptr, slotAddress, "vfn");
                var result = b.Call(stub.CalleeType, fn, args);
                if (returnsVoid) b.RetVoid(); else b.Ret(result);
            }

            var isUserHierarchy = IsUserCodeType(stub.Layout.Type);
            var (guards, defaultCallee, distinctCallees, profileCounts) = GuardedVirtualImplementations(stub, byBase, TryCachedPgoCount);
            if (guards.Count == 0)
            {
                Llvm.AddFunctionAttribute(stub.Fn, "alwaysinline");
                var mt = b.Load(Llvm.Ptr, self, "mt");
                Facts.MethodTableLoad(mt);
                EmitVTableDispatch(mt);
                continue;
            }

            if (isUserHierarchy && distinctCallees == 1)
            {
                Llvm.AddFunctionAttribute(stub.Fn, "alwaysinline");
                var result = b.Call(stub.CalleeType, defaultCallee, args);
                if (returnsVoid) b.RetVoid(); else b.Ret(result);
                continue;
            }

            // Prevent pgo-instr-use from matching stale gen-time counters onto the PGO-reordered stub (see InterfaceStubs).
            if (profileCounts is not null)
            {
                var pgoName = Native.TakeName(stub.Fn) + ".pgo";
                Native.LLVMSetValueName2(stub.Fn, pgoName, (nuint)System.Text.Encoding.UTF8.GetByteCount(pgoName));
            }

            // Multi-target polymorphic stub (and any framework-base stub, whose _constructedLayouts set is
            // non-exhaustive because runtime/framework code may construct subclasses outside user code):
            // omit alwaysinline so LLVM's CGSCC inliner inlines tiny overrides into the stub and the stub
            // into hot loops without bloating large multi-caller functions.
            var mtGuard = b.Load(Llvm.Ptr, self, "mt");
            Facts.MethodTableLoad(mtGuard);
            var calls = new Dictionary<nint, LLVMBasicBlockRef>();
            static ulong PerMtWeight((ulong ProfileCount, int ClassCount) entry) =>
                entry.ProfileCount == 0 ? 0 : Math.Max(1UL, entry.ProfileCount / (ulong)Math.Max(1, entry.ClassCount));
            var guardList = isUserHierarchy ? guards.Where(g => g.Callee.Handle != defaultCallee.Handle).ToList() : guards;
            for (var i = 0; i < guardList.Count; i++)
            {
                var (methodTable, callee) = guardList[i];
                if (!calls.TryGetValue(callee.Handle, out var hit))
                {
                    calls[callee.Handle] = hit = b.AppendBlock(stub.Fn, "direct");
                    using var hb = new IrBuilder(Llvm);
                    hb.PositionAtEnd(hit);
                    var direct = hb.Call(stub.CalleeType, callee, args);
                    if (returnsVoid) hb.RetVoid(); else hb.Ret(direct);
                }
                var next = b.AppendBlock(stub.Fn, "next");
                var br = b.CondBr(b.ICmp(LLVMIntPredicate.EQ, mtGuard, methodTable), hit, next);
                if (profileCounts is not null)
                {
                    var hits = profileCounts.TryGetValue(callee.Handle, out var hEntry) ? PerMtWeight(hEntry) : 0;
                    var rest = isUserHierarchy && profileCounts.TryGetValue(defaultCallee.Handle, out var defEntry) ? defEntry.ProfileCount : 0;
                    for (var k = i + 1; k < guardList.Count; k++)
                        if (profileCounts.TryGetValue(guardList[k].Callee.Handle, out var rk)) rest += PerMtWeight(rk);
                    if (hits > 0 || rest > 0)
                        Native.LLVMSetMetadata(br, ProfMetadataKind, BranchWeightsRatio(hits, rest));
                }
                b.PositionAtEnd(next);
            }
            if (isUserHierarchy)
            {
                var fallbackResult = b.Call(stub.CalleeType, defaultCallee, args);
                if (returnsVoid) b.RetVoid(); else b.Ret(fallbackResult);
            }
            else
            {
                EmitVTableDispatch(mtGuard);
            }
        }
    }

    private (List<(LLVMValueRef MethodTable, LLVMValueRef Callee)> Guards, LLVMValueRef DefaultCallee, int DistinctCallees, Dictionary<nint, (ulong ProfileCount, int ClassCount)>? ProfileCounts)
        GuardedVirtualImplementations(VirtualCallStub stub, Dictionary<ClassLayout, List<PendingMethodTable>> byBase, PgoCountLookup tryGetPgoCount)
    {
        var isUserHierarchy = IsUserCodeType(stub.Layout.Type);
        var baseMaxClasses = isUserHierarchy ? MaxGuardedVirtualClasses : 4;
        var baseMaxCallees = isUserHierarchy ? MaxGuardedVirtualCallees : 2;
        var maxClasses = PgoProfile is not null ? (isUserHierarchy ? MaxPgoGuardedVirtualClasses : 8) : baseMaxClasses;
        var maxCallees = PgoProfile is not null ? (isUserHierarchy ? MaxPgoGuardedVirtualCallees : 4) : baseMaxCallees;
        if (!byBase.TryGetValue(stub.Layout, out var tables) || tables.Count == 0 || tables.Count > maxClasses)
            return ([], default, 0, null);

        List<(LLVMValueRef MethodTable, LLVMValueRef Callee)> guards = [];
        var calleeCounts = new Dictionary<nint, (LLVMValueRef Callee, int Count, ulong ProfileCount)>();
        var hasProfileData = false;
        var hasHotProfile = false;
        foreach (var table in tables)
        {
            if (stub.Slot >= table.Layout.VTable.Count || !table.RequestedSlots.Contains(stub.Slot))
                return ([], default, 0, null);
            var impl = table.Layout.VTable[stub.Slot];
            if (impl is null || impl.IsAbstract) return ([], default, 0, null);
            var callee = SlotFunction(impl);
            if (callee.IsNull || Native.LLVMIsAFunction(callee).IsNull || Native.LLVMGlobalGetValueType(callee).Handle != stub.CalleeType.Handle)
                return ([], default, 0, null);
            guards.Add((table.Global, callee));
            if (calleeCounts.TryGetValue(callee.Handle, out var existing))
                calleeCounts[callee.Handle] = (callee, existing.Count + 1, existing.ProfileCount);
            else
            {
                ulong pcount = 0;
                if (PgoProfile is { } prof && tryGetPgoCount(callee, out pcount) && pcount > 0)
                {
                    hasProfileData = true;
                    if (prof.IsHot(pcount)) hasHotProfile = true;
                }
                calleeCounts[callee.Handle] = (callee, 1, pcount);
            }
            if (calleeCounts.Count > maxCallees) return ([], default, 0, null);
        }

        if ((tables.Count > baseMaxClasses || calleeCounts.Count > baseMaxCallees) && !hasHotProfile)
            return ([], default, 0, null);

        if (calleeCounts.Count > 1)
        {
            foreach (var (callee, _, _) in calleeCounts.Values)
                if (!IsSmallCallee(callee, MaxGuardedCalleeInstructions))
                    return ([], default, 0, null);
        }

        Dictionary<nint, (ulong ProfileCount, int ClassCount)>? profileCounts = null;
        if (hasProfileData)
        {
            profileCounts = new Dictionary<nint, (ulong, int)>(calleeCounts.Count);
            foreach (var (handle, entry) in calleeCounts) profileCounts[handle] = (entry.ProfileCount, entry.Count);
            ulong PerMt((ulong ProfileCount, int ClassCount) e) => e.ProfileCount == 0 ? 0 : Math.Max(1UL, e.ProfileCount / (ulong)Math.Max(1, e.ClassCount));
            guards = [.. guards.Select((g, idx) => (g, idx)).OrderByDescending(x => PerMt(profileCounts[x.g.Callee.Handle])).ThenBy(x => x.idx).Select(x => x.g)];
        }

        LLVMValueRef defaultCallee = default;
        var bestCount = -1;
        var pickColdest = hasProfileData && isUserHierarchy && guards.Count > 2;
        ulong bestProf = pickColdest ? ulong.MaxValue : 0;
        foreach (var (_, callee) in guards)
        {
            var entry = calleeCounts[callee.Handle];
            var better = hasProfileData && entry.ProfileCount != bestProf
                ? (pickColdest ? entry.ProfileCount < bestProf : entry.ProfileCount > bestProf)
                : entry.Count >= bestCount;
            if (better)
            {
                bestCount = entry.Count;
                bestProf = entry.ProfileCount;
                defaultCallee = callee;
            }
        }
        return (guards, defaultCallee, calleeCounts.Count, profileCounts);
    }

    private static bool IsSmallCallee(LLVMValueRef fn, int limit)
    {
        if (Native.LLVMIsDeclaration(fn) != 0) return false;
        var count = 0;
        for (var bb = Native.LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = Native.LLVMGetNextBasicBlock(bb))
            for (var inst = Native.LLVMGetFirstInstruction(bb); !inst.IsNull; inst = Native.LLVMGetNextInstruction(inst))
                if (++count > limit) return false;
        return true;
    }
}
