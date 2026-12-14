using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// How a host enters the program (docs/04-runtime.md, "Native hosting"), with NativeAOT's ILC options:
/// <c>--nativelib</c> builds a library (no <c>main</c>; a Main is not needed); <c>--splitinit</c> names the program's entry
/// <c>__managed__Main</c> for a host's <c>main</c> to call; <c>--generateunmanagedentrypoints:A[,HIDDEN]</c>
/// names assemblies whose <c>[UnmanagedCallersOnly(EntryPoint = "X")]</c> methods become symbols <c>X</c> (a library's own
/// assembly always does, as ILC's input module).
/// </summary>
public sealed record NativeHosting
{
    public static readonly NativeHosting None = new();

    /// <summary>--nativelib (MSBuild NativeLib=Shared|Static): a library entered through its exports.</summary>
    public bool NativeLib { get; init; }

    /// <summary>
    /// --splitinit (MSBuild CustomNativeMain=true): the host owns <c>main</c>; the program's is <c>__managed__Main(argc, argv)</c>,
    /// which initializes the runtime (unless an export already did), runs Main and returns its exit code.
    /// </summary>
    public bool SplitInit { get; init; }

    /// <summary>--generateunmanagedentrypoints:&lt;assembly&gt;[,HIDDEN] (MSBuild item UnmanagedEntryPointsAssembly), in order.</summary>
    public IReadOnlyList<(string Assembly, bool Hidden)> EntryPointAssemblies { get; init; } = [];
}

/// <summary>A generated export: the symbol, hidden (not in the dynamic symbol table) or default visibility.</summary>
public sealed record NativeExport(string Name, bool Hidden, IMethodSymbol Method);

/// <summary>
/// The host contract (#294): [UnmanagedCallersOnly(EntryPoint)] exports and the runtime initialization they share.
///   - An export is a global function named by EntryPoint with the method's C ABI (the entry thunk's signature,
///     <see cref="NativeEntryThunk"/>): it initializes the runtime if nothing has yet, registers a host thread with the
///     collector on its first entry, then calls the method — NativeAOT's reverse P/Invoke prolog.
///   - When anything can enter besides <c>main</c> (exports, a library), the runtime's initialization (csrt, type
///     registrations, static and module initializers) is the function <c>csharpc.runtime.init.body</c>, run once through
///     <c>csharpc.runtime.init(argc, argv)</c> (csrt_init_once); <c>main</c> calls it too. Otherwise <c>main</c> holds it,
///     as before: a program without exports is unchanged.
/// </summary>
public sealed partial class ModuleCodeGen
{
    public NativeHosting Hosting { get; init; } = NativeHosting.None;

    private readonly List<NativeExport> _nativeExports = [];

    /// <summary>The exports of this program (Driver: kept through runtime LTO and the linker, listed in the exports file).</summary>
    public IReadOnlyList<NativeExport> NativeExports => _nativeExports;

    /// <summary><c>csharpc.runtime.init(i32 argc, ptr argv)</c>, once the initialization is its own function.</summary>
    private LoweredFunction _runtimeInit;

    /// <summary>The initialization runs on its own (guarded) rather than at the top of <c>main</c>.</summary>
    private bool SeparateRuntimeInit => Hosting.NativeLib || Hosting.SplitInit || _nativeExports.Count > 0;

    /// <summary>The program's entry symbol: <c>main</c>, or <c>__managed__Main</c> under --splitinit (NativeAOT's name).</summary>
    public const string ManagedMainSymbol = "__managed__Main";

    /// <summary>Symbols a host calls besides the exports (Driver: kept like them): __managed__Main when there is one.</summary>
    public IReadOnlyList<string> HostEntrySymbols => _emittedManagedMain ? [ManagedMainSymbol] : [];

    private bool _emittedManagedMain;

    /// <summary>
    /// The assembly a method's [UnmanagedCallersOnly] export belongs to, by simple name: an IL assembly's, or for the
    /// program's sources, the project (ProgramAssembly) whose files hold it.
    /// </summary>
    private string ExportAssemblyName(IMethodSymbol method)
    {
        if (Il.OwnerOf(method.OriginalDefinition) is { } owner) return owner.Name;
        var path = method.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath;
        var unit = ProgramAssemblies.Count > 1 && path is not null ? ProgramAssemblies.FirstOrDefault(a => a.Files.Contains(Path.GetFullPath(path))) : null;
        unit ??= ProgramAssemblies.FirstOrDefault(a => a.IsRoot);
        return unit is { IsRoot: false } ? unit.Name : Compilation.AssemblyName ?? unit?.Name ?? "";
    }

