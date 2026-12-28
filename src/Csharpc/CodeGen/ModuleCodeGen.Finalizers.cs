using Microsoft.CodeAnalysis;
using Csharpc.Llvm;

namespace Csharpc.CodeGen;

// Finalizers (~T()): a class whose chain declares one allocates its instances with csrt_alloc_finalizable, which
// registers the object with the collector (src/runtime/gc.c, "Finalizers"). The runtime calls one function per
// class, a thunk that runs the class chain's finalizers, most derived first (what the base-finalizer call csc puts
// in a destructor's finally block does).
public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<nint, ClassLayout> _layoutByMethodTable = [];
    private readonly Dictionary<nint, LLVMValueRef?> _finalizerThunks = [];

    /// <summary>The finalizers a class's instances run, most derived first (classes compiled by csharpc only).</summary>
    internal List<IMethodSymbol> FinalizerChain(ClassLayout layout)
    {
        var chain = new List<IMethodSymbol>();
        var calledByChild = false;
        // Walk ClassLayout.Base (already resolved through CoreLib.TryMap) rather than raw BaseType so
        // user/IL subclasses of shadowed CoreLib types (e.g. SafeHandle -> SafeHandleImpl) see shadow finalizers.
        for (ClassLayout? current = layout; current is not null && !current.IsLibrary && IsUserType(current.Type); current = current.Base)
        {
            var type = current.Type;
            var finalizer = type.GetMembers("Finalize").OfType<IMethodSymbol>().FirstOrDefault(m =>
                m is { IsStatic: false, ReturnsVoid: true, Parameters.IsEmpty: true, TypeParameters.IsEmpty: true }
                && (m.MethodKind == MethodKind.Destructor || m.IsOverride));
            if (finalizer is null) continue;
            // IL-compiled finalizers already end with `finally { base.Finalize(); }` emitted by csc, so the
            // immediate next finalizer in the chain is invoked by its derived IL finalizer. Roslyn source CFGs
            // omit that call, so keep walking to invoke any further base finalizer that a source base skips.
            if (!calledByChild) chain.Add(finalizer);
            calledByChild = IsIlMethod(finalizer);
        }
        return chain;
    }

    /// <summary>The function the runtime calls to finalize an instance of this class's method table, or null if it has no finalizer.</summary>
    internal LLVMValueRef? FinalizerThunk(LLVMValueRef methodTable)
    {
        if (!_layoutByMethodTable.TryGetValue(methodTable.Handle, out var layout)) return null;
        if (_finalizerThunks.TryGetValue(methodTable.Handle, out var existing)) return existing;
        var chain = FinalizerChain(layout);
        if (chain.Count == 0) return _finalizerThunks[methodTable.Handle] = null;
        var type = Llvm.FunctionType(Llvm.Void, Llvm.Ptr);
        var fn = Module.AddFunction("__csharpc_finalizers." + Mangler.TypeSymbol(layout.Type, "chain"), type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var self = Native.LLVMGetParam(fn, 0);
        foreach (var finalizer in chain)
        {
            var target = GetFunction(finalizer);
            b.Call(target.Type, target.Fn, [self]);
        }
        b.RetVoid();
        return _finalizerThunks[methodTable.Handle] = fn;
    }

    private const int CsrtMtTrackedReference = 1 << 17; // CSRT_MT_TRACKED_REFERENCE (src/runtime/csrt.h)

    /// <summary>
    /// ObjectiveCMarshal's "tracked reference with finalizer": the class or a base carries [ObjectiveCTrackedType]
    /// (inherited) and the class has a finalizer (ObjectiveCMarshal.CreateReferenceTrackingHandle requires both).
    /// </summary>
    private bool IsTrackedReference(ClassLayout layout)
    {
        if (layout.IsLibrary || FinalizerChain(layout).Count == 0) return false;
        for (INamedTypeSymbol? type = layout.Type; type is { SpecialType: not SpecialType.System_Object }; type = type.BaseType)
            if (HasAttribute(type, "System.Runtime.InteropServices.ObjectiveC", "ObjectiveCTrackedTypeAttribute"))
                return true;
        return false;
    }
}
