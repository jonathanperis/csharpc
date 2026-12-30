using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Csharpc.Frontend;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Csharpc.CodeGen;

partial class ModuleCodeGen
{
    public bool TrimmedReflection { get; init; }
}

/// <summary>
/// Stack-trace metadata (docs/adr/0012-stack-traces.md): what <c>Exception.StackTrace</c> prints for
/// each call site of the program's own code — the method, formatted like .NET's
/// <c>System.Diagnostics.StackTrace</c>, and the document and line the PDB maps the call to.
///
/// Names and lines come from the program as .NET's own build sees it: the user's sources are
/// emitted once with Roslyn (as `dotnet build` would) and the portable PDB is read back. Its
/// sequence points give the line of every statement exactly as the CLR reports it, and its methods
/// give the names Roslyn generates for lambdas, local functions and closure classes
/// (<c>Program.&lt;&gt;c.&lt;Main&gt;b__0_0()</c>), which depend on ordinals that are easy to get
/// subtly wrong by imitation.
///
/// Only programs that can observe a stack trace (<see cref="FindObservation"/>) pay for any of this.
/// </summary>
public sealed class StackTraceInfo
{
    private readonly SourceFileResolver _resolver;
    /// <summary>Non-hidden sequence points of every method, by PDB document; sorted by start.</summary>
    private readonly Dictionary<string, List<SequencePointSpan>> _points = new(StringComparer.Ordinal);
    /// <summary>Compiler-generated methods (lambdas, local functions), by document; sorted by first sequence point.</summary>
    private readonly Dictionary<string, List<(SequencePointSpan First, string Name, FrameFlags Flags, (string Name, string Type) Dmi)>> _synthesized = new(StringComparer.Ordinal);
    private readonly List<string> _methods = [];
    private readonly List<(string Name, string Type, string Assembly)> _dmi = [];
    private readonly Dictionary<string, int> _methodIndex = new(StringComparer.Ordinal);
    private readonly List<string> _files = [];
    private readonly Dictionary<string, int> _fileIndex = new(StringComparer.Ordinal);
    private readonly List<(int Method, int File, int Line)> _sites = [];
    private readonly Dictionary<(int, int, int), int> _siteIndex = [];
    private readonly Dictionary<ISymbol, int> _frameOf = new(SymbolEqualityComparer.Default);
    private int _envStackTraceFrame = -1;

    /// <summary>Release configuration (optimized IL): where CoreCLR reports some frames depends on it.</summary>
    public bool Release { get; }

    /// <summary>Frames print " in file:line N" (the build writes a PDB).</summary>
    private readonly bool _lines;
    /// <summary>Include parameter names in formatted signatures (CoreCLR keeps them; NativeAOT / --ilc omits them).</summary>
    private readonly bool _parameterNames;

    /// <summary>csc's /pathmap: "from=to" pairs separated by commas (a literal comma or '=' is doubled).</summary>
    private static System.Collections.Immutable.ImmutableArray<KeyValuePair<string, string>> ParsePathMap(string? pathMap)
    {
        if (string.IsNullOrEmpty(pathMap)) return [];
        var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        foreach (var pair in pathMap.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (pair.Split('=', 2) is [var from, var to] && from.Length > 0)
                builder.Add(new(from, to));
        return builder.ToImmutable();
    }

    /// <summary>False when the program could not be emitted: lines then come from syntax, lambda names are approximated.</summary>
    public bool HasPdb { get; }

    public List<CompileError> Warnings { get; } = [];

    private readonly record struct SequencePointSpan(int StartLine, int StartColumn, int EndLine, int EndColumn)
    {
        public bool Contains(SequencePointSpan other) =>
            (StartLine, StartColumn).CompareTo((other.StartLine, other.StartColumn)) <= 0
            && (EndLine, EndColumn).CompareTo((other.EndLine, other.EndColumn)) >= 0;
        public long Size => (EndLine - StartLine) * 100_000L + (EndColumn - StartColumn);
    }

    /// <param name="program">The user's program before csharpc's own rewrites (and with its corelib).</param>
    /// <param name="symbols">How .NET's build would compile it: optimized IL has other sequence points (and
    /// names), no PDB means frames without " in file:line N", PathMap rewrites the document paths.</param>
    public StackTraceInfo(CSharpCompilation program, DebugSymbolSettings symbols, bool lines = true, bool parameterNames = true)
    {
        Release = symbols.Optimize;
        _packagePdbs = symbols.PackagePdbs;
        _lines = lines && symbols.HasPdb;
        _parameterNames = parameterNames;
        var baseDirectory = program.SyntaxTrees.Select(t => t.FilePath).FirstOrDefault(Path.IsPathRooted) is { } first
            ? Path.GetDirectoryName(first) : null;
        // What csc does in `dotnet build`: #line paths are resolved against the file containing them,
        // and PathMap applies to every document path.
        _resolver = new SourceFileResolver([], baseDirectory, ParsePathMap(symbols.PathMap));
        var user = program.RemoveSyntaxTrees(program.SyntaxTrees.Where(RoslynFrontend.IsCoreLibTree));
        // The PDB needs each document's encoding (csharpc parses from strings): the same text as UTF-8.
        var trees = user.SyntaxTrees;
        if (trees.Any(t => t.Encoding is null))
        {
            var updated = new SyntaxTree[trees.Length];
            for (var i = 0; i < trees.Length; i++)
            {
                var tree = trees[i];
                updated[i] = tree.Encoding is null
                    ? tree.WithChangedText(SourceText.From(tree.GetText().ToString(), Encoding.UTF8))
                    : tree;
            }
            user = user.RemoveAllSyntaxTrees().AddSyntaxTrees(updated);
        }
        user = user.WithOptions(user.Options
            .WithOptimizationLevel(Release ? OptimizationLevel.Release : OptimizationLevel.Debug)
            .WithSourceReferenceResolver(_resolver));
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        string? failure;
        try
        {
            var result = user.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            failure = result.Success ? null : result.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error)?.ToString() ?? "emit failed";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            failure = e.Message;
            if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1") Console.Error.WriteLine($"[csharpc] emitting the program for its stack-trace metadata failed: {e}");
        }
        if (failure is not null)
        {
            Warnings.Add(new CompileError("CSLLVM0006",
                $"stack traces: the program could not be emitted as .NET would build it ({failure}), so lines are approximated and lambda frames are named '<lambda>'", null));
            return;
        }
        HasPdb = true;
        pe.Position = 0;
        pdb.Position = 0;
        ReadPdb(pe, pdb);
    }

    // ======================================================================================
    // Methods compiled from IL: names from their assembly's metadata, lines from its PDB
    // ======================================================================================

    /// <summary>What a frame's text depends on beyond its name (csrt_TraceSite.flags in src/runtime/eh.c).</summary>
    [Flags]
    public enum FrameFlags
    {
        None = 0,
        /// <summary>An async method's frame (a state machine's MoveNext, or runtime-async): .NET prints no
        /// "--- End of stack trace from previous location ---" after it.</summary>
        Async = 1,
        /// <summary>Not listed (System.Diagnostics.StackTrace.ShowInStackTrace): [StackTraceHidden] on the method or
        /// its declaring type, or [MethodImpl(AggressiveInlining)]; still listed as a trace's last frame.</summary>
        Hidden = 2,
        /// <summary>A call in tail position of optimized framework code (<see cref="TailCallFrame"/>): .NET's precompiled
        /// code makes it a jump, so the frame is gone by the time the callee throws (src/runtime/eh.c, TRACE_TAILCALL).</summary>
        TailCall = 8,
    }

    /// <summary>One IL assembly whose methods are frames: the program's own (`csharpc app.dll`), or a library.</summary>
    private sealed class IlModule(MetadataReader metadata)
    {
        public MetadataReader Metadata { get; } = metadata;
        /// <summary>Per method token: its sequence points (IL offset, document, start line; hidden ones as line -1), by offset.
        /// Empty when .NET would find no PDB for the assembly (frames without " in file:line N").</summary>
        public Dictionary<int, List<(int Offset, string? Document, int Line)>> Points { get; } = [];
        public Dictionary<int, int> Frames { get; } = [];
        public bool HasPdb { get; set; }
        /// <summary>State machine type → (kickoff method, an iterator: "+MoveNext()"), from the kickoffs' StateMachine attributes.</summary>
        public Dictionary<TypeDefinitionHandle, (MethodDefinitionHandle Kickoff, bool Iterator)>? StateMachines { get; set; }
    }

