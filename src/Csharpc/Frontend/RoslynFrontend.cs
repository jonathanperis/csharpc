using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Csharpc.Frontend;

/// <summary>
/// csharpc does not reimplement C# parsing or semantic analysis: Roslyn *is* the C# front-end,
/// just as gofrontend is shared by gc-go and gollvm. We take Roslyn's fully bound and
/// lowered program (IOperation + ControlFlowGraph) and own everything after it.
/// See docs/adr/0001-roslyn-as-frontend.md.
/// </summary>
public static class RoslynFrontend
{
    /// <summary>The synthesized SDK AssemblyInfo (FrontendSettings.AssemblyInfo).</summary>
    public const string AssemblyInfoTreePath = "<assembly-info>.g.cs";

    /// <summary>Same set the .NET SDK injects for &lt;ImplicitUsings&gt;enable&lt;/ImplicitUsings&gt; console apps.</summary>
    private const string ImplicitUsings = """
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;
        """;

    public static CSharpCompilation Analyze(IReadOnlyList<string> files, bool implicitUsings, IEnumerable<string> defines) =>
        Analyze(new FrontendSettings
        {
            Files = files,
            Defines = [.. defines],
            GlobalUsings = implicitUsings ? ImplicitUsings : null,
        });

    /// <summary>Default SDK implicit usings, for callers without a project file.</summary>
    public static string DefaultImplicitUsings => ImplicitUsings;

