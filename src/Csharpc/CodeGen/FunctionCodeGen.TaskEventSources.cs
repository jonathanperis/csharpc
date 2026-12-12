using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// The points where .NET's Task creates TplEventSource and AsyncProfilerEventSource (#455), on csharpc's runtime tasks: a call to
/// corelib/UpstreamTracing.cs's UpstreamTaskEventSources, emitted only when the program turns event sources on (EventSourceSupport=true).
/// Otherwise nothing is emitted, so a default build (NativeAOT's default) pays nothing. The corelib's own task members (Start, StartNew,
/// ContinueWith) call it behind CoreIntrinsics.EventSourcesOn, the same compile-time constant.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>
    /// UpstreamTaskEventSources.<paramref name="member"/>(<paramref name="args"/>) when event sources are on, in the program's code and the
    /// framework's (its IL, the upstream slice). csharpc's own corelib builds .NET's task members out of these same runtime calls (ContinueWith
    /// and Timer register awaiter continuations, Schedule queues with Task.Run), so there the member that .NET implements calls the hook itself,
    /// where .NET reads the log, and the calls it is built from do not.
    /// </summary>
    internal void TaskEventSources(string member, params LLVMValueRef[] args)
    {
        if (!_m.DefaultEventSourcesOn) return;
        if (_method is not null && IsCsharpcOwn(_method)) return;
        CallCoreLib("UpstreamTaskEventSources", member, args);
    }

    /// <summary>A member or type of csharpc's own corelib, not of the framework's IL it serves (the upstream slice).</summary>
    internal static bool IsCsharpcOwn(ISymbol symbol) =>
        CoreLib.IsCoreLib(symbol)
        && !symbol.Name.StartsWith("__Canon", StringComparison.Ordinal)
        && !((symbol as INamespaceSymbol ?? symbol.ContainingNamespace)?.ToDisplayString() ?? "").StartsWith(Frontend.UpstreamSlice.Prefix, StringComparison.Ordinal);
}
