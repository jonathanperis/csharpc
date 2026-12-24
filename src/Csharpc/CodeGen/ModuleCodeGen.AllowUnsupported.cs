using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

// ======================================================================================
// --allow-unsupported: link anyway, throw where an unsupported construct is reached (#295)
// ======================================================================================
//
// A porting aid, never the default. A method whose lowering fails with a "not supported by csharpc
// yet" diagnostic becomes a stub that throws NotSupportedException with the diagnostic's exact text
// (catchable, at the point the program first calls the method), and the diagnostic is reported as a
// warning with the same code and text instead of failing the build. The granularity is the method:
// the stub replaces the whole function, so nothing of a half-lowered body survives, and what the
// failed lowering left elsewhere (a filter function declared but never given a body, a block without
// a terminator) is repaired the same way before the module is verified. Failures that are not about
// one method (a type's layout, a method table, a dynamic site) stay errors, and so does a stub in
// place of the entry point: a program that can only throw is not linked.
//
// With the flag off none of this runs: failed methods are stubs that abort, reachable ones errors
// (ModuleCodeGen.Il.cs, "Methods that could not be compiled").

public sealed partial class ModuleCodeGen
{
    /// <summary>--allow-unsupported (MSBuild: CsharpcAllowUnsupported=true).</summary>
    public bool AllowUnsupported { get; init; }

    /// <summary>The errors --allow-unsupported turned into throwing stubs; the driver prints them as warnings and counts them.</summary>
    public List<CompileError> ConvertedErrors { get; } = [];

    /// <summary>
    /// The exception the stubs throw is described before any method table is closed: a stub can be made as late as the
    /// repair pass, when creating a new method table would be too late.
    /// </summary>
    private void PrepareUnsupportedStubs()
    {
        if (!AllowUnsupported) return;
        GetLayout(Compilation.GetTypeByMetadataName("System.NotSupportedException")!);
    }

    private bool IsProgramEntryPoint(IMethodSymbol method) =>
        ProgramEntryPoint is { } entry && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, entry.OriginalDefinition);

    /// <summary>The link is refused rather than produce a program whose Main can only throw.</summary>
    private static CompileError EntryPointStubError(IMethodSymbol entry, string message, Location? location) =>
        new("CSLLVM0010", $"--allow-unsupported cannot link this program: its entry point '{entry}' would be a stub that throws ({message})", location);

    /// <summary>An error raised for a library location, moved to <paramref name="symbol"/>'s source (as Guard reports it).</summary>
    private static CompileError AtSymbol(CompileError error, ISymbol symbol) =>
        error.Location is not { IsInSource: true } && symbol.Locations.FirstOrDefault() is { IsInSource: true } loc
            ? new CompileError(error.Id, error.Message, loc)
            : error;

    /// <summary>A method that is not the program's own (the corelib, an instantiation) failed: its function throws instead.</summary>
    private void ConvertFailedMethod(IMethodSymbol method, CompileError error)
    {
        error = AtSymbol(error, method);
        var old = _functions[method];
        ReplaceFunction(method, new LoweredFunction(ThrowingStub(old, error.Message), old.Type));
        ConvertedErrors.Add(error);
    }

    /// <summary>A failed lambda or local function: its function throws instead (the method around it is unaffected).</summary>
    private void EmitNestedFunctionOrStub(ClosureFunction function, IMethodSymbol symbol, TypeSubstitution subst)
    {
        if (!AllowUnsupported)
        {
            EmitNestedFunction(function, symbol, subst);
            return;
        }
        try { EmitNestedFunction(function, symbol, subst); }
        catch (CompileError error)
        {
            error = AtSymbol(error, symbol);
            var bySubst = _nestedFunctions[symbol.OriginalDefinition];
            var old = bySubst[subst.Key];
            bySubst[subst.Key] = new LoweredFunction(ThrowingStub(old, error.Message), old.Type);
            ConvertedErrors.Add(error);
        }
    }

    /// <summary>
    /// Replaces <paramref name="old"/> (its partial body included) by a function of the same name and type that throws
    /// NotSupportedException(<paramref name="message"/>); every use of the old one is redirected to it.
    /// </summary>
    private LLVMValueRef ThrowingStub(LoweredFunction old, string message, string exceptionTypeName = "System.NotSupportedException")
    {
        var name = Native.TakeName(old.Fn);
        var stub = Module.AddFunction(name + "$unsupported", old.Type);
        Native.LLVMSetLinkage(stub, Native.LLVMGetLinkage(old.Fn));
        EmitThrowingBody(stub, old.Type, message, exceptionTypeName);
        Native.LLVMReplaceAllUsesWith(old.Fn, stub);
        OnFunctionReplaced(old.Fn, stub);
        Native.LLVMDeleteFunction(old.Fn);
        Native.LLVMSetValueName2(stub, name, (nuint)System.Text.Encoding.UTF8.GetByteCount(name));
        return stub;
    }

    private void EmitThrowingBody(LLVMValueRef fn, LLVMTypeRef type, string message, string exceptionTypeName = "System.NotSupportedException")
    {
        MarkColdForSize(fn);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2); // it throws (ADR 0005)
        new FunctionCodeGen(this, null, new LoweredFunction(fn, type)).EmitThrowingFactory(message, exceptionTypeName);
    }

    /// <summary>
    /// After lowering, with --allow-unsupported: what a failed lowering left behind that is not a valid function — an
    /// internal function that was declared but never given a body (a failed method's exception filters), or a body with
    /// a block that has no terminator — becomes a throwing stub too, reported as a warning naming it. Returns how many.
    /// </summary>
    public int RepairFailedLowerings()
    {
        if (!AllowUnsupported || Errors.Count > 0) return 0; // (a build that fails anyway is not repaired)
        List<LLVMValueRef> declared = [], incomplete = [];
        for (var fn = Native.LLVMGetFirstFunction(Module.Ref); !fn.IsNull; fn = Native.LLVMGetNextFunction(fn))
        {
            var linkage = Native.LLVMGetLinkage(fn);
            if (Native.LLVMIsDeclaration(fn) != 0)
            {
                if (linkage is LLVMLinkage.Internal or LLVMLinkage.Private) declared.Add(fn);
                continue;
            }
            for (var block = Native.LLVMGetFirstBasicBlock(fn); !block.IsNull; block = Native.LLVMGetNextBasicBlock(block))
                if (Native.LLVMGetBasicBlockTerminator(block).IsNull) { incomplete.Add(fn); break; }
        }
        foreach (var fn in declared)
        {
            var name = Native.TakeName(fn);
            var message = $"not supported by csharpc yet: '{name}' was left without a body by a construct csharpc could not compile";
            EmitThrowingBody(fn, Native.LLVMGlobalGetValueType(fn), message);
            Warnings.Add(new CompileError("CSLLVM0010", message, null));
        }
        foreach (var fn in incomplete)
        {
            var name = Native.TakeName(fn);
            var message = $"not supported by csharpc yet: '{name}' was left incomplete by a construct csharpc could not compile";
            var stub = ThrowingStub(new LoweredFunction(fn, Native.LLVMGlobalGetValueType(fn)), message);
            foreach (var (method, lowered) in _functions.Where(f => f.Value.Fn == fn).ToList())
            {
                ReplaceFunction(method, lowered with { Fn = stub });
                if (IsProgramEntryPoint(method)) Errors.Add(EntryPointStubError(method, message, null));
            }
            Warnings.Add(new CompileError("CSLLVM0010", message, null));
        }
        return declared.Count + incomplete.Count;
    }
}
