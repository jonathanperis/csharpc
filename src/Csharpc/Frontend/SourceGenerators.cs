extern alias JsonGenerator;
extern alias RegexGenerator;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Csharpc.Frontend;

/// <summary>
/// What csc gets for source generators in a project build (ProjectLoader reads it from the csc command
/// line the SDK's CoreCompile target computes): the /analyzer assemblies after the SDK's own selection
/// (targeting packs, NuGet packages' analyzers folders, the Razor SDK's generator), the /additionalfile
/// items (.cshtml/.razor for Razor), the /analyzerconfig files (the GeneratedMSBuildEditorConfig with the
/// build_property.* / build_metadata.* options, .editorconfig and .globalconfig files) and the /features
/// (InterceptorsNamespaces for the interceptors the request-delegate and configuration-binder generators emit).
/// </summary>
public sealed record GeneratorInputs
{
    public IReadOnlyList<string> Analyzers { get; init; } = [];
    public IReadOnlyList<string> AdditionalFiles { get; init; } = [];
    public IReadOnlyList<string> AnalyzerConfigFiles { get; init; } = [];
    public IReadOnlyDictionary<string, string> Features { get; init; } = ImmutableDictionary<string, string>.Empty;
    /// <summary>csc's base directory for generated files (its /out directory): generated trees' paths, as PDBs and stack traces show them.</summary>
    public string? GeneratedFilesDirectory { get; init; }
    /// <summary>True when MSBuild already ran this project's source generators (even if they emitted zero files).</summary>
    public bool PreGenerated { get; init; }
    /// <summary>Pre-emitted .g.cs files from MSBuild -t:Build -p:EmitCompilerGeneratedFiles=true when standalone NativeAOT delegates third-party source generators.</summary>
    public IReadOnlyList<string> PreGeneratedFiles { get; init; } = [];
}

/// <summary>
/// Runs Roslyn source generators over the program, as csc does, and compiles the generated C# with the
/// user's code: e.g. LibraryImport marshalling or Razor templates are ordinary C# lowered by csharpc (no
/// special casing in codegen). A project brings its generators (<see cref="GeneratorInputs"/>); single
/// files get the ones the SDK runs for every project, from the Microsoft.NETCore.App.Ref pack.
/// </summary>
public static class SourceGenerators
{
    /// <summary>
    /// Single files: generators worth running, keyed by the attribute that triggers them. The SDK's JSON and
    /// LibraryImport and Regex generators are linked into csharpc (<see cref="LinkedGenerator"/>). The Regex one writes
    /// RegexRunner-derived classes, which run against the framework's own System.Text.RegularExpressions (compiled from IL).
    /// </summary>
    private static readonly (string Trigger, string Assembly)[] s_generators =
    [
        ("LibraryImport", LibraryImportGeneratorAssembly),
        ("GeneratedRegex", RegexGeneratorAssembly),
        ("JsonSerializable", JsonGeneratorAssembly),
    ];

    private const string LibraryImportGeneratorAssembly = "Microsoft.Interop.LibraryImportGenerator.dll";
    private const string JsonGeneratorAssembly = "System.Text.Json.SourceGeneration.dll";
    private const string RegexGeneratorAssembly = "System.Text.RegularExpressions.Generator.dll";