    /// <summary>The program's root assembly: a library's input module, whose entry points ILC always generates.</summary>
    private string RootAssemblyName => MainIl?.Name ?? Compilation.AssemblyName ?? ProgramAssemblies.FirstOrDefault(a => a.IsRoot)?.Name ?? "";

    private static string? EntryPointName(IMethodSymbol method) =>
        method.GetAttributes().FirstOrDefault(a => a.AttributeClass is { Name: "UnmanagedCallersOnlyAttribute" } c
                && c.ContainingNamespace?.ToDisplayString() == "System.Runtime.InteropServices")
            ?.NamedArguments.FirstOrDefault(n => n.Key == "EntryPoint").Value.Value as string;

    /// <summary>
    /// Finds the exports (ILC's UnmanagedEntryPointsRootProvider): every [UnmanagedCallersOnly] method with an EntryPoint in the
    /// assemblies named by --generateunmanagedentrypoints, and in the program's own assembly when it is a library. Each is
    /// a root: lowered even when nothing in the program calls it.
    /// </summary>
    private void CollectNativeExports()
    {
        Dictionary<string, bool> assemblies = new(StringComparer.OrdinalIgnoreCase);
        if (Hosting.NativeLib) assemblies[RootAssemblyName] = false;
        foreach (var (name, hidden) in Hosting.EntryPointAssemblies)
            assemblies[name] = assemblies.TryGetValue(name, out var before) ? before && hidden : hidden;
        if (assemblies.Count == 0) return;

        List<IMethodSymbol> candidates = [];
        foreach (var type in _userTypes)
            if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly) && !CoreLib.IsCoreLib(type))
                candidates.AddRange(type.GetMembers().OfType<IMethodSymbol>().Where(m => EntryPointName(m) is not null));
        foreach (var assembly in Il.Assemblies)
            if (!assembly.IsCoreLib && assemblies.ContainsKey(assembly.Name))
                foreach (var type in AllTypes(assembly.Symbol.GlobalNamespace))
                    if (!IsShadowedIlType(type))
                        candidates.AddRange(type.GetMembers().OfType<IMethodSymbol>().Where(m => EntryPointName(m) is not null));

        Dictionary<string, IMethodSymbol> byName = new(StringComparer.Ordinal);
        foreach (var method in candidates)
        {
            if (!assemblies.TryGetValue(ExportAssemblyName(method), out var hidden)) continue;
            var name = EntryPointName(method)!;
            Guard(method, () =>
            {
                if (!method.IsStatic || method.IsGenericMethod || TypeSubstitution.IsGenericContext(method.ContainingType))
                    throw new CompileError("CSLLVM0011", $"[UnmanagedCallersOnly(EntryPoint = \"{name}\")] '{method.ToDisplayString()}' must be a static, non-generic method of a non-generic type", method.Locations.FirstOrDefault());
                if (name.Length == 0 || name.Any(c => c is '\0' or ' ' or '\t' or '\n' or '\r'))
                    throw new CompileError("CSLLVM0011", $"[UnmanagedCallersOnly(EntryPoint = \"{name}\")] '{method.ToDisplayString()}': not a valid symbol name", method.Locations.FirstOrDefault());
                if (byName.TryGetValue(name, out var first))
                    throw new CompileError("CSLLVM0011", $"two [UnmanagedCallersOnly] methods export the symbol '{name}': '{first.ToDisplayString()}' and '{method.ToDisplayString()}'", method.Locations.FirstOrDefault());
                byName[name] = method;
                _nativeExports.Add(new NativeExport(name, hidden, method));
                GetFunction(method);
            });
        }

        static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
        {
            foreach (var member in ns.GetMembers())
                if (member is INamespaceSymbol inner) foreach (var t in AllTypes(inner)) yield return t;
                else if (member is INamedTypeSymbol type) foreach (var t in Nested(type)) yield return t;
        }
        static IEnumerable<INamedTypeSymbol> Nested(INamedTypeSymbol type)
        {
            yield return type;
            foreach (var inner in type.GetTypeMembers()) foreach (var t in Nested(inner)) yield return t;
        }
    }

    /// <summary>
    /// <c>csharpc.runtime.init(argc, argv)</c>: runs <paramref name="body"/> once (csrt_init_once, src/runtime/csrt.c). The
    /// state is checked inline first, so an export pays one load once the runtime is up. argc &lt; 0: an export entered first.
    /// </summary>
    private void EmitRuntimeInitGuard(LLVMValueRef body)
    {
        var type = Llvm.FunctionType(Llvm.Void, Llvm.I32, Llvm.Ptr);
        var guard = Module.AddFunction("csharpc.runtime.init", type);
        Native.LLVMSetLinkage(guard, LLVMLinkage.Internal);
        _runtimeInit = new LoweredFunction(guard, type);
        var state = Module.AddGlobal("csharpc.runtime.state", Llvm.I32, LlvmContext.Null(Llvm.I32), linkage: LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        var entry = b.AppendBlock(guard, "entry");
        var slow = b.AppendBlock(guard, "init");
        var done = b.AppendBlock(guard, "done");
        b.PositionAtEnd(entry);
        var current = b.Load(Llvm.I32, state);
        Native.LLVMSetOrdering(current, LLVMAtomicOrdering.Acquire);
        Native.LLVMSetAlignment(current, 4);
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, current, Llvm.ConstInt(Llvm.I32, 2)), done, slow);
        b.PositionAtEnd(slow);
        var once = Runtime("csrt_init_once", Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.Ptr);
        b.Call(once.Type, once.Fn, [state, body, guard.Param(0), guard.Param(1)]);
        b.Br(done);
        b.PositionAtEnd(done);
        b.RetVoid();
    }

    /// <summary>
    /// The export functions, once the methods are lowered: <c>X(native args) { init; attach thread; return thunk(args); }</c>
    /// with the entry thunk's C signature and ABI attributes (sret, byval, extensions), external linkage, default or hidden
    /// visibility. The thunk itself stays internal: <c>&amp;M</c> in the program needs no initialization check.
    /// </summary>
    private void EmitNativeExports()
    {
        // No runtime init: emitting main failed, and that error is already reported. Each export calls the init first, and a call
        // through its null function would crash LLVM before the diagnostic is printed.
        if (_runtimeInit.Fn.IsNull) return;
        foreach (var export in _nativeExports)
            Guard(export.Method, () =>
            {
                var target = GetFunction(export.Method);
                var inner = NativeEntryThunk(export.Method, target);
                var shape = NativeShapeOf(export.Method.OriginalDefinition);
                var type = Native.LLVMGlobalGetValueType(inner);
                if (!Module.GetFunction(export.Name).IsNull || !Native.LLVMGetNamedGlobal(Module.Ref, export.Name).IsNull)
                    throw new CompileError("CSLLVM0011", $"[UnmanagedCallersOnly(EntryPoint = \"{export.Name}\")] '{export.Method.ToDisplayString()}': the symbol '{export.Name}' is already defined by csharpc's output", export.Method.Locations.FirstOrDefault());
                var fn = Module.AddFunction(export.Name, type);
                if (export.Hidden) Native.LLVMSetVisibility(fn, Native.HiddenVisibility);
                List<(uint Index, LLVMAttributeRef Attribute)> attributes = shape is null ? NativeExtensionAttributes(export.Method) : NativeAttributes(shape, export.Method);
                foreach (var (index, attribute) in attributes) Native.LLVMAddAttributeAtIndex(fn, index, attribute);
                using var b = new IrBuilder(Llvm);
                b.MayThrow = MayThrowDelegate;
                b.PositionAtEnd(b.AppendBlock(fn, "entry"));
                var (fencePad, wasmBarrier) = BeginNativeExceptionFence(b, fn);
                b.Call(_runtimeInit.Type, _runtimeInit.Fn, [Llvm.ConstInt(Llvm.I32, -1), LlvmContext.Null(Llvm.Ptr)]);
                EmitNativeThreadAttach(b);
                var parameters = Native.LLVMCountParams(fn);
                var args = new LLVMValueRef[parameters];
                for (uint i = 0; i < parameters; i++) args[i] = fn.Param(i);
                var call = b.Call(type, inner, args);
                foreach (var (index, attribute) in attributes) Native.LLVMAddCallSiteAttribute(call, index, attribute);
                EndNativeExceptionFenceNormal(b, wasmBarrier);
                if (Native.LLVMGetReturnType(type) == Llvm.Void) b.RetVoid();
                else b.Ret(call);
                EmitNativeExceptionFencePad(b, fencePad, wasmBarrier);
            });
    }
}