    private readonly Dictionary<Frontend.Il.IlAssembly, IlModule> _ilModules = [];
    /// <summary>The program's own assembly (`csharpc app.dll`), whose PDB says whether its build was optimized.</summary>
    private readonly Frontend.Il.IlAssembly? _mainIl;
    /// <summary>&lt;CopyDebugSymbolFilesFromPackages&gt;: the build copies package PDBs next to their assemblies.</summary>
    private readonly bool _packagePdbs;

    /// <summary>
    /// Stack-trace metadata of a program compiled from its main assembly (ADR 0010, "The program as IL"):
    /// frame names from the assembly's metadata (the names csc chose, as .NET prints them), lines from its
    /// portable PDB (next to it or embedded), as System.Diagnostics.StackTrace reads them: the last
    /// non-hidden sequence point at or before the frame's IL offset. Without a PDB, frames have no location.
    /// The libraries next to it are frames too, with lines where their PDB was copied beside them.
    /// </summary>
    public StackTraceInfo(Frontend.Il.IlAssembly program, bool lines = true, bool parameterNames = true)
    {
        _resolver = new SourceFileResolver([], null);
        _mainIl = program;
        Release = !DisablesOptimizations(program.Reader);
        _parameterNames = parameterNames;
        HasPdb = Module(program).HasPdb;
        _lines = lines && HasPdb;
    }

    private IlModule Module(Frontend.Il.IlAssembly assembly)
    {
        if (_ilModules.TryGetValue(assembly, out var known)) return known;
        var module = _ilModules[assembly] = new IlModule(assembly.Reader);
        // .NET reads the PDB embedded in the assembly or the one beside the file it loaded. `dotnet build`
        // copies a referenced assembly's PDB along (and csc's beside the program), but not a NuGet
        // package's (unless CopyDebugSymbolFilesFromPackages): its frames have no location.
        var sibling = assembly == _mainIl || _packagePdbs || !IsPackageAssembly(assembly.Path);
        MetadataReaderProvider? provider = null;
        try
        {
            provider = PdbOf(assembly, sibling);
            if (provider is not null)
            {
                ReadIlPdb(module, provider.GetMetadataReader());
                module.HasPdb = true;
            }
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or InvalidOperationException)
        {
            Warnings.Add(new CompileError("CSLLVM0006", $"stack traces: the PDB of {assembly.Name}.dll could not be read ({e.Message}); frames have no file and line", null));
            module.Points.Clear();
            module.HasPdb = false;
        }
        finally { provider?.Dispose(); }
        return module;
    }

