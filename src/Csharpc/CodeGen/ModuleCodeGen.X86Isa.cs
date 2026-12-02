using Csharpc.Llvm;

namespace Csharpc.CodeGen;

public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<string, LoweredFunction> _featureHelpers = new(StringComparer.Ordinal);

    /// <summary>
    /// A small internal function compiled with one more target feature (<c>+aes</c>, <c>+gfni</c>...) than the module's CPU: the instructions of
    /// an instruction set NativeAOT tests at run time (FunctionCodeGen.X86Isa.cs). It is never inlined into code without the feature, so the
    /// rest of the program never uses that instruction set unguarded.
    /// </summary>
    internal LoweredFunction FeatureHelper(string name, string feature, LLVMTypeRef ret, LLVMTypeRef[] parameters, Action<IrBuilder, LLVMValueRef> body)
    {
        if (_featureHelpers.TryGetValue(name, out var existing)) return existing;
        var type = Llvm.FunctionType(ret, parameters);
        var fn = Module.AddFunction(name, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "nounwind");
        Llvm.AddFunctionAttribute(fn, "noinline");
        var features = Types.Target.Features;
        Llvm.AddStringFunctionAttribute(fn, "target-features", features.Length == 0 ? feature : features + "," + feature);
        using (var b = new IrBuilder(Llvm))
        {
            b.PositionAtEnd(b.AppendBlock(fn, "entry"));
            body(b, fn);
        }
        _noThrow.Add(fn.Handle);
        return _featureHelpers[name] = new LoweredFunction(fn, type);
    }
}