    public static CSharpCompilation Run(CSharpCompilation compilation, IEnumerable<SyntaxTree> userTrees, GeneratorInputs? inputs, out IReadOnlyList<Diagnostic> diagnostics)
    {
        diagnostics = [];
        if (Environment.GetEnvironmentVariable("CSHARPC_NO_GENERATORS") == "1") return compilation;
        if (inputs is { PreGenerated: true })
        {
            if (inputs.PreGeneratedFiles.Count == 0) return compilation;
            var preParseOptions = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? new CSharpParseOptions(LanguageVersion.Preview);
            List<Diagnostic> preDiags = [];
            List<SyntaxTree> preTrees = [];
            foreach (var file in inputs.PreGeneratedFiles)
            {
                if (!File.Exists(file))
                {
                    preDiags.Add(Error("CS0006", $"Pre-generated source file '{file}' could not be found"));
                    continue;
                }
                using var stream = File.OpenRead(file);
                var text = SourceText.From(stream, checksumAlgorithm: SourceHashAlgorithm.Sha256);
                preTrees.Add(CSharpSyntaxTree.ParseText(text, preParseOptions, path: file));
            }
            diagnostics = preDiags;
            if (preTrees.Count == 0 || preDiags.Any(d => d.Severity == DiagnosticSeverity.Error)) return compilation;
            if (Environment.GetEnvironmentVariable("CSHARPC_DUMP_GENERATED") is { Length: > 0 } preDumpDir)
            {
                Directory.CreateDirectory(preDumpDir);
                foreach (var tree in preTrees)
                    File.WriteAllText(Path.Combine(preDumpDir, Path.GetFileName(tree.FilePath)), tree.GetText().ToString());
            }
            return compilation.AddSyntaxTrees(preTrees);
        }
        List<Diagnostic> found = [];
        var generators = inputs is null ? DefaultGenerators(userTrees) : ProjectGenerators(compilation, inputs, found);
        if (generators.Count == 0 || found.Any(d => d.Severity == DiagnosticSeverity.Error)) { diagnostics = found; return compilation; }
        AnalyzerConfigOptionsProvider? optionsProvider = inputs is not null
            ? ConfigOptions.Create(inputs.AnalyzerConfigFiles, found)
            : null;
        if (found.Any(d => d.Severity == DiagnosticSeverity.Error)) { diagnostics = found; return compilation; }

        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        ImmutableArray<AdditionalText> additionalTexts = [];
        string? generatedDirectory = null;
        if (inputs is not null)
        {
            additionalTexts = [.. inputs.AdditionalFiles.Select(p => (AdditionalText)new AdditionalFile(p))];
            generatedDirectory = inputs.GeneratedFilesDirectory is { } dir && Path.IsPathRooted(dir) ? dir : null;
        }
        // csc disables host outputs (RegisterHostOutput is for IDEs) and roots generated files at its /out directory.
        var driver = CSharpGeneratorDriver.Create(generators, additionalTexts, parseOptions, optionsProvider,
            new GeneratorDriverOptions(IncrementalGeneratorOutputKind.Host, trackIncrementalGeneratorSteps: false, generatedDirectory));
        var ran = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);
        found.AddRange(generatorDiagnostics.Select(GeneratorFailureAsError));
        // The diagnostic carries a failed generator's exception type and message only.
        if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1")
            foreach (var result in ran.GetRunResult().Results.Where(r => r.Exception is not null))
                Console.Error.WriteLine($"[csharpc] generator {result.Generator.GetType().Name} failed: {result.Exception}");
        diagnostics = found;
        if (Environment.GetEnvironmentVariable("CSHARPC_DUMP_GENERATED") is { Length: > 0 } dumpDir)
        {
            Directory.CreateDirectory(dumpDir);
            foreach (var tree in updated.SyntaxTrees.Except(compilation.SyntaxTrees))
                File.WriteAllText(Path.Combine(dumpDir, Path.GetFileName(tree.FilePath)), tree.GetText().ToString());
        }
        return (CSharpCompilation)updated;
    }

    private static List<ISourceGenerator> DefaultGenerators(IEnumerable<SyntaxTree> userTrees)
    {
        var trees = userTrees as IReadOnlyList<SyntaxTree> ?? [.. userTrees];
        var texts = new string?[trees.Count];
        List<ISourceGenerator> generators = [];
        foreach (var (trigger, assembly) in s_generators)
        {
            if (!AnyTreeContains(trees, texts, trigger)) continue;
            generators.Add(LinkedGenerator(assembly)!);
        }
        return generators;
    }

    private static bool AnyTreeContains(IReadOnlyList<SyntaxTree> trees, string?[] texts, string needle)
    {
        for (var i = 0; i < trees.Count; i++)
        {
            var text = texts[i] ??= trees[i].GetText().ToString();
            if (text.Contains(needle, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// The SDK's generators that are linked into csharpc (they come from the Microsoft.NETCore.App.Ref pack of the SDK
    /// that built it, Csharpc.csproj): no assembly is loaded at run time, so a csharpc compiled by csharpc runs them too.
    /// </summary>
    private static ISourceGenerator? LinkedGenerator(string assemblyFile) => assemblyFile.ToLowerInvariant() switch
    {
        "system.text.json.sourcegeneration.dll" => new JsonGenerator::System.Text.Json.SourceGeneration.JsonSourceGenerator().AsSourceGenerator(),
        "microsoft.interop.libraryimportgenerator.dll" => new Microsoft.Interop.LibraryImportGenerator().AsSourceGenerator(),
        "system.text.regularexpressions.generator.dll" => new RegexGenerator::System.Text.RegularExpressions.Generator.RegexGenerator().AsSourceGenerator(),
        _ => null,
    };

    /// <summary>
    /// The linked generator for a project's /analyzer file when it is the same build (assembly version) as the linked
    /// one: it then makes the same output the file would, and needs no assembly loading. Another version (a NuGet
    /// package's own copy) is loaded from its file, as csc does.
    /// </summary>
    private static ISourceGenerator? LinkedFor(string path)
    {
        var file = Path.GetFileName(path);
        Type? marker = file.ToLowerInvariant() switch
        {
            "system.text.json.sourcegeneration.dll" => typeof(JsonGenerator::System.Text.Json.SourceGeneration.JsonSourceGenerator),
            "microsoft.interop.libraryimportgenerator.dll" => typeof(Microsoft.Interop.LibraryImportGenerator),
            "system.text.regularexpressions.generator.dll" => typeof(RegexGenerator::System.Text.RegularExpressions.Generator.RegexGenerator),
            _ => null,
        };
        if (marker is null) return null;
        try
        {
            var identity = MetadataReader.GetAssemblyName(path);
            var markerVersion = marker.Assembly.GetName().Version;
            var matches = identity.Version == markerVersion
                || (!RuntimeFeature.IsDynamicCodeSupported
                    && IsMicrosoftSignedAssembly(path)
                    && identity.Version is not null
                    && markerVersion is not null
                    && identity.Version.Major == markerVersion.Major);
            return matches ? LinkedGenerator(file) : null;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException) { return null; }
    }

    private static readonly HashSet<string> s_microsoftPublicKeyTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "adb9793829ddae60",
        "cc7b13ffcd2ddd51",
        "b03f5f7f11d50a3a",
        "31bf3856ad364e35",
    };

    /// <summary>
    /// Metadata-only check for whether an /analyzer assembly declares any Roslyn source generator
    /// ([GeneratorAttribute], ISourceGenerator, or IIncrementalGenerator), without loading it (#990).
    /// </summary>
    private static bool HasSourceGenerators(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return true;
            var reader = pe.GetMetadataReader();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                foreach (var attrHandle in type.GetCustomAttributes())
                {
                    var attr = reader.GetCustomAttribute(attrHandle);
                    var (ns, name) = ResolveAttributeType(reader, attr.Constructor);
                    if (ns == "Microsoft.CodeAnalysis" && name == "GeneratorAttribute")
                        return true;
                }
                foreach (var ifaceHandle in type.GetInterfaceImplementations())
                {
                    var iface = reader.GetInterfaceImplementation(ifaceHandle);
                    var (ns, name) = ResolveTypeName(reader, iface.Interface);
                    if (ns == "Microsoft.CodeAnalysis" && name is "ISourceGenerator" or "IIncrementalGenerator")
                        return true;
                }
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return true;
        }
    }

    private static (string? Namespace, string? Name) ResolveAttributeType(MetadataReader reader, EntityHandle ctor)
    {
        if (ctor.Kind == HandleKind.MemberReference)
        {
            var member = reader.GetMemberReference((MemberReferenceHandle)ctor);
            return ResolveTypeName(reader, member.Parent);
        }
        if (ctor.Kind == HandleKind.MethodDefinition)
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)ctor);
            return ResolveTypeName(reader, method.GetDeclaringType());
        }
        return (null, null);
    }

    private static (string? Namespace, string? Name) ResolveTypeName(MetadataReader reader, EntityHandle handle)
    {
        if (handle.Kind == HandleKind.TypeReference)
        {
            var tr = reader.GetTypeReference((TypeReferenceHandle)handle);
            return (reader.GetString(tr.Namespace), reader.GetString(tr.Name));
        }
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var td = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
            return (reader.GetString(td.Namespace), reader.GetString(td.Name));
        }
        return (null, null);
    }

    private static bool IsMicrosoftSignedAssembly(string path)
    {
        try
        {
            var token = MetadataReader.GetAssemblyName(path).GetPublicKeyToken();
            return token is { Length: > 0 } && s_microsoftPublicKeyTokens.Contains(Convert.ToHexStringLower(token));
        }
        catch (Exception e) when (e is IOException or BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when at least one /analyzer assembly requires out-of-process MSBuild delegation (not linked,
    /// contains source generators, and is not a provably unused built-in Microsoft generator).
    /// </summary>
    internal static bool NeedsExternalDelegation(GeneratorInputs inputs, IReadOnlyList<string> sourceFiles)
    {
        string?[]? fileTexts = null;
        foreach (var path in inputs.Analyzers)
        {
            if (!File.Exists(path)) continue;
            if (LinkedFor(path) is not null) continue;
            if (!HasSourceGenerators(path)) continue;
            if (CanSkipUnusedBuiltInGeneratorFromFiles(path, sourceFiles, inputs.AdditionalFiles, ref fileTexts))
                continue;
            return true;
        }
        return false;
    }

    private static bool AnyFileContains(IReadOnlyList<string> files, string?[] texts, string needle)
    {
        for (var i = 0; i < files.Count; i++)
        {
            var text = texts[i] ??= File.Exists(files[i]) ? File.ReadAllText(files[i]) : "";
            if (text.Contains(needle, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool CanSkipUnusedBuiltInGeneratorFromFiles(string path, IReadOnlyList<string> sourceFiles, IReadOnlyList<string> additionalFiles,
        ref string?[]? fileTexts)
    {
        var file = Path.GetFileName(path).ToLowerInvariant();
        if (file is not (
            "microsoft.interop.cominterfacegenerator.dll"
            or "microsoft.interop.javascript.jsimportgenerator.dll"
            or "microsoft.extensions.logging.generators.dll"
            or "microsoft.extensions.options.sourcegeneration.dll"
            or "microsoft.codeanalysis.razor.compiler.dll"))
            return false;
        if (!IsMicrosoftSignedAssembly(path)) return false;

        if (file is "microsoft.codeanalysis.razor.compiler.dll")
            return !additionalFiles.Any(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));

        fileTexts ??= new string?[sourceFiles.Count];
        return file switch
        {
            "microsoft.interop.cominterfacegenerator.dll" =>
                !AnyFileContains(sourceFiles, fileTexts, "GeneratedComInterface")
                && !AnyFileContains(sourceFiles, fileTexts, "GeneratedComClass")
                && !AnyFileContains(sourceFiles, fileTexts, "VirtualMethodIndex")
                && !AnyFileContains(sourceFiles, fileTexts, "UnmanagedObjectUnwrapper"),
            "microsoft.interop.javascript.jsimportgenerator.dll" =>
                !AnyFileContains(sourceFiles, fileTexts, "JSImport")
                && !AnyFileContains(sourceFiles, fileTexts, "JSExport"),
            "microsoft.extensions.logging.generators.dll" =>
                !AnyFileContains(sourceFiles, fileTexts, "LoggerMessage"),
            "microsoft.extensions.options.sourcegeneration.dll" =>
                !AnyFileContains(sourceFiles, fileTexts, "OptionsValidator"),
            _ => false,
        };
    }

    /// <summary>
    /// Under NativeAOT (where dynamic assembly loading is unavailable), skips known Microsoft-signed
    /// built-in SDK generators when their triggering attributes or files are provably absent from the
    /// compilation (#990). Never skips third-party assemblies or triggered generators.
    /// </summary>
    private static bool CanSkipUnusedBuiltInGenerator(string path, CSharpCompilation compilation, GeneratorInputs inputs,
        ref string?[]? sourceTexts)
    {
        var file = Path.GetFileName(path).ToLowerInvariant();
        if (file is not (
            "microsoft.interop.cominterfacegenerator.dll"
            or "microsoft.interop.javascript.jsimportgenerator.dll"
            or "microsoft.extensions.logging.generators.dll"
            or "microsoft.extensions.options.sourcegeneration.dll"
            or "microsoft.codeanalysis.razor.compiler.dll"))
            return false;
        if (!IsMicrosoftSignedAssembly(path)) return false;

        if (file is "microsoft.codeanalysis.razor.compiler.dll")
            return !inputs.AdditionalFiles.Any(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));

        var trees = compilation.SyntaxTrees;
        sourceTexts ??= new string?[trees.Length];
        return file switch
        {
            "microsoft.interop.cominterfacegenerator.dll" =>
                !AnyTreeContains(trees, sourceTexts, "GeneratedComInterface")
                && !AnyTreeContains(trees, sourceTexts, "GeneratedComClass")
                && !AnyTreeContains(trees, sourceTexts, "VirtualMethodIndex")
                && !AnyTreeContains(trees, sourceTexts, "UnmanagedObjectUnwrapper"),
            "microsoft.interop.javascript.jsimportgenerator.dll" =>
                !AnyTreeContains(trees, sourceTexts, "JSImport")
                && !AnyTreeContains(trees, sourceTexts, "JSExport"),
            "microsoft.extensions.logging.generators.dll" =>
                !AnyTreeContains(trees, sourceTexts, "LoggerMessage"),
            "microsoft.extensions.options.sourcegeneration.dll" =>
                !AnyTreeContains(trees, sourceTexts, "OptionsValidator"),
            _ => false,
        };
    }

    /// <summary>
    /// The generators of a project's /analyzer assemblies (assemblies with only analyzers contribute
    /// nothing; csharpc doesn't run analyzers, whose findings never change the program).
    /// </summary>
    private static List<ISourceGenerator> ProjectGenerators(CSharpCompilation compilation, GeneratorInputs inputs, List<Diagnostic> diagnostics)
    {
        List<ISourceGenerator> generators = [];
        string?[]? sourceTexts = null;
        var analyzers = inputs.Analyzers.ToList();
        foreach (var path in analyzers)
        {
            if (!File.Exists(path))
            {
                // csc: error CS0006 for an /analyzer file that doesn't exist.
                diagnostics.Add(Error("CS0006", $"Metadata file '{path}' could not be found"));
                continue;
            }
            if (LinkedFor(path) is { } linked)
            {
                generators.Add(linked);
                continue;
            }
            if (!HasSourceGenerators(path))
                continue;
            if (!RuntimeFeature.IsDynamicCodeSupported)
            {
                if (CanSkipUnusedBuiltInGenerator(path, compilation, inputs, ref sourceTexts))
                    continue;
                diagnostics.Add(Error("CS8034",
                    $"standalone NativeAOT csharpc cannot dynamically load source generator '{Path.GetFileName(path)}' ('{path}'); " +
                    "build through Csharpc.Sdk (dotnet publish -p:PublishCsharpc=true / UseCsharpcPublishAot=true) or compile csc's output IL (dotnet build && csharpc <app.dll>)"));
                continue;
            }
            var reference = Reference(path);
            void OnFailure(object? sender, AnalyzerLoadFailureEventArgs e)
            {
                // No analyzers at all (CS8033) is fine; anything else means a generator csc would load and run
                // is missing here, so its output would be missing too: an error, not csc's warning.
                if (e.ErrorCode == AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers) return;
                var what = e.TypeName is null ? $"analyzer assembly '{path}'" : $"generator '{e.TypeName}' from '{path}'";
                diagnostics.Add(Error(e.ErrorCode == AnalyzerLoadFailureEventArgs.FailureErrorCode.UnableToLoadAnalyzer ? "CS8034" : "CS8032",
                    $"csharpc could not load {what}: {e.Message}{(e.Exception is { } x ? $" ({x.GetType().Name}: {x.Message})" : "")}"));
            }
            reference.AnalyzerLoadFailed += OnFailure;
            try { generators.AddRange(reference.GetGenerators(LanguageNames.CSharp)); }
            finally { reference.AnalyzerLoadFailed -= OnFailure; }
        }
        // csc runs one instance per generator type; an assembly listed twice would otherwise run twice.
        return [.. generators.DistinctBy(g => g.GetGeneratorType())];
    }

    /// <summary>
    /// csc reports a generator that throws (CS8784 in Initialize, CS8785 while generating) as a warning and
    /// compiles without its output. Under csharpc that is likely csharpc's environment, not the program, and the
    /// missing output would make the program differ from `dotnet build`'s: an error.
    /// </summary>
    private static Diagnostic GeneratorFailureAsError(Diagnostic d) =>
        d.Id is "CS8784" or "CS8785" && d.Severity != DiagnosticSeverity.Error
            ? Diagnostic.Create(new DiagnosticDescriptor(d.Id, d.Descriptor.Title, "{0}", d.Descriptor.Category, DiagnosticSeverity.Error, true),
                d.Location, d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            : d;

    private static Diagnostic Error(string id, string message) =>
        Diagnostic.Create(new DiagnosticDescriptor(id, "Source generator", "{0}", "Compiler", DiagnosticSeverity.Error, true), Location.None, message);

    /// <summary>One reference per analyzer file, so generator instances (and loaded assemblies) are shared by every run.</summary>
    private static AnalyzerFileReference Reference(string path) =>
        s_references.GetOrAdd(Path.GetFullPath(path), p => new AnalyzerFileReference(p, Loader.Instance));

    private static readonly ConcurrentDictionary<string, AnalyzerFileReference> s_references = new(StringComparer.Ordinal);

    /// <summary>
    /// Loads analyzer assemblies like csc on .NET: one load context per directory, so two packages may ship
    /// different versions of the same dependency, with the compiler's own assemblies (Roslyn, the framework)
    /// shared from the host, which generators must bind to.
    /// </summary>
    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public static readonly Loader Instance = new();
        private readonly ConcurrentDictionary<string, DirectoryContext> _contexts = new(StringComparer.Ordinal);

        public void AddDependencyLocation(string fullPath) { }

        public Assembly LoadFromPath(string fullPath) =>
            _contexts.GetOrAdd(Path.GetDirectoryName(fullPath)!, d => new DirectoryContext(d)).LoadFile(fullPath);

        private static readonly string s_runtimeDirectory = Path.GetFullPath(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());

        /// <summary>An assembly of the shared framework csharpc runs on (System.*, netstandard, mscorlib ...).</summary>
        private static bool IsFrameworkAssembly(string name) =>
            File.Exists(Path.Combine(s_runtimeDirectory, name + ".dll"));

        private sealed class DirectoryContext(string directory) : AssemblyLoadContext($"csharpc analyzers: {directory}")
        {
            private readonly Dictionary<string, Assembly> _loaded = new(StringComparer.Ordinal);

            public Assembly LoadFile(string path)
            {
                lock (_loaded)
                {
                    if (!_loaded.TryGetValue(path, out var assembly))
                        _loaded[path] = assembly = HostAssembly(System.Reflection.Metadata.MetadataReader.GetAssemblyName(path)) ?? LoadFromAssemblyPath(path);
                    return assembly;
                }
            }

            protected override Assembly? Load(AssemblyName name)
            {
                if (HostAssembly(name) is { } host) return host;
                var candidate = Path.Combine(directory, name.Name + ".dll");
                return File.Exists(candidate) ? LoadFile(candidate) : null;
            }

            /// <summary>
            /// The host's copy when it has one (Microsoft.CodeAnalysis*, System.*), as csc's loader prefers the compiler's
            /// context. Not the assemblies csharpc links for its own use (Microsoft.Interop.SourceGeneration, the JSON
            /// generator): the SDK's other generators of another .NET (the net8.0 targeting pack's ComInterfaceGenerator ...)
            /// must bind to the copy next to them, not to this one (TypeLoadException on the newer library).
            /// </summary>
            private static Assembly? HostAssembly(AssemblyName name)
            {
                if (name.Name is null) return null;
                if (!name.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase) && !IsFrameworkAssembly(name.Name)) return null;
                foreach (var loaded in Default.Assemblies)
                    if (string.Equals(loaded.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase)) return loaded;
                try { return Default.LoadFromAssemblyName(new AssemblyName(name.Name)); }
                catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException) { return null; }
            }
        }
    }

    /// <summary>An /additionalfile, read the way csc reads it (BOM-detected, UTF-8 by default).</summary>
    private sealed class AdditionalFile(string path) : AdditionalText
    {
        private SourceText? _text;
        public override string Path => path;

        public override SourceText? GetText(CancellationToken cancellationToken = default)
        {
            if (_text is not null) return _text;
            try
            {
                using var stream = File.OpenRead(path);
                return _text = SourceText.From(stream, checksumAlgorithm: SourceHashAlgorithm.Sha256);
            }
            catch (IOException) { return null; }
        }
    }

    /// <summary>
    /// The options generators read (build_property.* globals, build_metadata.* per file, editorconfig keys),
    /// from the /analyzerconfig files as csc combines them (AnalyzerConfigSet).
    /// </summary>
    private sealed class ConfigOptions : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigSet _set;
        private readonly ConcurrentDictionary<string, AnalyzerConfigOptions> _byPath = new(StringComparer.Ordinal);

        private ConfigOptions(AnalyzerConfigSet set)
        {
            _set = set;
            GlobalOptions = new Options(set.GlobalConfigOptions.AnalyzerOptions);
        }

        public static ConfigOptions Create(IEnumerable<string> paths, List<Diagnostic> diagnostics)
        {
            List<AnalyzerConfig> configs = [];
            foreach (var path in paths)
            {
                try { configs.Add(AnalyzerConfig.Parse(SourceText.From(File.ReadAllText(path)), path)); }
                catch (IOException e) { diagnostics.Add(Error("CS8700", $"Could not read analyzer config file '{path}': {e.Message}")); }
            }
            var set = AnalyzerConfigSet.Create(configs, out var configDiagnostics);
            diagnostics.AddRange(configDiagnostics);
            return new ConfigOptions(set);
        }

        public override AnalyzerConfigOptions GlobalOptions { get; }
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => For(tree.FilePath);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => For(textFile.Path);

        private AnalyzerConfigOptions For(string path) =>
            _byPath.GetOrAdd(path, p => new Options(_set.GetOptionsForSourcePath(p).AnalyzerOptions));

        private sealed class Options(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
            public override IEnumerable<string> Keys => values.Keys;
        }
    }
}