    public static CSharpCompilation Analyze(FrontendSettings settings)
    {
        var languageVersion = LanguageVersionOf(settings.LanguageVersion);

        var features = MergedFeatures(settings);
        var parseOptions = ParseOptions(languageVersion, settings.Defines, features);

        // Each project's files are parsed with that project's own symbols (DefineConstants).
        s_parsed.Clear();
        List<(string Path, CSharpParseOptions Options)> projectFiles = [];
        foreach (var project in settings.Projects)
        {
            var projectOptions = ParseOptions(LanguageVersionOf(project.LanguageVersion), project.Defines, features);
            foreach (var f in project.Files)
                if (s_parsed.TryAdd(Path.GetFullPath(f), null!)) projectFiles.Add((Path.GetFullPath(f), projectOptions));
        }
        // The corelib also sees the target OS (CSHARPC_TARGET_*), for per-OS libc constants and layouts.
        var coreLibOptions = parseOptions.WithPreprocessorSymbols(parseOptions.PreprocessorSymbolNames.Concat(settings.CoreLibDefines).ToArray());
        var looseFiles = settings.Files.Select(Path.GetFullPath).Where(f => !s_parsed.ContainsKey(f)).ToList();
        var coreLibFiles = settings.CoreLibAsIl ? [] : CoreLibFiles();
        // Read and parse everything in parallel (the corelib alone is ~4.5 MB of C#); trees keep their order.
        List<(string FilePath, string TreePath, CSharpParseOptions Options)> inputs =
        [
            .. projectFiles.Select(f => (f.Path, f.Path, f.Options)),
            .. looseFiles.Select(f => (f, f, parseOptions)),
            .. coreLibFiles.Select(f => (f.File, f.TreePath, coreLibOptions)),
        ];
        var parsed = new SyntaxTree[inputs.Count];
        Parallel.For(0, inputs.Count, Driver.Parallelism.Options, i =>
            parsed[i] = CSharpSyntaxTree.ParseText(File.ReadAllText(inputs[i].FilePath), inputs[i].Options, path: inputs[i].TreePath));
        for (var i = 0; i < projectFiles.Count; i++) s_parsed[inputs[i].TreePath] = parsed[i];
        var loose = projectFiles.Count;
        List<SyntaxTree> trees = [.. settings.Files.Select(f => s_parsed.TryGetValue(Path.GetFullPath(f), out var tree) ? tree : parsed[loose++])];
        if (settings.GlobalUsings is { Length: > 0 } usings)
            trees.Add(CSharpSyntaxTree.ParseText(usings, parseOptions, path: "<global-usings>.g.cs"));
        if (settings.AssemblyInfo is { Length: > 0 } assemblyInfo)
            trees.Add(CSharpSyntaxTree.ParseText(assemblyInfo, parseOptions, path: AssemblyInfoTreePath));
        trees.AddRange(parsed[(projectFiles.Count + looseFiles.Count)..]);

        var nullable = NullableOf(settings.Nullable);
        var options = new CSharpCompilationOptions(OutputKind.ConsoleApplication,
            nullableContextOptions: nullable,
            allowUnsafe: settings.AllowUnsafe,
            optimizationLevel: OptimizationLevel.Release,
            mainTypeName: settings.MainTypeName,
            specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic> { ["CS8019"] = ReportDiagnostic.Suppress });

        var name = settings.AssemblyName ?? (settings.Files.Count > 0 ? Path.GetFileNameWithoutExtension(settings.Files[0]) : "program");
        var (frameworkRefs, facadeRefs) = ResolveReferences(settings);
        var compilation = CSharpCompilation.Create(name, trees, [.. frameworkRefs, .. settings.IlReferences, .. facadeRefs], options);
        // ResourceManager.GetObject of preserialized TypeConverter strings (System.Drawing.Point from a .resx).
        if (settings.ProgramIl is null) compilation = ResourceConverters.Add(compilation, settings.ResourceTypes,
            compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? parseOptions);
        // The same for an IL program: its resources' types (internals visible).
        if (settings.ProgramIl is not null && settings.ConvertersFromIl && settings.IlSet is { } converterSet)
        {
            var symbols = compilation.WithOptions(compilation.Options.WithMetadataImportOptions(MetadataImportOptions.All));
            converterSet.Bind(symbols);
            compilation = ResourceConverters.AddFromIl(compilation, symbols, settings.ResourceTypes,
                compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? parseOptions);
        }
        // Dynamic call sites in IL bind at a position of their own (IlDynamicBinding).
        if (IlDynamicBinding.Needed(settings.IlSet))
            compilation = compilation.AddSyntaxTrees(IlDynamicBinding.Tree(compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? parseOptions));
        if (settings.Projects.Count > 1)
        {
            // Several projects: each one's generators ran on its own compilation, with its own references, options and
            // additional files (BuildProjects); the merged program gets their output next to the sources.
            var builds = BuildProjects(settings);
            HashSet<(string Name, string Text)> seen = [];
            HashSet<string> paths = new(StringComparer.Ordinal);
            List<SyntaxTree> generated = [];
            s_generatedFiles = [];
            foreach (var build in builds.Ordered)
            {
                var files = s_generatedFiles[build.ProjectPath] = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tree in build.Generated)
                {
                    // Post-initialization sources (an attribute every project's generator declares) are identical per
                    // project but would be duplicate types in one compilation.
                    if (!seen.Add((Path.GetFileName(tree.FilePath), tree.GetText().ToString()))) continue;
                    // Projects whose generated files are not rooted (no /out directory) can generate the same path: keep them apart.
                    var kept = paths.Add(tree.FilePath) ? tree : tree.WithFilePath(Path.Combine(build.AssemblyName, tree.FilePath));
                    paths.Add(kept.FilePath);
                    files.Add(Path.GetFullPath(kept.FilePath));
                    generated.Add(kept);
                }
            }
            compilation = compilation.AddSyntaxTrees(generated);
            GeneratorDiagnostics = [.. builds.Ordered.SelectMany(b => b.GeneratorDiagnostics)];
            return compilation;
        }
        // Source generators: the project's (SDK, packages), or for single files the ones the SDK runs implicitly
        // ([LibraryImport], [GeneratedRegex], [JsonSerializable]).
        compilation = SourceGenerators.Run(compilation, compilation.SyntaxTrees.Where(t => !IsCoreLibTree(t)), settings.Generators, out var generatorDiagnostics);
        GeneratorDiagnostics = [.. generatorDiagnostics];
        return compilation;
    }

    private static LanguageVersion LanguageVersionOf(string? text)
    {
        var languageVersion = LanguageVersion.Preview;
        if (text is { Length: > 0 } lv && !LanguageVersionFacts.TryParse(lv, out languageVersion))
            languageVersion = LanguageVersion.Preview;
        // Versions newer than our Roslyn knows (or "default"/"latest") fall back to preview: csharpc tracks the newest language.
        if (languageVersion is LanguageVersion.Default or LanguageVersion.Latest or LanguageVersion.LatestMajor)
            languageVersion = LanguageVersion.Preview;
        return languageVersion;
    }

    /// <summary>
    /// The /features of the program's csc command line and of every project's. Roslyn rejects a compilation whose syntax trees
    /// carry different features ("Inconsistent syntax tree features"), and the projects of a solution differ (the root's
    /// configuration binder adds InterceptorsNamespaces, its library's csc line has none), so all trees get the union.
    /// </summary>
    private static IReadOnlyDictionary<string, string> MergedFeatures(FrontendSettings settings)
    {
        Dictionary<string, string> merged = [];
        foreach (var features in settings.Projects.Select(p => p.Generators?.Features).Prepend(settings.Generators?.Features))
        {
            if (features is null) continue;
            foreach (var (key, value) in features)
                merged[key] = merged.TryGetValue(key, out var existing) && existing != value && key == "InterceptorsNamespaces"
                    ? string.Join(';', existing.Split(';').Concat(value.Split(';')).Where(n => n.Length > 0).Distinct())
                    : merged.GetValueOrDefault(key, value);
        }
        return merged;
    }

    private static CSharpParseOptions ParseOptions(LanguageVersion languageVersion, IEnumerable<string> defines, IReadOnlyDictionary<string, string>? features = null) =>
        new CSharpParseOptions(languageVersion, DocumentationMode.None, SourceCodeKind.Regular, ["CSHARPC", .. defines])
            // Accept file-based app directives (`#:property ...`, `#:package ...`) like `dotnet run app.cs`;
            // a project's /features (e.g. InterceptorsNamespaces for generated interceptors) as csc gets them.
            .WithFeatures([new("FileBasedProgram", "true"), .. (features ?? ImmutableDictionary<string, string>.Empty).Where(f => f.Key != "FileBasedProgram")]);

    internal static NullableContextOptions NullableOf(string? text) => text?.ToLowerInvariant() switch
    {
        "disable" => NullableContextOptions.Disable,
        "warnings" => NullableContextOptions.Warnings,
        "annotations" => NullableContextOptions.Annotations,
        _ => NullableContextOptions.Enable,
    };

    private static readonly Dictionary<string, SyntaxTree> s_parsed = new(StringComparer.Ordinal);

    /// <summary>
    /// Errors that compiling several projects as one compilation can introduce although C# semantics
    /// (and the generated code) are the same: definite-assignment rules are relaxed for structs
    /// imported from another assembly (their inaccessible fields don't count; warning CS8882).
    /// </summary>
    public static readonly IReadOnlySet<string> DefiniteAssignmentErrors = new HashSet<string> { "CS0165", "CS0170", "CS0171", "CS0177", "CS0188", "CS0269" };

    /// <summary>One project's own compilation, generated trees included, and what its generators reported.</summary>
    private sealed record ProjectBuild(string ProjectPath, string AssemblyName, CSharpCompilation Compilation, IReadOnlyList<SyntaxTree> Generated, IReadOnlyList<Diagnostic> GeneratorDiagnostics);

    /// <summary>The projects' builds, dependencies first.</summary>
    private sealed record ProjectBuilds(IReadOnlyList<ProjectBuild> Ordered);

    private static (FrontendSettings Settings, ProjectBuilds Builds)? s_projectBuilds;

    private static Dictionary<string, HashSet<string>> s_generatedFiles = [];

    /// <summary>The full paths of the trees a project's own generators produced (they belong to its assembly: Type.Assembly).</summary>
    public static IReadOnlySet<string> GeneratedFilesOf(string projectPath) =>
        s_generatedFiles.TryGetValue(projectPath, out var files) ? files : new HashSet<string>();

    /// <summary>
    /// Each project compiled on its own, as `dotnet build` does: referencing the compilations of the projects it
    /// references, with its own parse options, and with its own source generators run on that compilation (its
    /// analyzers, global options, additional files). The generated trees are folded into the merged program
    /// (Analyze), and the compilations are what ProjectDiagnostics reports on; computed once per settings.
    /// </summary>
    private static ProjectBuilds BuildProjects(FrontendSettings settings)
    {
        if (s_projectBuilds is { } cached && ReferenceEquals(cached.Settings, settings)) return cached.Builds;
        var byPath = settings.Projects.ToDictionary(p => p.ProjectPath, StringComparer.Ordinal);
        var built = new Dictionary<string, ProjectBuild>(StringComparer.Ordinal);
        var metaRefs = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var building = new HashSet<string>(StringComparer.Ordinal);
        List<ProjectBuild> ordered = [];
        var (frameworkRefs, facadeRefs) = ResolveReferences(settings);
        var mergedFeatures = MergedFeatures(settings);
        foreach (var project in settings.Projects) Build(project);
        var result = new ProjectBuilds(ordered);
        s_projectBuilds = (settings, result);
        return result;

        ProjectBuild Build(ProjectUnit project)
        {
            if (built.TryGetValue(project.ProjectPath, out var existing)) return existing;
            if (!building.Add(project.ProjectPath))
                throw new Csharpc.CodeGen.CompileError("CSLLVM0004", $"cyclic ProjectReference involving '{project.ProjectPath}'", null);
            try
            {
                List<MetadataReference> references = [.. frameworkRefs, .. settings.IlReferences, .. facadeRefs];
                // Roslyn's per-project compilation mirrors MSBuild's transitive ProjectReference closure (dependencies first, deduplicated),
                // unless DisableTransitiveProjectReferences restricts the project to its direct references.
                List<ProjectUnit> transitive = [];
                var seen = new HashSet<string>(StringComparer.Ordinal);
                void Collect(ProjectUnit current, bool recurse)
                {
                    if (!visiting.Add(current.ProjectPath))
                        throw new Csharpc.CodeGen.CompileError("CSLLVM0004", $"cyclic ProjectReference involving '{current.ProjectPath}'", null);
                    foreach (var reference in current.References)
                        if (byPath.TryGetValue(reference, out var dep))
                        {
                            if (visiting.Contains(reference))
                                throw new Csharpc.CodeGen.CompileError("CSLLVM0004", $"cyclic ProjectReference involving '{reference}'", null);
                            if (seen.Add(reference))
                            {
                                if (recurse) Collect(dep, recurse: true);
                                transitive.Add(dep);
                            }
                        }
                    visiting.Remove(current.ProjectPath);
                }
                Collect(project, recurse: !project.DisableTransitiveProjectReferences);
                foreach (var dep in transitive)
                {
                    var depBuild = Build(dep);
                    if (!metaRefs.TryGetValue(dep.ProjectPath, out var metaRef))
                        metaRefs[dep.ProjectPath] = metaRef = depBuild.Compilation.ToMetadataReference();
                    references.Add(metaRef);
                }
                var parseOptions = ParseOptions(LanguageVersionOf(project.LanguageVersion), project.Defines, mergedFeatures);
                List<SyntaxTree> trees = [.. project.Files.Select(f => s_parsed[Path.GetFullPath(f)])];
                if (project.GlobalUsings is { Length: > 0 } usings)
                    trees.Add(CSharpSyntaxTree.ParseText(usings, parseOptions, path: "<global-usings>.g.cs"));
                if (project.AssemblyInfo is { Length: > 0 } assemblyInfo)
                    trees.Add(CSharpSyntaxTree.ParseText(assemblyInfo, parseOptions, path: AssemblyInfoTreePath));
                var options = new CSharpCompilationOptions(project.IsRoot ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableOf(project.Nullable),
                    allowUnsafe: project.AllowUnsafe,
                    optimizationLevel: OptimizationLevel.Release,
                    mainTypeName: project.IsRoot ? settings.MainTypeName : null,
                    specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic> { ["CS8019"] = ReportDiagnostic.Suppress });
                var compilation = CSharpCompilation.Create(project.AssemblyName, trees, references, options);
                var withGenerated = SourceGenerators.Run(compilation, trees, project.Generators, out var generatorDiagnostics);
                return built[project.ProjectPath] = Record(new ProjectBuild(project.ProjectPath, project.AssemblyName, withGenerated, [.. withGenerated.SyntaxTrees.Except(compilation.SyntaxTrees)], [.. generatorDiagnostics]));
            }
            finally
            {
                building.Remove(project.ProjectPath);
            }
        }

        ProjectBuild Record(ProjectBuild build)
        {
            ordered.Add(build);
            return build;
        }
    }

    /// <summary>
    /// What `dotnet build` reports: each project compiled on its own, referencing the compilations
    /// of the projects it references (csharpc still generates code from one merged compilation, which
    /// gets the generated trees of these).
    /// </summary>
    public static ImmutableArray<Diagnostic> ProjectDiagnostics(FrontendSettings settings)
    {
        var builds = BuildProjects(settings).Ordered;
        var work = new List<(CSharpCompilation Compilation, SyntaxTree Tree)>();
        var slices = new (int Start, int Count)[builds.Count];
        for (var b = 0; b < builds.Count; b++)
        {
            var trees = builds[b].Compilation.SyntaxTrees;
            slices[b] = (work.Count, trees.Length);
            foreach (var tree in trees) work.Add((builds[b].Compilation, tree));
        }
        var perTree = new ImmutableArray<Diagnostic>[work.Count];
        Parallel.For(0, work.Count, Driver.Parallelism.Options, i =>
            perTree[i] = work[i].Compilation.GetSemanticModel(work[i].Tree).GetDiagnostics());
        var builder = ImmutableArray.CreateBuilder<Diagnostic>();
        for (var b = 0; b < builds.Count; b++)
        {
            builder.AddRange(builds[b].GeneratorDiagnostics);
            var (start, count) = slices[b];
            for (var i = 0; i < count; i++) builder.AddRange(perTree[start + i]);
        }
        return builder.ToImmutable();
    }

    private static (FrontendSettings Settings, ImmutableArray<MetadataReference> Framework, ImmutableArray<MetadataReference> Facades)? s_resolvedReferences;

    private static (ImmutableArray<MetadataReference> Framework, ImmutableArray<MetadataReference> Facades) ResolveReferences(FrontendSettings settings)
    {
        if (s_resolvedReferences is { } cached && ReferenceEquals(cached.Settings, settings))
            return (cached.Framework, cached.Facades);
        var framework = FrameworkReferences(settings).ToImmutableArray();
        var facades = settings.IlReferences.Count > 0 ? CoreLibFacade.For(settings.IlReferences, framework).ToImmutableArray() : [];
        s_resolvedReferences = (settings, framework, facades);
        return (framework, facades);
    }

    /// <summary>
    /// The reference assemblies, minus those an IL reference replaces: an implementation assembly of the
    /// framework given with -r (e.g. the shared framework's Microsoft.Extensions.Primitives.dll) is bound
    /// and compiled from IL instead of its reference-pack facade.
    /// </summary>
    private static IEnumerable<MetadataReference> FrameworkReferences(FrontendSettings settings)
    {
        IEnumerable<MetadataReference> all = ReferenceAssemblies();
        // Other shared frameworks (<FrameworkReference Include="Microsoft.AspNetCore.App" />) bind against their
        // reference packs too, as csc does: the SDK's implicit global usings name namespaces of assemblies the
        // program may not use (FrameworkIl only takes the used ones from IL).
        foreach (var framework in settings.SharedFrameworks) all = all.Concat(SharedFrameworkReferences(framework));
        if (settings.IlReferences.Count == 0) return all;
        var replaced = settings.IlReferences.OfType<PortableExecutableReference>()
            .Select(r => Path.GetFileNameWithoutExtension(r.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // An implementation that also forwards types to CoreLib (System.Collections) brings a renamed copy of its twin for those (TwinReference.cs).
        return all.Where(r => r is not PortableExecutableReference pe || !replaced.Contains(Path.GetFileNameWithoutExtension(pe.FilePath)))
            .Concat(TwinReference.For(settings.IlReferences, ReferenceAssemblies()));
    }

    private static readonly Dictionary<string, ImmutableArray<MetadataReference>> s_frameworkReferences = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The reference assemblies of packs/&lt;framework&gt;.Ref (empty when the SDK has no such pack).</summary>
    private static ImmutableArray<MetadataReference> SharedFrameworkReferences(string framework)
    {
        lock (s_frameworkReferences)
        {
            if (s_frameworkReferences.TryGetValue(framework, out var cached)) return cached;
            var dir = FindReferencePack(framework + ".Ref");
            return s_frameworkReferences[framework] = dir is null ? [] :
                [.. Directory.EnumerateFiles(dir, "*.dll").Order().Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
        }
    }

    /// <summary>Diagnostics reported by source generators during the last Analyze call.</summary>
    public static IReadOnlyList<Diagnostic> GeneratorDiagnostics { get; private set; } = [];

    /// <summary>
    /// The shadow corelib (src/Csharpc/corelib/**.cs, shipped next to the compiler): C# implementations
    /// of BCL types that codegen redirects library symbols to (CodeGen/CoreLib.cs). Parsed with the
    /// user's options so the compilation stays consistent; written in conservative C# for that reason.
    /// Only the members a program actually uses get bound and lowered.
    /// </summary>
    internal static List<(string File, string TreePath)> CoreLibFiles()
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_NO_CORELIB") == "1") return [];
        var dir = Path.Combine(AppContext.BaseDirectory, "corelib");
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories).Order()
            .Select(file => (file, CodeGen.CoreLib.TreePrefix + Path.GetRelativePath(dir, file)))];
    }

    public static bool IsCoreLibTree(SyntaxTree tree) => tree.FilePath.StartsWith(CodeGen.CoreLib.TreePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Diagnostics for the user's sources only. The corelib is bound lazily, member by member, as
    /// codegen needs it (set CSHARPC_CHECK_CORELIB=1 to validate the whole corelib instead).
    /// </summary>
    public static ImmutableArray<Diagnostic> UserDiagnostics(CSharpCompilation compilation)
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_CHECK_CORELIB") == "1") return compilation.GetDiagnostics();
        var builder = ImmutableArray.CreateBuilder<Diagnostic>();
        builder.AddRange(GeneratorDiagnostics);
        // Trees bind independently (Roslyn is thread-safe); diagnostics keep the tree order.
        var trees = compilation.SyntaxTrees.Where(t => !IsCoreLibTree(t)).ToArray();
        var perTree = new ImmutableArray<Diagnostic>[trees.Length];
        Parallel.For(0, trees.Length, Driver.Parallelism.Options, i => perTree[i] = compilation.GetSemanticModel(trees[i]).GetDiagnostics());
        foreach (var diagnostics in perTree) builder.AddRange(diagnostics);
        return builder.ToImmutable();
    }

    /// <summary>
    /// The .NET 11 reference assemblies Roslyn binds user code against. The metadata only drives
    /// overload resolution and typing; none of that IL is ever compiled. Preferred source: the SDK's
    /// reference pack (packs/Microsoft.NETCore.App.Ref/&lt;ver&gt;/ref/net11.0) — the exact API surface a
    /// normal build uses, and it works when csharpc itself runs as a NativeAOT executable, where there
    /// is no TRUSTED_PLATFORM_ASSEMBLIES list. Fallback: the framework csharpc runs on.
    /// Override with CSHARPC_REFERENCES=&lt;directory of reference assemblies&gt;.
    /// </summary>
    internal static ImmutableArray<MetadataReference> ReferenceAssemblies() => s_references ??= LoadReferences();

    private static ImmutableArray<MetadataReference>? s_references;

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var dir = Environment.GetEnvironmentVariable("CSHARPC_REFERENCES") is { Length: > 0 } explicitDir ? explicitDir : FindReferencePack();
        if (dir is not null)
            return [.. Directory.EnumerateFiles(dir, "*.dll").Order()
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];

        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator);
        return [.. tpa
            .Where(p => p.Length > 0 && p.StartsWith(runtimeDir, StringComparison.Ordinal))
            .Where(p => Path.GetFileName(p) is var n && (n.StartsWith("System.", StringComparison.Ordinal) || n is "netstandard.dll" or "mscorlib.dll"))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    }

    /// <summary>
    /// Newest net11.0 reference pack: a release bundle's <c>ref/net11.0</c> next to the executable
    /// (so NativeAOT installs need no SDK), then the usual dotnet installation roots.
    /// </summary>
    private static string? FindReferencePack(string pack = "Microsoft.NETCore.App.Ref")
    {
        if (string.Equals(pack, "Microsoft.NETCore.App.Ref", StringComparison.OrdinalIgnoreCase))
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, "ref", "net11.0");
            if (Directory.Exists(bundled) && Directory.EnumerateFiles(bundled, "*.dll").Any())
                return bundled;
        }

        IEnumerable<string?> roots =
        [
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            DotnetOnPath(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet11"),
            "/usr/share/dotnet", "/usr/lib/dotnet", "/usr/local/share/dotnet",
        ];
        return roots.Where(r => r is not null && Directory.Exists(Path.Combine(r, "packs", pack)))
            .SelectMany(r => Directory.EnumerateDirectories(Path.Combine(r!, "packs", pack)))
            .Select(versionDir => (Version: ParseVersion(Path.GetFileName(versionDir)), Dir: Path.Combine(versionDir, "ref", "net11.0")))
            .Where(c => c.Version.Major == 11 && Directory.Exists(c.Dir))
            .OrderByDescending(c => c.Version)
            .Select(c => c.Dir)
            .FirstOrDefault();
    }

    internal static Version ParseVersion(string text) =>
        Version.TryParse(text.Split('-')[0], out var v) ? v : new Version(0, 0);

    private static string? DotnetOnPath()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0) continue;
            var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (!File.Exists(candidate)) continue;
            var resolved = new FileInfo(candidate).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? candidate;
            return Path.GetDirectoryName(resolved);
        }
        return null;
    }
}

