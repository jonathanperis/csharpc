using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Module constructors (<c>&lt;Module&gt;..cctor</c>: C#'s [ModuleInitializer] methods) of every assembly, run at startup before
/// Main, as NativeAOT runs them (#294): an assembly's references before it, the program last. The JIT runs one lazily, when
/// its module is first touched; NativeAOT runs all of them eagerly in that order, which is what csharpc matches (NativeAOT
/// is the oracle where the two differ). Covered: the IL assemblies (package and app-local libraries, -r references, an IL
/// program), the source projects folded into the program (each project's initializers, in the same reference order), not
/// the shared framework's assemblies or csharpc's corelib.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private List<IlAssembly>? _moduleConstructorAssemblies;

    /// <summary>
    /// ILC's order (ModuleInitializerListNode): the modules in breadth-first order of their assembly references from the
    /// program, then passes over that list, each taking (in list order) every module whose references are all taken; a
    /// reference outside the set (the framework's) counts as taken, and a cycle takes the first module left.
    /// </summary>
    internal static List<T> InitializationOrder<T>(IEnumerable<T> roots, Func<T, IEnumerable<T>> references) where T : notnull
    {
        List<T> all = [];
        HashSet<T> seen = [];
        var queue = new Queue<T>();
        foreach (var root in roots)
        {
            if (!seen.Add(root)) continue;
            all.Add(root);
            queue.Enqueue(root);
            while (queue.TryDequeue(out var node))
                foreach (var reference in references(node))
                    if (seen.Add(reference)) { all.Add(reference); queue.Enqueue(reference); }
        }
        List<T> sorted = [];
        HashSet<T> marked = [];
        while (sorted.Count < all.Count)
        {
            var progress = false;
            foreach (var module in all)
                if (!marked.Contains(module) && references(module).All(marked.Contains))
                {
                    marked.Add(module);
                    sorted.Add(module);
                    progress = true;
                }
            if (!progress)
            {
                var victim = all.First(m => !marked.Contains(m));
                marked.Add(victim);
                sorted.Add(victim);
            }
        }
        return sorted;
    }

    /// <summary>The IL assemblies whose module constructors run, in ILC's order (an IL program normally last).</summary>
    private List<IlAssembly> ModuleConstructorAssemblies()
    {
        if (_moduleConstructorAssemblies is not null) return _moduleConstructorAssemblies;
        var upstream = Frontend.UpstreamSlice.ShippedAssemblies.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        var candidates = Il.Assemblies.Where(a => !a.IsCoreLib && !a.IsFramework && !upstream.Contains(Path.GetFullPath(a.Path))).ToList();
        Dictionary<string, IlAssembly> byName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var a in candidates) byName.TryAdd(a.Name, a);
        IEnumerable<IlAssembly> References(IlAssembly assembly)
        {
            foreach (var handle in assembly.Reader.AssemblyReferences)
                if (byName.TryGetValue(assembly.Reader.GetString(assembly.Reader.GetAssemblyReference(handle).Name), out var referenced) && referenced != assembly)
                    yield return referenced;
        }
        IEnumerable<IlAssembly> roots = MainIl is not null ? [MainIl, .. candidates] : candidates;
        return _moduleConstructorAssemblies = InitializationOrder(roots, References);
    }

    /// <summary>Lowers what the module constructors call (a module constructor csharpc can't run is reported when emitting it).</summary>
    private void LowerModuleConstructors()
    {
        foreach (var assembly in ModuleConstructorAssemblies())
        {
            List<IMethodSymbol> methods;
            try { methods = [.. assembly.ModuleConstructorMethods()]; }
            catch (IlException) { continue; }
            foreach (var method in methods) GetFunction(method);
        }
    }

    /// <summary>
    /// The source [ModuleInitializer]s (in csc's order within a project) grouped by project, referenced projects first and the
    /// root project last (<see cref="ProgramAssembly.InitOrder"/>).
    /// </summary>
    private List<IMethodSymbol> OrderSourceModuleInitializers(List<IMethodSymbol> initializers)
    {
        if (ProgramAssemblies.Count <= 1) return initializers;
        int OrderOf(IMethodSymbol method)
        {
            var path = method.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath;
            var unit = path is null ? null : ProgramAssemblies.FirstOrDefault(a => a.Files.Contains(Path.GetFullPath(path)));
            return (unit ?? ProgramAssemblies.FirstOrDefault(a => a.IsRoot))?.InitOrder ?? int.MaxValue;
        }
        return [.. initializers.Select((m, i) => (m, i)).OrderBy(p => OrderOf(p.m)).ThenBy(p => p.i).Select(p => p.m)];
    }

    /// <summary>Calls every module constructor: the IL assemblies', then the source projects' initializers, an IL program's last.</summary>
    private void EmitModuleConstructors(IrBuilder b, List<IMethodSymbol> sourceInitializers)
    {
        var assemblies = ModuleConstructorAssemblies();
        foreach (var assembly in assemblies.Where(a => a != MainIl)) EmitModuleConstructor(b, assembly);
        foreach (var initializer in sourceInitializers)
        {
            var function = GetFunction(initializer);
            b.Call(function.Type, function.Fn, []);
        }
        if (MainIl is not null) EmitModuleConstructor(b, MainIl);
    }

    private void EmitModuleConstructor(IrBuilder b, IlAssembly assembly)
    {
        List<IlAssembly.ModuleConstructorStep> steps;
        try { steps = assembly.ModuleConstructorSteps(); }
        catch (IlException e) { throw new CompileError("CSLLVM0001", "not supported by csharpc yet: " + e.Message, IlSyntax(assembly).Plain.GetLocation()); }
        foreach (var step in steps)
        {
            var target = GetFunction(step.Method);
            if (step.NewArgument is not { } constructor)
            {
                b.Call(target.Type, target.Fn, []);
                continue;
            }
            // newobj C::.ctor(); call M(C): the instance as a `new C()` allocates it (the constructor runs C's static
            // constructor when it has one, as everywhere else).
            var layout = GetLayout(constructor.ContainingType);
            NoteConstructed(layout.MethodTable);
            var size = Llvm.ConstInt(Llvm.I64, (long)layout.InstanceSize);
            LLVMValueRef instance;
            if (FinalizerThunk(layout.MethodTable) is { } finalizer)
            {
                var allocFinalizable = Runtime("csrt_alloc_finalizable", Llvm.Ptr, Llvm.Ptr, Llvm.I64, Llvm.Ptr);
                instance = b.Call(allocFinalizable.Type, allocFinalizable.Fn, [layout.MethodTable, size, finalizer]);
            }
            else
            {
                var alloc = Runtime("csrt_alloc", Llvm.Ptr, Llvm.Ptr, Llvm.I64);
                instance = b.Call(alloc.Type, alloc.Fn, [layout.MethodTable, size]);
            }
            var ctor = GetFunction(constructor);
            b.Call(ctor.Type, ctor.Fn, [instance]);
            b.Call(target.Type, target.Fn, [instance]);
        }
    }
}
