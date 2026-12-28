using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Classes deriving from System.Threading.WaitHandle (#552; .NET's ProcessWaitHandle, user handles). A wait handle is csrt's event
/// object (src/runtime/threads.c, csrt_Event): a derived class is laid out over that struct, with its own fields after it, and a
/// method table chained to csrt_WaitHandle_MT. The base constructor makes it an alias without a handle (csrt_wait_handle_init):
/// WaitHandle's members (WaitOne, WaitAny/WaitAll, RegisterWaitForSingleObject) then go to the event its SafeWaitHandle names, and
/// throw as .NET does while it has none. Its vtable is the runtime's: slot 3 IDisposable.Dispose (Dispose(true) through slot 4),
/// slot 4 the protected virtual Dispose(bool) a derived class overrides, whose base implementation closes the SafeWaitHandle.
/// WaitHandle's other virtual members (WaitOne, Close, SafeWaitHandle, Handle) are the runtime's and can't be overridden yet.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int WaitHandleDisposeSlot = 3, WaitHandleDisposeBoolSlot = 4;

    public static bool IsRuntimeWaitHandleBase(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "WaitHandle", ContainingType: null, ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } };

    private ClassLayout GetWaitHandleLayout(INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        if (_layouts.TryGetValue(type, out var existing)) return existing;
        var structType = Llvm.NamedStruct("class." + Mangler.MetadataName(type));
        // csrt_Event: { mt, mutex, cond, count, max, initial, kind, flags, recursion, abandoned, refs, scope, lock_fd, owner, next_owned,
        // target, next_named, name }.
        LLVMTypeRef[] fields = [Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32,
            Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr];
        LlvmContext.SetBody(structType, fields);
        var layout = new ClassLayout { Type = type, InstanceType = structType, Base = null, IsLibrary = true };
        layout.Elements.AddRange(fields);
        layout.InstanceSize = Types.Target.SizeOf(structType);
        AddObjectSlots(layout);
        layout.VTable.Add(null);
        layout.VTable.Add(null);
        layout.RuntimeSlots[WaitHandleDisposeSlot] = "csrt_wait_handle_dispose";
        layout.RuntimeSlots[WaitHandleDisposeBoolSlot] = "csrt_wait_handle_dispose_bool";
        var disposeBool = type.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1);
        if (disposeBool is not null) layout.SlotOf[disposeBool.OriginalDefinition] = WaitHandleDisposeBoolSlot;
        layout.MethodTable = ExternalGlobal("csrt_WaitHandle_MT");
        _pendingKnownLayoutMts.Enqueue((layout.MethodTable, layout.Type));
        MarkRuntimeHandle(layout.MethodTable);
        RecordLayout(type, layout);
        return layout;
    }

    /// <summary>An override of one of WaitHandle's virtual members other than Dispose(bool): the runtime implements them, an explicit diagnostic.</summary>
    internal static void RejectWaitHandleOverride(IMethodSymbol method)
    {
        for (var m = method.OverriddenMethod; m is not null; m = m.OverriddenMethod)
            if (IsRuntimeWaitHandleBase(m.ContainingType) && !(m.Name == "Dispose" && m.Parameters.Length == 1))
                throw CompileError.Unsupported($"overriding WaitHandle.{m.Name} (only Dispose(bool) can be overridden in a class deriving from WaitHandle)", method);
    }
}

public sealed partial class FunctionCodeGen
{
    /// <summary>`: base()` of a class deriving from WaitHandle: an alias without a handle (the allocation is zeroed).</summary>
    private LLVMValueRef EmitWaitHandleBaseConstructor(IInvocationOperation inv)
    {
        CallRuntime("csrt_wait_handle_init", L.Void, [L.Ptr], EmitValue(inv.Instance!));
        return default;
    }
}