/// <summary>Everything the front-end needs; produced from CLI arguments or an evaluated project.</summary>
public sealed record FrontendSettings
{
    public required IReadOnlyList<string> Files { get; init; }
    public IReadOnlyList<string> Defines { get; init; } = [];
    /// <summary>Extra symbols for the corelib only (the target OS); user code sees what .NET defines.</summary>
    public IReadOnlyList<string> CoreLibDefines { get; init; } = [];
    /// <summary>The corelib is a precompiled assembly among <see cref="IlReferences"/> (ADR 0015), not parsed from source.</summary>
    public bool CoreLibAsIl { get; init; }
    public string? LanguageVersion { get; init; }
    public string? Nullable { get; init; }
    public bool AllowUnsafe { get; init; } = true;
    /// <summary>Source of a synthesized global-usings file (null = none).</summary>
    public string? GlobalUsings { get; init; }
    public string? AssemblyName { get; init; }
    /// <summary>
    /// Version in the assembly's identity (Type.Assembly.FullName), as the SDK's generated AssemblyInfo
    /// sets it; "source" = from the program's own [AssemblyVersion]; null = unknown at compile time.
    /// </summary>
    public string? AssemblyVersion { get; init; } = "1.0.0.0";
    /// <summary>
    /// The SDK-generated AssemblyInfo source of the program's (root) assembly — `[assembly: AssemblyCompany(...)]`
    /// and the other GenerateAssemblyInfo attributes — compiled in as `dotnet build` does; null = none.
    /// </summary>
    public string? AssemblyInfo { get; init; }
    /// <summary>Type whose Main is the entry point (&lt;StartupObject&gt;); null = the only one.</summary>
    public string? MainTypeName { get; init; }
    /// <summary>The root project and the projects it references, when there are several.</summary>
    public IReadOnlyList<ProjectUnit> Projects { get; init; } = [];
    /// <summary>Assemblies without sources, compiled from IL (Frontend/Il, docs/adr/0010-il-frontend.md).</summary>
    public IReadOnlyList<MetadataReference> IlReferences { get; init; } = [];
    /// <summary>The loaded IL assemblies (null: none) and, for `csharpc app.dll`, the program's own.</summary>
    public Il.IlAssemblySet? IlSet { get; init; }
    public Il.IlAssembly? ProgramIl { get; init; }
    /// <summary>Paths of the assemblies to compile from IL (-r, project &lt;Reference&gt; items).</summary>
    public IReadOnlyList<string> IlReferencePaths { get; init; } = [];
    /// <summary>
    /// Shared frameworks besides Microsoft.NETCore.App (&lt;FrameworkReference&gt;, --framework): their
    /// assemblies are compiled from IL when the program uses them (FrameworkIl).
    /// </summary>
    public IReadOnlyList<string> SharedFrameworks { get; init; } = [];
    /// <summary>
    /// The runtimeconfig.json `configProperties` the SDK would write (RuntimeHostConfigurationOption
    /// items): what AppContext.GetData/TryGetSwitch see at startup.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> RuntimeConfig { get; init; } = [];
    /// <summary>
    /// The files the projects embed as manifest resources (EmbeddedResource items: .resx already converted to
    /// .resources by the SDK's GenerateResource, as csc's /resource: arguments name them).
    /// </summary>
    public IReadOnlyList<ProgramResource> EmbeddedResources { get; init; } = [];
    /// <summary>
    /// Native libraries the program's packages ship for its target (runtimes/&lt;rid&gt;/native, a deployed app's
    /// native files): copied next to the executable, where P/Invoke probing finds them as .NET's does.
    /// </summary>
    public IReadOnlyList<string> NativeAssets { get; init; } = [];
    /// <summary>
    /// The full names of the types the embedded .resources files hold as TypeConverter strings (ResourceConverters.TypeNames):
    /// the front end generates their conversions, and FrameworkIl takes the framework assemblies that define them.
    /// </summary>
    public IReadOnlyList<string> ResourceTypes { get; init; } = [];
    /// <summary>The IL program's converter hooks are generated (its resources name converted types, or it calls TypeDescriptor.GetConverter) in a compilation that sees its internals.</summary>
    public bool ConvertersFromIl { get; init; }
    /// <summary>
    /// How `dotnet build` would compile and describe the program (stack-trace names and lines);
    /// null for single files, decided by the configuration (`dotnet run app.cs`).
    /// </summary>
    public DebugSymbolSettings? Symbols { get; init; }
    /// <summary>
    /// The project's source generators and their inputs, as csc gets them (null: single files, which get
    /// the SDK's implicit LibraryImport/JSON/[GeneratedRegex] generators). With several projects, the root's
    /// (each project's own are in <see cref="ProjectUnit.Generators"/>, run on its own compilation).
    /// </summary>
    public GeneratorInputs? Generators { get; init; }
}