    internal static MetadataReaderProvider? PdbOf(Frontend.Il.IlAssembly assembly, bool sibling)
    {
        if (assembly.Pe.ReadDebugDirectory().FirstOrDefault(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb) is { DataSize: > 0 } embedded)
            return assembly.Pe.ReadEmbeddedPortablePdbDebugDirectoryData(embedded);
        var pdbPath = Path.ChangeExtension(assembly.Path, ".pdb");
        // .NET's StackTraceSymbols reads portable PDBs only (a Windows PDB beside it gives no lines there either).
        return sibling && File.Exists(pdbPath) && IsPortablePdb(pdbPath) ? MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdbPath)) : null;
    }

    private static bool IsPortablePdb(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using var file = File.OpenRead(path);
        return file.Read(magic) == 4 && magic.SequenceEqual("BSJB"u8);
    }

    /// <summary>An assembly restored from a NuGet package (the global packages folder).</summary>
    private static bool IsPackageAssembly(string path)
    {
        var folder = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } explicitFolder ? explicitFolder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(folder, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static void ReadIlPdb(IlModule module, MetadataReader pdb)
    {
        var documents = new Dictionary<DocumentHandle, string>();
        foreach (var handle in module.Metadata.MethodDefinitions)
        {
            var info = pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle());
            List<(int, string?, int)> points = [];
            foreach (var sp in info.GetSequencePoints())
            {
                if (sp.IsHidden) { points.Add((sp.Offset, null, -1)); continue; }
                if (!documents.TryGetValue(sp.Document, out var name)) documents[sp.Document] = name = pdb.GetString(pdb.GetDocument(sp.Document).Name);
                points.Add((sp.Offset, name, sp.StartLine));
            }
            if (points.Count > 0) module.Points[MetadataTokens.GetToken(handle)] = points;
        }
    }

    /// <summary>[assembly: Debuggable(... DisableOptimizations ...)]: csc's Debug configuration.</summary>
    private static bool DisablesOptimizations(MetadataReader md)
    {
        foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
        {
            if (AttributeName(md, handle) != "DebuggableAttribute") continue;
            var blob = md.GetBlobReader(md.GetCustomAttribute(handle).Value);
            if (blob.Length < 4 || blob.ReadUInt16() != 1) return false;
            // Debuggable(DebuggingModes) or Debuggable(bool isJITTrackingEnabled, bool isJITOptimizerDisabled).
            if (blob.RemainingBytes >= 6) return (blob.ReadInt32() & 0x100) != 0;
            blob.ReadBoolean();
            return blob.ReadBoolean();
        }
        return false;
    }

    private static string? AttributeName(MetadataReader md, CustomAttributeHandle handle)
    {
        var ctor = md.GetCustomAttribute(handle).Constructor;
        var type = ctor.Kind switch
        {
            HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)ctor).Parent,
            HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType(),
            _ => default,
        };
        return type.Kind switch
        {
            HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)type).Name),
            HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)type).Name),
            _ => null,
        };
    }

    private static bool HasAttribute(MetadataReader md, CustomAttributeHandleCollection attributes, string name)
    {
        foreach (var a in attributes)
            if (AttributeName(md, a) == name) return true;
        return false;
    }

    private static bool Implements(MetadataReader md, TypeDefinition type, string interfaceName)
    {
        foreach (var handle in type.GetInterfaceImplementations())
        {
            var iface = md.GetInterfaceImplementation(handle).Interface;
            var name = iface.Kind switch
            {
                HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)iface).Name),
                HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)iface).Name),
                _ => null,
            };
            if (name == interfaceName) return true;
        }
        return false;
    }

    /// <summary>
    /// The frame of a method compiled from IL, as System.Diagnostics.StackTrace prints it: its metadata name;
    /// a method of a compiler-generated state machine is its kickoff method (+MoveNext() for iterators).
    /// </summary>
    public int IlFrameOf(Frontend.Il.IlAssembly owner, IMethodSymbol method)
    {
        var module = Module(owner);
        var token = method.OriginalDefinition.MetadataToken;
        if (module.Frames.TryGetValue(token, out var known)) return known;
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xFFFFFF);
        var (name, flags) = FormatIlFrame(module, handle, _parameterNames);
        var (dmiName, dmiType) = IlDmiOf(module.Metadata, handle);
        var asm = method.ContainingAssembly?.Identity.GetDisplayName() ?? owner.Symbol.Identity.GetDisplayName();
        var frame = module.Frames[token] = Intern(_methods, _methodIndex, name, flags, (dmiName, dmiType, asm));
        _ilFrameOrigins.Add((frame, owner, token & 0xFFFFFF));
        _originOf[frame] = (owner, token & 0xFFFFFF);
        return frame;
    }

    internal int? CoreLibFrameOf(ModuleCodeGen module, IMethodSymbol method)
    {
        if (method.MetadataName != "get_StackTrace" || method.Parameters.Length != 0) return null;
        var type = method.ContainingType;
        var ns = type.ContainingNamespace?.ToDisplayString();
        var isCoreLib = module.Il.OwnerOf(method)?.IsCoreLib == true
            || type.DeclaringSyntaxReferences.Any(r => Frontend.RoslynFrontend.IsCoreLibTree(r.SyntaxTree));
        if (!isCoreLib) return null;
        if (!(type.MetadataName == "Environment" && ns == "System")
            && !(type.MetadataName == "EnvironmentVersionMembers" && ns == "CsharpcCoreLib"))
            return null;
        if (_envStackTraceFrame >= 0) return _envStackTraceFrame;
        var asm = module.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly.Identity.GetDisplayName();
        return _envStackTraceFrame = Intern(_methods, _methodIndex, "System.Environment.get_StackTrace()", FrameFlags.None, ("get_StackTrace", "System.Environment", asm));
    }

    private readonly Dictionary<int, (Frontend.Il.IlAssembly Owner, int Rid)> _originOf = [];
    private readonly Dictionary<int, int> _tailCallFrames = [];

    /// <summary>
    /// The entry of <paramref name="frame"/> for its call sites in tail position (<see cref="FrameFlags.TailCall"/>): the same text,
    /// flagged, and the same method for <see cref="InlinedFramePairs"/>.
    /// </summary>
    public int TailCallFrame(int frame)
    {
        if (_tailCallFrames.TryGetValue(frame, out var known)) return known;
        var tail = Intern(_methods, _methodIndex, _methods[frame], _methodFlags.GetValueOrDefault(frame) | FrameFlags.TailCall, _dmi[frame]);
        if (_originOf.TryGetValue(frame, out var origin))
        {
            _ilFrameOrigins.Add((tail, origin.Owner, origin.Rid));
            _originOf[tail] = origin;
        }
        return _tailCallFrames[frame] = tail;
    }

    /// <summary>
    /// Whether code compiled from <paramref name="owner"/> is .NET's precompiled framework (the shared framework's assemblies and
    /// the CoreLib slice), whose frames follow ReadyToRun's inlining and tail calls.
    /// </summary>
    public static bool IsPrecompiledFramework(Frontend.Il.IlAssembly owner) => owner.IsFramework || owner.Name == "CsharpcUpstream";

    /// <summary>Every IL frame with the assembly and method it was made from, for <see cref="InlinedFramePairs"/>.</summary>
    private readonly List<(int Frame, Frontend.Il.IlAssembly Owner, int Rid)> _ilFrameOrigins = [];

    /// <summary>
    /// (inlinee frame, inliner frame) pairs: framework methods that .NET's ReadyToRun code inlined into another framework method
    /// (<see cref="ReadyToRunInlines"/>), both frames of this program. The runtime leaves an inlinee's frame out where the frames
    /// above it, up to the method it was inlined into, were all inlined there too (src/runtime/eh.c, trace_physical): the frames
    /// .NET prints for an exception thrown through precompiled framework code. CoreLib's frames come from the slice
    /// (CsharpcUpstream) or the corelib and are matched to System.Private.CoreLib's methods by their text; the other framework
    /// assemblies' frames are their own methods. (A generic method the JIT instantiates over a program's value type at run time
    /// is not precompiled and keeps its frames there; its R2R inlining is applied all the same.)
    /// </summary>
    private List<(int Inlinee, int Inliner)> InlinedFramePairs()
    {
        var pairs = new HashSet<(int, int)>();
        var coreLib = SharedFramework.Directory is { } dir ? Path.Combine(dir, "System.Private.CoreLib.dll") : null;
        Dictionary<string, List<int>>? coreLibByText = null;
        var byAssembly = new Dictionary<string, Dictionary<int, List<int>>>(StringComparer.Ordinal);
        foreach (var (frame, owner, rid) in _ilFrameOrigins)
        {
            string path;
            IEnumerable<int> rids;
            if (owner.IsCoreLib || owner.Name == "CsharpcUpstream")
            {
                if (coreLib is null || !File.Exists(coreLib)) continue;
                coreLibByText ??= FrameTextIndex(coreLib, _parameterNames);
                if (!coreLibByText.TryGetValue(_methods[frame], out var matches)) continue;
                (path, rids) = (coreLib, matches);
            }
            else if (owner.IsFramework) (path, rids) = (owner.Path, [rid]);
            else continue;
            if (!byAssembly.TryGetValue(path, out var frames)) byAssembly[path] = frames = [];
            foreach (var r in rids)
            {
                if (!frames.TryGetValue(r, out var list)) frames[r] = list = [];
                if (!list.Contains(frame)) list.Add(frame);
            }
        }
        foreach (var (path, frames) in byAssembly)
        {
            var inlines = ReadyToRunInlines.Of(path);
            foreach (var (rid, inlinees) in frames)
            {
                if (!inlines.TryGetValue(rid, out var inliners)) continue;
                foreach (var inliner in inliners)
                    if (frames.TryGetValue(inliner, out var inlinerFrames))
                        foreach (var a in inlinees)
                            foreach (var b in inlinerFrames)
                                if (a != b) pairs.Add((a, b));
            }
        }
        return [.. pairs.OrderBy(p => p.Item1).ThenBy(p => p.Item2)];
    }

    /// <summary>Frame text → method RIDs of an assembly (several where a state machine's MoveNext prints as its kickoff method).</summary>
    private static Dictionary<string, List<int>> FrameTextIndex(string path, bool parameterNames)
    {
        var index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        using var pe = new PEReader(File.OpenRead(path));
        var module = new IlModule(pe.GetMetadataReader());
        foreach (var handle in module.Metadata.MethodDefinitions)
        {
            string name;
            try { name = FormatIlFrame(module, handle, parameterNames).Name; }
            catch (BadImageFormatException) { continue; }
            if (!index.TryGetValue(name, out var list)) index[name] = list = [];
            list.Add(MetadataTokens.GetRowNumber(handle));
        }
        return index;
    }

    private static (string Name, FrameFlags Flags) FormatIlFrame(IlModule module, MethodDefinitionHandle handle, bool parameterNames = true)
    {
        var md = module.Metadata;
        var (named, suffix, flags) = ResolveFrame(md, handle, () => module.StateMachines ??= StateMachinesOf(md));
        return (FormatMethod(md, named, parameterNames) + suffix, flags);
    }

    /// <summary>
    /// StackTrace.ToString's rules for one frame: methods of a [CompilerGenerated] type implementing IAsyncStateMachine
    /// or IEnumerator print as the method whose StateMachine attribute names that type (iterators add "+Name()");
    /// ShowInStackTrace hides AggressiveInlining and [StackTraceHidden] methods (checked on the frame's own method).
    /// </summary>
    private static (MethodDefinitionHandle Named, string Suffix, FrameFlags Flags) ResolveFrame(MetadataReader md, MethodDefinitionHandle handle,
        Func<Dictionary<TypeDefinitionHandle, (MethodDefinitionHandle Kickoff, bool Iterator)>> stateMachines)
    {
        var method = md.GetMethodDefinition(handle);
        var declaringHandle = method.GetDeclaringType();
        var declaring = md.GetTypeDefinition(declaringHandle);
        var flags = FrameFlags.None;
        if ((method.ImplAttributes & System.Reflection.MethodImplAttributes.AggressiveInlining) != 0
            || HasAttribute(md, method.GetCustomAttributes(), "StackTraceHiddenAttribute")
            || HasAttribute(md, declaring.GetCustomAttributes(), "StackTraceHiddenAttribute"))
            flags |= FrameFlags.Hidden;
        if (((int)method.ImplAttributes & 0x2000) != 0) return (handle, "", flags | FrameFlags.Async); // MethodImplAttributes.Async: runtime-async
        if (!HasAttribute(md, declaring.GetCustomAttributes(), "CompilerGeneratedAttribute")) return (handle, "", flags);
        var isAsync = Implements(md, declaring, "IAsyncStateMachine");
        if (isAsync) flags |= FrameFlags.Async;
        if (!isAsync && !Implements(md, declaring, "IEnumerator")) return (handle, "", flags);
        if (!stateMachines().TryGetValue(declaringHandle, out var kickoff)) return (handle, "", flags);
        return (kickoff.Kickoff, kickoff.Iterator ? "+" + md.GetString(method.Name) + "()" : "", flags);
    }

    /// <summary>[AsyncStateMachine(typeof(X))] and its kin on the methods of a type: X → (that method, an iterator).</summary>
    private static Dictionary<TypeDefinitionHandle, (MethodDefinitionHandle, bool)> StateMachinesOf(MetadataReader md)
    {
        var result = new Dictionary<TypeDefinitionHandle, (MethodDefinitionHandle, bool)>();
        var provider = new AttributeTypeProvider();
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            var nested = type.GetNestedTypes();
            if (nested.IsEmpty) continue;
            foreach (var methodHandle in type.GetMethods())
                foreach (var attributeHandle in md.GetMethodDefinition(methodHandle).GetCustomAttributes())
                {
                    // StackTrace looks for any StateMachineAttribute (AsyncStateMachine, IteratorStateMachine, ...).
                    if (AttributeName(md, attributeHandle) is not { } attributeName || !attributeName.EndsWith("StateMachineAttribute", StringComparison.Ordinal)) continue;
                    string? serialized;
                    try { serialized = md.GetCustomAttribute(attributeHandle).DecodeValue(provider).FixedArguments is [{ Value: string s }] ? s : null; }
                    catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or NotSupportedException) { serialized = null; }
                    if (serialized is null) continue;
                    // "Ns.Outer+<M>d__3, Assembly, ...": the state machine is a type nested in this one.
                    var comma = serialized.IndexOf(',');
                    var typeName = comma >= 0 ? serialized[..comma] : serialized;
                    var simple = typeName[(typeName.LastIndexOf('+') + 1)..];
                    foreach (var candidate in nested)
                        if (md.GetString(md.GetTypeDefinition(candidate).Name) == simple)
                            result.TryAdd(candidate, (methodHandle, attributeName is "IteratorStateMachineAttribute" or "AsyncIteratorStateMachineAttribute"));
                }
        }
        return result;
    }

    /// <summary>Custom attribute arguments as text: a System.Type argument is its serialized name.</summary>
    private sealed class AttributeTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        // Namespace-qualified: the decoder asks IsSystemType about the constructor's parameter types.
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Namespace) + "." + reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Namespace) + "." + reader.GetString(reader.GetTypeReference(handle).Name);
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => type == "System.Type";
    }

    /// <summary>The site of the first non-hidden sequence point at or after <paramref name="fromOffset"/> (CoreCLR's parent frame of a finally funclet).</summary>
    public int IlFirstSite(Frontend.Il.IlAssembly owner, int frame, IMethodSymbol method, int fromOffset)
    {
        if (Module(owner).Points.TryGetValue(method.OriginalDefinition.MetadataToken, out var points))
            foreach (var (offset, _, startLine) in points)
                if (offset >= fromOffset && startLine >= 0) return IlSite(owner, frame, method, offset);
        return IlSite(owner, frame, method, fromOffset);
    }

    /// <summary>Whether the IL of <paramref name="owner"/> was optimized (no DisableOptimizations): where CoreCLR reports some frames depends on it.</summary>
    public bool IlRelease(Frontend.Il.IlAssembly owner) => owner == _mainIl ? Release : !DisablesOptimizations(owner.Reader);

    /// <summary>The site of IL offset <paramref name="ilOffset"/> in a method compiled from IL.</summary>
    public int IlSite(Frontend.Il.IlAssembly owner, int frame, IMethodSymbol method, int ilOffset)
    {
        string? file = null;
        var line = 0;
        if (_lines && frame != _envStackTraceFrame && Module(owner).Points.TryGetValue(method.OriginalDefinition.MetadataToken, out var points))
            foreach (var (offset, document, startLine) in points)
            {
                if (offset > ilOffset) break;
                if (startLine >= 0) (file, line) = (document, startLine);
            }
        var key = (frame, file is null ? -1 : Intern(_files, _fileIndex, file), file is null ? 0 : line);
        if (_siteIndex.TryGetValue(key, out var site)) return site;
        _sites.Add(key);
        return _siteIndex[key] = _sites.Count - 1;
    }

    /// <summary>
    /// Whether a program given as IL may turn an exception into text or inspect live stack frames / Environment.StackTrace.
    /// </summary>
    public static bool IlMayObserve(MetadataReader md)
    {
        foreach (var handle in md.TypeReferences)
        {
            var name = md.GetString(md.GetTypeReference(handle).Name);
            if (name.EndsWith("Exception", StringComparison.Ordinal) || name is "StackTrace" or "StackFrame" or "DiagnosticMethodInfo") return true;
        }
        foreach (var handle in md.MemberReferences)
            if (md.GetString(md.GetMemberReference(handle).Name) == "get_StackTrace")
                return true;
        return false;
    }

    // ======================================================================================
    // Does the program look at stack traces?
    // ======================================================================================

    /// <summary>
    /// The first place where the program turns an exception into text (<c>ToString()</c>, string
    /// interpolation or concatenation, passing it as <c>object</c>, e.g. to Console.WriteLine) or
    /// reads <c>StackTrace</c>, <c>StackFrame</c>, <c>DiagnosticMethodInfo</c>, <c>Environment.StackTrace</c>, or <c>Source</c>; null when it never does.
    /// Stack traces cost code size (a landing pad per call site), so only such programs record them.
    /// </summary>
    public static Location? FindObservation(CSharpCompilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (RoslynFrontend.IsCoreLibTree(tree)) continue;
            var text = tree.GetText().ToString();
            if (!text.Contains("StackTrace", StringComparison.Ordinal) && !text.Contains("Exception", StringComparison.Ordinal)
                && !text.Contains("StackFrame", StringComparison.Ordinal) && !text.Contains("DiagnosticMethodInfo", StringComparison.Ordinal)
                && !text.Contains("catch", StringComparison.Ordinal) && !text.Contains("Source", StringComparison.Ordinal))
                continue;
            SemanticModel? model = null;
            bool IsException(ExpressionSyntax expression)
            {
                model ??= compilation.GetSemanticModel(tree);
                return DerivesFromException(model.GetTypeInfo(expression).Type);
            }
            bool IsEnvironment(ExpressionSyntax expression)
            {
                model ??= compilation.GetSemanticModel(tree);
                return model.GetSymbolInfo(expression).Symbol is INamedTypeSymbol { MetadataName: "Environment", ContainingNamespace: var ns }
                    && ns?.ToDisplayString() == "System";
            }
            bool IsStackFrameOrDmi(IdentifierNameSyntax identifier)
            {
                model ??= compilation.GetSemanticModel(tree);
                var symbol = model.GetSymbolInfo(identifier).Symbol;
                var type = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
                return type is { MetadataName: "StackFrame" or "DiagnosticMethodInfo", ContainingNamespace: var ns }
                    && ns?.ToDisplayString() == "System.Diagnostics";
            }
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                var found = node switch
                {
                    // Exception.Source tells a thrown exception ("<unknown>", as NativeAOT has it) from one never thrown
                    // (null) by the frames recorded when it was thrown; without them a thrown one read as never thrown (#104).
                    MemberAccessExpressionSyntax { Name.Identifier.ValueText: "StackTrace" } access => IsException(access.Expression) || IsEnvironment(access.Expression),
                    MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ToString" or "Source" } access => IsException(access.Expression),
                    IdentifierNameSyntax { Identifier.ValueText: "StackFrame" or "DiagnosticMethodInfo" } id => IsStackFrameOrDmi(id),
                    // ExceptionDispatchInfo.SetRemoteStackTrace refuses an exception that was already thrown, which it can tell only from
                    // the frames recorded when it was thrown.
                    MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SetRemoteStackTrace" } => true,
                    ConditionalAccessExpressionSyntax { WhenNotNull: MemberBindingExpressionSyntax or InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax } } conditional
                        when BoundMember(conditional.WhenNotNull) is "StackTrace" or "ToString" or "Source" => IsException(conditional.Expression),
                    InterpolationSyntax interpolation => IsException(interpolation.Expression),
                    BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } add => IsException(add.Left) || IsException(add.Right),
                    ArgumentSyntax argument when IsException(argument.Expression) =>
                        (model!.GetOperation(argument) as IArgumentOperation)?.Parameter?.Type is { SpecialType: SpecialType.System_Object }
                        || model.GetOperation(argument) is null,
                    _ => false,
                };
                if (found) return node.GetLocation();
            }
        }
        return null;
    }

    private static string? BoundMember(ExpressionSyntax whenNotNull) => whenNotNull switch
    {
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax binding } => binding.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool DerivesFromException(ITypeSymbol? type)
    {
        for (var t = type as INamedTypeSymbol; t is not null; t = t.BaseType)
            if (t.MetadataName == "Exception" && t.ContainingNamespace?.ToDisplayString() == "System") return true;
        return false;
    }

    // ======================================================================================
    // Frames and sites
    // ======================================================================================

    /// <summary>
    /// The frame index of a function csharpc lowers from the program's source (a method, accessor,
    /// constructor, lambda or local function), or -1 for code .NET wouldn't list (the corelib,
    /// synthesized helpers).
    /// </summary>
    public int FrameOf(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        if (_frameOf.TryGetValue(definition, out var known)) return known;
        var frame = -1;
        var syntax = (definition.PartialImplementationPart ?? definition).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if (syntax is not null && !RoslynFrontend.IsCoreLibTree(syntax.SyntaxTree)
            && !syntax.HasAnnotation(MethodGroupRewriter.Synthesized))
        {
            var kind = Coroutines.KindOf(definition);
            var asm = definition.ContainingAssembly?.Identity.GetDisplayName() ?? "";
            string? name;
            FrameFlags flags;
            (string Name, string Type) dmi;
            if (definition.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction)
            {
                (name, flags, dmi) = SynthesizedName(syntax);
                if (dmi.Name.Length == 0)
                    dmi = (definition.MetadataName.Length > 0 ? definition.MetadataName : "<lambda>", DmiTypeName(definition.ContainingType));
            }
            else
            {
                name = FormatMethod(definition, _parameterNames);
                flags = SourceFlags(definition, kind);
                dmi = (definition.MetadataName, DmiTypeName(definition.ContainingType));
            }
            if (name is not null)
            {
                // (A lambda's or local function's name is the state machine's frame already.)
                if (kind is CoroutineKind.Iterator or CoroutineKind.AsyncIterator && definition.MethodKind is not (MethodKind.AnonymousFunction or MethodKind.LocalFunction))
                    name += "+MoveNext()";
                frame = Intern(_methods, _methodIndex, name, flags, (dmi.Name, dmi.Type, asm));
            }
        }
        else if (syntax is null && definition.MethodKind == MethodKind.Constructor && definition.IsImplicitlyDeclared
                 && definition.ContainingType.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } typeSyntax
                 && !RoslynFrontend.IsCoreLibTree(typeSyntax.SyntaxTree))
        {
            var asm = definition.ContainingAssembly?.Identity.GetDisplayName() ?? "";
            frame = Intern(_methods, _methodIndex, FormatMethod(definition, _parameterNames), FrameFlags.None, (definition.MetadataName, DmiTypeName(definition.ContainingType), asm)); // runs the field initializers
        }
        return _frameOf[definition] = frame;
    }

    /// <summary>
    /// What StackTrace.ToString checks on a method of the program's source: the frame of an async method or
    /// iterator is its state machine's MoveNext (async; never hidden: attributes stay on the kickoff method).
    /// </summary>
    private static FrameFlags SourceFlags(IMethodSymbol method, CoroutineKind kind)
    {
        if (kind is CoroutineKind.Async or CoroutineKind.AsyncIterator) return FrameFlags.Async;
        if (kind != CoroutineKind.None) return FrameFlags.None;
        static bool Hidden(ImmutableArray<AttributeData> attributes) =>
            attributes.Any(a => a.AttributeClass is { Name: "StackTraceHiddenAttribute", ContainingNamespace: var ns } && ns.ToDisplayString() == "System.Diagnostics");
        return (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.AggressiveInlining) != 0
            || Hidden(method.GetAttributes()) || Hidden(method.ContainingType.GetAttributes())
            ? FrameFlags.Hidden : FrameFlags.None;
    }

    /// <summary>
    /// The site table index of a call at <paramref name="node"/> (at its last token: <paramref name="atEnd"/>)
    /// in frame <paramref name="frame"/>.
    /// </summary>
    public int Site(int frame, SyntaxNode node, bool atEnd = false)
    {
        var (file, line) = _lines && frame != _envStackTraceFrame ? Locate(node, atEnd) : (null, 0);
        var key = (frame, file is null ? -1 : Intern(_files, _fileIndex, file), line);
        if (_siteIndex.TryGetValue(key, out var site)) return site;
        _sites.Add(key);
        return _siteIndex[key] = _sites.Count - 1;
    }

    /// <summary>A frame of .NET's library code (no source location), for CoreIntrinsics.LibraryFrames.</summary>
    public int LibrarySite(string frame, FrameFlags flags = FrameFlags.None)
    {
        var dmi = ParseLibraryDmi(frame);
        var key = (Intern(_methods, _methodIndex, frame, flags, dmi), -1, 0);
        if (_siteIndex.TryGetValue(key, out var site)) return site;
        _sites.Add(key);
        return _siteIndex[key] = _sites.Count - 1;
    }

    private static (string Name, string Type, string Assembly) ParseLibraryDmi(string frame)
    {
        var paren = frame.IndexOf('(');
        var head = paren > 0 ? frame[..paren] : frame;
        var bracket = head.IndexOf('[');
        if (bracket > 0) head = head[..bracket];
        var dot = head.LastIndexOf('.');
        var name = dot >= 0 ? head[(dot + 1)..] : head;
        var type = dot > 0 ? head[..dot] : "";
        return (name, type, "");
    }

    /// <summary>Per entry of the method table: its <see cref="FrameFlags"/>.</summary>
    private readonly Dictionary<int, FrameFlags> _methodFlags = [];

    /// <summary>
    /// A frame's entry: frames that print the same but differ in flags (an async method's kickoff stub and its
    /// state machine's MoveNext) are separate entries, so that sites, keyed on the entry, never share a descriptor.
    /// </summary>
    private int Intern(List<string> list, Dictionary<string, int> index, string value, FrameFlags flags, (string Name, string Type, string Assembly) dmi)
    {
        var key = flags == FrameFlags.None ? value : value + "\u0001" + (int)flags;
        if (index.TryGetValue(key, out var i)) return i;
        list.Add(value);
        _dmi.Add(dmi);
        if (flags != FrameFlags.None) _methodFlags[list.Count - 1] = flags;
        return index[key] = list.Count - 1;
    }

    private static int Intern(List<string> list, Dictionary<string, int> index, string value)
    {
        if (index.TryGetValue(value, out var i)) return i;
        list.Add(value);
        return index[value] = list.Count - 1;
    }

    /// <summary>The document and line .NET reports for code at <paramref name="node"/>.</summary>
    private (string? File, int Line) Locate(SyntaxNode node, bool atEnd)
    {
        var (tree, span) = MethodGroupRewriter.Original(node.SyntaxTree, atEnd ? node.GetLastToken().Span : node.Span);
        var mapped = tree.GetMappedLineSpan(span);
        var document = Document(tree, mapped);
        if (HasPdb && document is not null && _points.TryGetValue(document, out var points))
        {
            var query = Span(mapped);
            if (Innermost(points, query) is { } point) return (document, point.StartLine);
        }
        // No sequence point covers it (implicit calls of using/foreach, or no PDB): the statement's line.
        var statement = node.AncestorsAndSelf().FirstOrDefault(n => n is StatementSyntax or ArrowExpressionClauseSyntax
            or LambdaExpressionSyntax or EqualsValueClauseSyntax or ConstructorInitializerSyntax) ?? node;
        var (statementTree, statementSpan) = MethodGroupRewriter.Original(statement.SyntaxTree, statement.Span);
        var start = statementTree.GetMappedLineSpan(new TextSpan(statementSpan.Start, 0));
        return (Document(statementTree, start), start.StartLinePosition.Line + 1);
    }

    private string? Document(SyntaxTree tree, FileLinePositionSpan mapped)
    {
        if (!mapped.HasMappedPath) return tree.FilePath is { Length: > 0 } path ? path : null;
        return _resolver.NormalizePath(mapped.Path, tree.FilePath) ?? mapped.Path;
    }

    private static SequencePointSpan Span(FileLinePositionSpan mapped) => new(
        mapped.StartLinePosition.Line + 1, mapped.StartLinePosition.Character + 1,
        mapped.EndLinePosition.Line + 1, mapped.EndLinePosition.Character + 1);

    /// <summary>The smallest sequence point containing <paramref name="query"/>; else the one containing its start.</summary>
    private static SequencePointSpan? Innermost(List<SequencePointSpan> points, SequencePointSpan query)
    {
        SequencePointSpan? best = null, atStart = null;
        var startOnly = query with { EndLine = query.StartLine, EndColumn = query.StartColumn };
        // Points are sorted by start; candidates start at or before the query.
        var hi = UpperBound(points, query);
        for (var i = hi - 1; i >= 0 && points[i].StartLine >= query.StartLine - 500; i--)
        {
            var p = points[i];
            if (p.Contains(query) && (best is null || p.Size < best.Value.Size)) best = p;
            else if (best is null && p.Contains(startOnly) && (atStart is null || p.Size < atStart.Value.Size)) atStart = p;
        }
        return best ?? atStart;
    }

    private static int UpperBound(List<SequencePointSpan> points, SequencePointSpan query)
    {
        int lo = 0, hi = points.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if ((points[mid].StartLine, points[mid].StartColumn).CompareTo((query.StartLine, query.StartColumn)) <= 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>The metadata name Roslyn gave a lambda or local function: the generated method whose body starts first inside it.</summary>
    private (string? Name, FrameFlags Flags, (string Name, string Type) Dmi) SynthesizedName(SyntaxNode syntax)
    {
        if (!HasPdb) return (null, FrameFlags.None, ("", ""));
        var (tree, span) = MethodGroupRewriter.Original(syntax.SyntaxTree, syntax.Span);
        var mapped = tree.GetMappedLineSpan(span);
        if (Document(tree, mapped) is not { } document || !_synthesized.TryGetValue(document, out var methods)) return (null, FrameFlags.None, ("", ""));
        var range = Span(mapped);
        foreach (var (first, name, flags, dmi) in methods)
            if (range.Contains(first)) return (name, flags, dmi); // sorted: the first one inside is the outermost
        return (null, FrameFlags.None, ("", ""));
    }

    // ======================================================================================
    // .NET's frame text: Namespace.Type.Method[T](Int32 x, String& s)
    // ======================================================================================

    /// <summary>A method as System.Diagnostics.StackTrace prints it (nested types joined with '.').</summary>
    public static string FormatMethod(IMethodSymbol method, bool parameterNames = true)
    {
        var sb = new StringBuilder();
        var type = method.ContainingType;
        List<IParameterSymbol> parameters = [.. method.Parameters];
        if (type.TypeKind == TypeKind.Extension)
        {
            // C# 14 extension members are static methods of the enclosing class, the receiver first.
            if (!method.IsStatic && type.ExtensionParameter is { } receiver) parameters.Insert(0, receiver);
            type = type.ContainingType;
        }
        AppendTypeName(sb, type);
        sb.Append('.').Append(method.MetadataName);
        if (method.IsGenericMethod) sb.Append('[').AppendJoin(',', method.TypeParameters.Select(t => t.Name)).Append(']');
        sb.Append('(');
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            if (i > 0) sb.Append(", ");
            sb.Append(TypeName(p.Type));
            if (p.RefKind != RefKind.None) sb.Append('&');
            if (parameterNames && p.Name.Length > 0) sb.Append(' ').Append(p.Name);
        }
        return sb.Append(')').ToString();
    }

    private static string DmiTypeName(INamedTypeSymbol? type)
    {
        if (type is null) return "";
        var sb = new StringBuilder();
        Append(sb, type);
        return sb.ToString();
        static void Append(StringBuilder sb, INamedTypeSymbol t)
        {
            if (t.ContainingType is { } outer) { Append(sb, outer); sb.Append('+'); }
            else if (t.ContainingNamespace is { IsGlobalNamespace: false } ns) sb.Append(ns.ToDisplayString()).Append('.');
            sb.Append(t.MetadataName);
        }
    }

    private static (string Name, string Type) IlDmiOf(MetadataReader md, MethodDefinitionHandle handle)
    {
        var method = md.GetMethodDefinition(handle);
        var declaring = method.GetDeclaringType();
        if (declaring.IsNil) return (md.GetString(method.Name), "");
        List<string> typeNames = [];
        var outermost = declaring;
        for (var t = declaring; !t.IsNil; t = md.GetTypeDefinition(t).GetDeclaringType())
        {
            typeNames.Insert(0, md.GetString(md.GetTypeDefinition(t).Name));
            outermost = t;
        }
        var ns = md.GetString(md.GetTypeDefinition(outermost).Namespace);
        var hosted = typeNames.Count == 1 ? Frontend.UpstreamSlice.HostedType(ns + "." + typeNames[0]) : null;
        string typeName;
        if (hosted is not null)
        {
            typeName = hosted;
        }
        else
        {
            ns = Frontend.UpstreamSlice.RealNamespace(ns);
            var sb = new StringBuilder();
            if (ns.Length > 0) sb.Append(ns).Append('.');
            sb.AppendJoin('+', typeNames);
            typeName = sb.ToString();
        }
        return (md.GetString(method.Name), typeName);
    }

    private static void AppendTypeName(StringBuilder sb, INamedTypeSymbol type)
    {
        if (type.ContainingType is { } outer) AppendTypeName(sb, outer);
        else if (type.ContainingNamespace is { IsGlobalNamespace: false } ns) sb.Append(ns.ToDisplayString());
        if (sb.Length > 0) sb.Append('.');
        sb.Append(type.MetadataName);
    }

    /// <summary>System.Type.Name: no namespace, generic arity instead of arguments (List`1).</summary>
    private static string TypeName(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => TypeName(array.ElementType) + (array.Rank == 1 ? "[]" : "[" + new string(',', array.Rank - 1) + "]"),
        IPointerTypeSymbol pointer => TypeName(pointer.PointedAtType) + "*",
        IFunctionPointerTypeSymbol => "", // what Type.Name says for a function pointer type
        ITypeParameterSymbol parameter => parameter.Name,
        IDynamicTypeSymbol => "Object",
        INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } underlying } => underlying.MetadataName,
        _ => type.MetadataName,
    };

    // ======================================================================================
    // Reading the PDB
    // ======================================================================================

    private void ReadPdb(Stream peStream, Stream pdbStream)
    {
        using var peReader = new PEReader(peStream);
        using var pdbProvider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
        var md = peReader.GetMetadataReader();
        var pdb = pdbProvider.GetMetadataReader();
        var documents = new Dictionary<DocumentHandle, string>();
        string DocumentName(DocumentHandle h) =>
            documents.TryGetValue(h, out var name) ? name : documents[h] = pdb.GetString(pdb.GetDocument(h).Name);

        Dictionary<TypeDefinitionHandle, (MethodDefinitionHandle, bool)>? stateMachines = null;
        foreach (var handle in md.MethodDefinitions)
        {
            var info = pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle());
            SequencePointSpan? first = null;
            string? firstDocument = null;
            foreach (var sp in info.GetSequencePoints())
            {
                if (sp.IsHidden) continue;
                var name = DocumentName(sp.Document);
                if (!_points.TryGetValue(name, out var list)) _points[name] = list = [];
                var span = new SequencePointSpan(sp.StartLine, sp.StartColumn, sp.EndLine, sp.EndColumn);
                list.Add(span);
                if (first is null) { first = span; firstDocument = name; }
            }
            if (first is null) continue;
            // A state machine's MoveNext carries the body of a lambda or local function (its kickoff method).
            if (!IsCompilerGenerated(md, info.GetStateMachineKickoffMethod() is { IsNil: false } kickoff ? kickoff : handle)) continue;
            if (!_synthesized.TryGetValue(firstDocument!, out var methods)) _synthesized[firstDocument!] = methods = [];
            // Named as StackTrace names the frame: csc leaves [CompilerGenerated] off the state machine of an async
            // lambda (its <>c class has it), so .NET prints that one as "<>c.<<Main>b__0_0>d.MoveNext()".
            var (named, suffix, flags) = ResolveFrame(md, handle, () => stateMachines ??= StateMachinesOf(md));
            methods.Add((first.Value, FormatMethod(md, named, _parameterNames) + suffix, flags, IlDmiOf(md, handle)));
        }
        static int Compare(SequencePointSpan a, SequencePointSpan b) =>
            (a.StartLine, a.StartColumn).CompareTo((b.StartLine, b.StartColumn));
        foreach (var list in _points.Values) list.Sort(Compare);
        foreach (var list in _synthesized.Values) list.Sort((a, b) => Compare(a.First, b.First));
    }

    private static bool IsCompilerGenerated(MetadataReader md, MethodDefinitionHandle handle)
    {
        var method = md.GetMethodDefinition(handle);
        if (md.GetString(method.Name).StartsWith('<')) return true;
        for (var type = method.GetDeclaringType(); !type.IsNil; type = md.GetTypeDefinition(type).GetDeclaringType())
            if (md.GetString(md.GetTypeDefinition(type).Name).StartsWith('<')) return true;
        return false;
    }

    private static string FormatMethod(MetadataReader md, MethodDefinitionHandle handle, bool parameterNames = true)
    {
        var method = md.GetMethodDefinition(handle);
        var sb = new StringBuilder();
        var declaring = method.GetDeclaringType();
        List<string> typeNames = [];
        var outermost = declaring;
        for (var t = declaring; !t.IsNil; t = md.GetTypeDefinition(t).GetDeclaringType())
        {
            typeNames.Insert(0, md.GetString(md.GetTypeDefinition(t).Name));
            outermost = t;
        }
        var ns = md.GetString(md.GetTypeDefinition(outermost).Namespace);
        // A member the slice hosts for a built-in type (String's, Char's...: Emit.DeclareHosted) is named by that type, as .NET declares it; a
        // hosted instance member's leading `this` parameter is not part of .NET's signature.
        var hosted = typeNames.Count == 1 ? Frontend.UpstreamSlice.HostedType(ns + "." + typeNames[0]) : null;
        if (hosted is not null)
        {
            var dot = hosted.LastIndexOf('.');
            ns = dot < 0 ? "" : hosted[..dot];
            typeNames[0] = hosted[(dot + 1)..];
        }
        else ns = Frontend.UpstreamSlice.RealNamespace(ns); // a slice of the framework's IL reports the BCL's names, as a shadow does
        if (ns.Length > 0) sb.Append(ns).Append('.');
        sb.AppendJoin('.', typeNames).Append('.').Append(md.GetString(method.Name));
        static string[] GenericParameterNames(MetadataReader reader, GenericParameterHandleCollection handles)
        {
            if (handles.Count == 0) return [];
            var result = new string[handles.Count];
            var i = 0;
            foreach (var p in handles) result[i++] = reader.GetString(reader.GetGenericParameter(p).Name);
            return result;
        }
        var typeParameters = GenericParameterNames(md, md.GetTypeDefinition(declaring).GetGenericParameters());
        var methodParameters = GenericParameterNames(md, method.GetGenericParameters());
        if (methodParameters.Length > 0) sb.Append('[').AppendJoin(',', methodParameters).Append(']');
        var signature = method.DecodeSignature(new TypeNameProvider(), (typeParameters, methodParameters));
        var names = new string[signature.ParameterTypes.Length];
        foreach (var p in method.GetParameters())
        {
            var parameter = md.GetParameter(p);
            if (parameter.SequenceNumber > 0 && parameter.SequenceNumber <= names.Length) names[parameter.SequenceNumber - 1] = md.GetString(parameter.Name);
        }
        sb.Append('(');
        var first = hosted is not null && names.Length > 0 && names[0] == "this" ? 1 : 0;
        for (var i = first; i < names.Length; i++)
        {
            if (i > first) sb.Append(", ");
            sb.Append(signature.ParameterTypes[i]);
            if (parameterNames && names[i] is { Length: > 0 } name) sb.Append(' ').Append(name);
        }
        return sb.Append(')').ToString();
    }

    /// <summary>Decodes signature types to System.Type.Name text.</summary>
    private sealed class TypeNameProvider : ISignatureTypeProvider<string, (string[] Type, string[] Method)>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Name);
        public string GetTypeFromSpecification(MetadataReader reader, (string[] Type, string[] Method) context, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', shape.Rank - 1) + "]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => genericType;
        public string GetGenericTypeParameter((string[] Type, string[] Method) context, int index) => index < context.Type.Length ? context.Type[index] : "T" + index;
        public string GetGenericMethodParameter((string[] Type, string[] Method) context, int index) => index < context.Method.Length ? context.Method[index] : "M" + index;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "";
    }

    // ======================================================================================
    // Tables for the runtime (csrt_TraceTables in src/runtime/eh.c)
    // ======================================================================================

    private readonly Dictionary<int, LLVMValueRef> _descriptors = [];

    /// <summary>The csrt_TraceSite tag (bits 63-48 of its word, src/runtime/eh.c): not a canonical address, so no method table starts with it.</summary>
    private const ulong SiteTag = 0xC5A8UL << 48;

    /// <summary>csrt_TraceSite.flags: a { file, line } follows (csrt_TraceSiteLocated).</summary>
    private const int SiteLocated = 4;

    /// <summary>
    /// A site's descriptor { tag | flags | method[, file, line] }, used as the type info of the site's catch
    /// clause: the personality records it during the search phase (src/runtime/eh.c). One global per
    /// site, because LLVM's LSDA only takes globals as type infos; frames without a location (code
    /// compiled from IL without a PDB: one descriptor per method) leave the location out.
    /// </summary>
    public LLVMValueRef SiteDescriptor(ModuleCodeGen m, int site)
    {
        if (_descriptors.TryGetValue(site, out var known)) return known;
        var l = m.Llvm;
        var (method, file, line) = _sites[site];
        var flags = (int)_methodFlags.GetValueOrDefault(method) | (file < 0 ? 0 : SiteLocated);
        if (method < 0 || method >= 1 << 28) throw new CompileError("CSLLVM0001", "stack traces: more than 2^28 frames", null);
        var word = l.ConstUInt(l.I64, SiteTag | ((ulong)(uint)flags << 44) | (ulong)(uint)method);
        var init = file < 0 ? l.ConstStruct(word) : l.ConstStruct(word, l.ConstInt(l.I32, file), l.ConstInt(l.I32, line));
        var siteName = file < 0 ? $"csharpc.trace.site.{method}" : $"csharpc.trace.site.{method}.{file}.{line}";
        var global = m.Module.AddGlobal(siteName, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Internal);
        return _descriptors[site] = global;
    }

    /// <summary>Library frame tables by their text (CoreIntrinsics.LibraryFrames): one per distinct list, however many instantiations throw it.</summary>
    internal Dictionary<string, (LLVMValueRef Table, int Count)> LibraryTables { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// { names, names_size, names_length, method_count, inlined_count, files, inlined } (csrt_TraceTables): the frame names,
    /// '\0'-terminated one after the other and DEFLATE-compressed (the runtime inflates them the first time it
    /// formats a trace: a program that records the frames of whole IL libraries has thousands, ~1.2 MB of
    /// text that compresses ~8:1), and the documents' paths.
    /// </summary>
    public LLVMValueRef EmitTables(ModuleCodeGen m)
    {
        var l = m.Llvm;
        var reflectedIl = !_parameterNames ? m.ReflectedIlMethodRids() : null;
        var text = new MemoryStream();
        var utf8Buffer = new byte[256];
        void WriteUtf8Z(string s)
        {
            var max = Encoding.UTF8.GetMaxByteCount(s.Length);
            if (utf8Buffer.Length < max) utf8Buffer = new byte[Math.Max(max, utf8Buffer.Length * 2)];
            var written = Encoding.UTF8.GetBytes(s, utf8Buffer);
            text.Write(utf8Buffer, 0, written);
            text.WriteByte(0);
        }
        var writtenNames = new string[_methods.Count];
        for (var i = 0; i < _methods.Count; i++)
        {
            var name = _methods[i];
            if (reflectedIl is not null && _originOf.TryGetValue(i, out var origin) && reflectedIl.Contains(origin))
                name = FormatIlFrame(Module(origin.Owner), MetadataTokens.MethodDefinitionHandle(origin.Rid), parameterNames: true).Name;
            writtenNames[i] = name;
            WriteUtf8Z(name);
        }
        // Only pack DiagnosticMethodInfo (name, declaring type, assembly) triples when the program lowers
        // csrt_trace_frame_dmi (DiagnosticMethodInfo or StackFrame); runtime/eh.c leaves the tail NULL when omitted.
        // For name/type columns: 0 = derive from the written frame string; for type, 1..3 = derive and replace the
        // last 1..3 depth-0 '.' separators with '+' (nested types); 4+p = deduplicated name/type pool[p].
        // Assemblies use their own compact pool (0..K-1) with zig-zag delta ULEB128 encoding.
        if (!Native.LLVMGetNamedFunction(m.Module.Ref, "csrt_trace_frame_dmi").IsNull)
        {
            static void WriteUleb128(MemoryStream s, ulong v)
            {
                do
                {
                    byte b = (byte)(v & 0x7Fu);
                    v >>= 7;
                    if (v != 0) b |= 0x80;
                    s.WriteByte(b);
                } while (v != 0);
            }
            static bool TryDeriveDmi(string frame, out string derivedType, out string derivedName)
            {
                derivedType = "";
                derivedName = "";
                int paren = frame.IndexOf('(');
                if (paren <= 0) return false;
                int nameEnd = paren;
                if (frame[nameEnd - 1] == ']')
                {
                    int d = 0, j = nameEnd - 1;
                    for (; j >= 0; j--)
                    {
                        if (frame[j] == ']') d++;
                        else if (frame[j] == '[') { d--; if (d == 0) break; }
                    }
                    if (j <= 0 || d != 0) return false;
                    nameEnd = j;
                }
                int depth = 0, dot = -1;
                for (int j = nameEnd - 1; j >= 0; j--)
                {
                    char c = frame[j];
                    if (c is ']' or '>') depth++;
                    else if (c is '[' or '<') { if (depth > 0) depth--; }
                    else if (c == '.' && depth == 0) { dot = j; break; }
                }
                if (dot > 1 && frame[dot - 1] == '.') dot--;
                if (dot <= 0 || dot + 1 >= nameEnd) return false;
                derivedType = frame[..dot];
                derivedName = frame[(dot + 1)..nameEnd];
                return true;
            }
            static string ReplaceLastDotsWithPlus(string s, int count)
            {
                var chars = s.ToCharArray();
                int depth = 0, rem = count;
                for (int j = chars.Length - 1; j >= 0 && rem > 0; j--)
                {
                    char c = chars[j];
                    if (c is ']' or '>') depth++;
                    else if (c is '[' or '<') { if (depth > 0) depth--; }
                    else if (c == '.' && depth == 0) { chars[j] = '+'; rem--; }
                }
                return new string(chars);
            }
            var ntMap = new Dictionary<string, uint>(StringComparer.Ordinal);
            var ntPool = new List<string>();
            uint InternNt(string s)
            {
                if (!ntMap.TryGetValue(s, out var idx))
                {
                    idx = (uint)ntPool.Count + 4u; // 0..3 are reserved for frame-string derivation
                    ntMap[s] = idx;
                    ntPool.Add(s);
                }
                return idx;
            }
            var asmMap = new Dictionary<string, uint>(StringComparer.Ordinal);
            var asmPool = new List<string>();
            uint InternAsm(string s)
            {
                if (!asmMap.TryGetValue(s, out var idx))
                {
                    idx = (uint)asmPool.Count;
                    asmMap[s] = idx;
                    asmPool.Add(s);
                }
                return idx;
            }
            var count = _dmi.Count;
            var nameCol = new uint[count];
            var typeCol = new uint[count];
            var asmCol = new uint[count];
            for (var i = 0; i < count; i++)
            {
                var (dmiName, dmiType, dmiAsm) = _dmi[i];
                var hasDerived = TryDeriveDmi(writtenNames[i], out var derivedType, out var derivedName);
                nameCol[i] = hasDerived && string.Equals(derivedName, dmiName, StringComparison.Ordinal) ? 0u : InternNt(dmiName);
                uint typeCode = uint.MaxValue;
                if (hasDerived)
                {
                    if (string.Equals(derivedType, dmiType, StringComparison.Ordinal))
                        typeCode = 0u;
                    else if (dmiType.Length == derivedType.Length && dmiType.Contains('+'))
                    {
                        for (int k = 1; k <= 3; k++)
                        {
                            if (string.Equals(ReplaceLastDotsWithPlus(derivedType, k), dmiType, StringComparison.Ordinal))
                            {
                                typeCode = (uint)k;
                                break;
                            }
                        }
                    }
                }
                typeCol[i] = typeCode != uint.MaxValue ? typeCode : InternNt(dmiType);
                asmCol[i] = InternAsm(dmiAsm);
            }
            WriteUleb128(text, (ulong)ntPool.Count);
            foreach (var s in ntPool) WriteUtf8Z(s);
            WriteUleb128(text, (ulong)asmPool.Count);
            foreach (var s in asmPool) WriteUtf8Z(s);
            for (var i = 0; i < count; i++) WriteUleb128(text, nameCol[i]);
            for (var i = 0; i < count; i++) WriteUleb128(text, typeCol[i]);
            long prevAsm = 0;
            for (var i = 0; i < count; i++)
            {
                long cur = asmCol[i];
                long delta = cur - prevAsm;
                ulong zz = (ulong)((delta << 1) ^ (delta >> 63));
                WriteUleb128(text, zz);
                prevAsm = cur;
            }
        }
        var compressed = new MemoryStream();
        using (var deflate = new System.IO.Compression.DeflateStream(compressed, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(text.GetBuffer(), 0, (int)text.Length);
        LLVMValueRef Global(string name, LLVMValueRef init) =>
            m.Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Internal);
        // The inlined frames (InlinedFramePairs): delta-encoded sorted (inlinee << 32 | inliner), DEFLATE-compressed.
        var inlined = InlinedFramePairs();
        LLVMValueRef pairs;
        int inlinedCompressedSize = 0;
        if (inlined.Count == 0)
        {
            pairs = LlvmContext.Null(l.Ptr);
        }
        else
        {
            var rawInlined = new byte[checked(inlined.Count * 8)];
            ulong prev = 0;
            for (var i = 0; i < inlined.Count; i++)
            {
                var value = ((ulong)(uint)inlined[i].Inlinee << 32) | (uint)inlined[i].Inliner;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(rawInlined.AsSpan(i * 8, 8), value - prev);
                prev = value;
            }
            var inlinedCompressed = new MemoryStream();
            using (var deflate = new System.IO.Compression.DeflateStream(inlinedCompressed, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(rawInlined, 0, rawInlined.Length);
            inlinedCompressedSize = checked((int)inlinedCompressed.Length);
            pairs = Global("csharpc.trace.inlined", l.ConstBytes(inlinedCompressed.ToArray()));
            Native.LLVMSetUnnamedAddress(pairs, 2);
        }
        var namesGlobal = Global("csharpc.trace.names", l.ConstBytes(compressed.ToArray()));
        Native.LLVMSetUnnamedAddress(namesGlobal, 2);
        return l.ConstStruct(namesGlobal,
            l.ConstInt(l.I32, compressed.Length), l.ConstInt(l.I32, text.Length), l.ConstInt(l.I32, _methods.Count), l.ConstInt(l.I32, inlined.Count),
            l.ConstInt(l.I32, inlinedCompressedSize),
            Global("csharpc.trace.files", LlvmContext.ConstArray(l.Ptr, [.. _files.Select(m.CString)])), pairs);
    }
}