/// <summary>The project properties that decide what .NET's stack traces show (CodeGen/StackTraces.cs).</summary>
public sealed record DebugSymbolSettings
{
    /// <summary>&lt;Optimize&gt; (true in Release): Roslyn emits optimized IL, with fewer sequence points.</summary>
    public bool Optimize { get; init; }
    /// <summary>A PDB is written (DebugType not none): frames end in " in file:line N".</summary>
    public bool HasPdb { get; init; } = true;
    /// <summary>&lt;PathMap&gt; ("from=to,..."): the document paths the PDB records.</summary>
    public string? PathMap { get; init; }
    /// <summary>&lt;CopyDebugSymbolFilesFromPackages&gt;: the build copies NuGet packages' PDBs beside their
    /// assemblies, so .NET finds them (frames of package code then have lines).</summary>
    public bool PackagePdbs { get; init; }
}

/// <summary>One project's own compilation settings (projects keep them when folded into one program).</summary>
/// <summary>A file a project embeds in its assembly: the owning assembly, the manifest resource name, the file.</summary>
public sealed record ProgramResource(string Assembly, string Name, string Path);

public sealed record ProjectUnit
{
    public required string ProjectPath { get; init; }
    public required string AssemblyName { get; init; }
    public required bool IsRoot { get; init; }
    /// <summary>See FrontendSettings.AssemblyVersion.</summary>
    public string? AssemblyVersion { get; init; } = "1.0.0.0";
    /// <summary>See FrontendSettings.AssemblyInfo.</summary>
    public string? AssemblyInfo { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    public IReadOnlyList<string> Defines { get; init; } = [];
    public string? LanguageVersion { get; init; }
    public string? Nullable { get; init; }
    public bool AllowUnsafe { get; init; }
    public string? GlobalUsings { get; init; }
    /// <summary>Full paths of the referenced projects.</summary>
    public IReadOnlyList<string> References { get; init; } = [];
    /// <summary>True when MSBuild's DisableTransitiveProjectReferences restricts this project to direct references.</summary>
    public bool DisableTransitiveProjectReferences { get; init; }
    /// <summary>See FrontendSettings.Generators.</summary>
    public GeneratorInputs? Generators { get; init; }
}
