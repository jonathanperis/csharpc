using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Csharpc.Tools.BatchMerger;

internal sealed class Manifest
{
    [JsonPropertyName("out")]
    public string Out { get; set; } = "";

    [JsonPropertyName("out_dir")]
    public string? OutDir { get; set; }

    [JsonPropertyName("classify")]
    public bool Classify { get; set; }

    [JsonPropertyName("directives")]
    public List<string> Directives { get; set; } = [];

    [JsonPropertyName("samples")]
    public List<SampleEntry> Samples { get; set; } = [];
}

internal sealed class SampleEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";
}

internal sealed class MergeResult
{
    [JsonPropertyName("included")]
    public List<string> Included { get; set; } = [];

    [JsonPropertyName("skipped")]
    public Dictionary<string, string> Skipped { get; set; } = [];

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = [];
}

internal static class Program
{
    private static readonly CSharpParseOptions s_parseOptions =
        new(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular);

    private static readonly HashSet<string> s_forbiddenIdentifiers = new(StringComparer.Ordinal)
    {
        "FullName",
        "Namespace",
        "AssemblyQualifiedName",
        "StackTrace",
        "CallerFilePath",
        "CallerLineNumber",
        "GetCommandLineArgs",
        "UnmanagedCallersOnly",
        "UnmanagedCallersOnlyAttribute",
        "ModuleInitializer",
        "ModuleInitializerAttribute",
        // Compile-time dynamic binding (ADR 0019) scales with total reachable types in a batch.
        "dynamic",
    };

    private sealed record PreparedSample(
        string Name,
        string NamespaceName,
        string WrappedSource,
        string DispatchCall);

    private static int Main(string[] args)
    {
        string? manifestPath = null;
        var classifyFlag = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--manifest" && i + 1 < args.Length)
                manifestPath = args[++i];
            else if (args[i] == "--classify")
                classifyFlag = true;
            else
            {
                Console.Error.WriteLine($"batch-merger: unknown argument '{args[i]}'");
                return 2;
            }
        }

        if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
        {
            Console.Error.WriteLine("usage: BatchMerger --manifest <manifest.json> [--classify]");
            return 2;
        }

        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))
            ?? throw new InvalidOperationException("empty manifest");

        var result = new MergeResult();
        if (classifyFlag || manifest.Classify)
            return RunClassify(manifest, result);
        if (!string.IsNullOrWhiteSpace(manifest.OutDir))
            return RunMultiFile(manifest, result);

        var prepared = new List<PreparedSample>(manifest.Samples.Count);

        for (var i = 0; i < manifest.Samples.Count; i++)
        {
            var entry = manifest.Samples[i];
            var ns = $"__B_{i}";
            if (!TryPrepare(entry, ns, manifest.Directives, out var sample, out var skipReason))
            {
                result.Skipped[entry.Name] = skipReason;
                continue;
            }
            prepared.Add(sample!);
            result.Included.Add(entry.Name);
        }

        if (prepared.Count > 0)
        {
            var combined = EmitCombined(manifest.Directives, prepared);
            var checkTree = CSharpSyntaxTree.ParseText(StripLeadingDirectives(combined), s_parseOptions);
            var errors = checkTree.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();
            if (errors.Count > 0)
            {
                Console.Error.WriteLine($"batch-merger: generated source had {errors.Count} syntax error(s):");
                foreach (var err in errors.Take(10))
                    Console.Error.WriteLine($"  {err}");
                return 3;
            }

            var outDir = Path.GetDirectoryName(Path.GetFullPath(manifest.Out));
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);
            File.WriteAllText(manifest.Out, combined, new UTF8Encoding(false));
        }

        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    private static int RunClassify(Manifest manifest, MergeResult result)
    {
        for (var i = 0; i < manifest.Samples.Count; i++)
        {
            var entry = manifest.Samples[i];
            if (!TryPrepareMultiFile(entry, $"__B_{i}", $"__Entry_{i}", manifest.Directives, out _, out var skipReason))
                result.Skipped[entry.Name] = skipReason;
            else
                result.Included.Add(entry.Name);
        }
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    private static int RunMultiFile(Manifest manifest, MergeResult result)
    {
        var outDir = Path.GetFullPath(manifest.OutDir!);
        var prepared = new List<(PreparedSample Sample, string FileName)>(manifest.Samples.Count);

        for (var i = 0; i < manifest.Samples.Count; i++)
        {
            var entry = manifest.Samples[i];
            var ns = $"__B_{i}";
            var entryClass = $"__Entry_{i}";
            if (!TryPrepareMultiFile(entry, ns, entryClass, manifest.Directives, out var sample, out var skipReason))
            {
                result.Skipped[entry.Name] = skipReason;
                continue;
            }
            prepared.Add((sample!, $"s_{i}.cs"));
            result.Included.Add(entry.Name);
        }

        if (prepared.Count > 0)
        {
            var utf8 = new UTF8Encoding(false);
            var driverSource = EmitDriver(manifest.Directives, prepared.Select(p => p.Sample).ToList());
            if (!CheckSyntax("driver.cs", StripLeadingDirectives(driverSource)))
                return 3;
            foreach (var (sample, fileName) in prepared)
            {
                if (!CheckSyntax(fileName, sample.WrappedSource))
                    return 3;
            }

            Directory.CreateDirectory(outDir);
            foreach (var stale in Directory.EnumerateFiles(outDir, "s_*.cs"))
                File.Delete(stale);
            var driverPath = Path.Combine(outDir, "driver.cs");
            File.WriteAllText(driverPath, driverSource, utf8);
            result.Files.Add(driverPath);
            foreach (var (sample, fileName) in prepared)
            {
                var samplePath = Path.Combine(outDir, fileName);
                File.WriteAllText(samplePath, sample.WrappedSource, utf8);
                result.Files.Add(samplePath);
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    private static bool CheckSyntax(string fileName, string source)
    {
        var checkTree = CSharpSyntaxTree.ParseText(source, s_parseOptions, fileName);
        var errors = checkTree.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (errors.Count == 0)
            return true;
        Console.Error.WriteLine($"batch-merger: generated source '{fileName}' had {errors.Count} syntax error(s):");
        foreach (var err in errors.Take(10))
            Console.Error.WriteLine($"  {err}");
        return false;
    }

    private static bool TryPrepareMultiFile(
        SampleEntry entry,
        string ns,
        string entryClass,
        List<string> manifestDirectives,
        out PreparedSample? prepared,
        out string skipReason)
    {
        prepared = null;
        var sampleTypes = new HashSet<string>(StringComparer.Ordinal);
        skipReason = "";

        if (!File.Exists(entry.Path))
        {
            skipReason = "missing-file";
            return false;
        }

        var raw = File.ReadAllText(entry.Path);
        if (!CheckDirectivesMatch(raw, manifestDirectives, out skipReason))
            return false;
        var stripped = StripLeadingDirectives(raw);
        var tree = CSharpSyntaxTree.ParseText(stripped, s_parseOptions, entry.Path);

        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            skipReason = "syntax-error";
            return false;
        }

        var root = tree.GetCompilationUnitRoot();
        if (root.Externs.Count > 0)
        {
            skipReason = "extern-alias";
            return false;
        }
        if (root.AttributeLists.Count > 0)
        {
            skipReason = "assembly-or-module-attribute";
            return false;
        }
        foreach (var u in root.Usings)
        {
            if (!u.GlobalKeyword.IsKind(SyntaxKind.None))
            {
                skipReason = "global-using";
                return false;
            }
            if (!u.StaticKeyword.IsKind(SyntaxKind.None) &&
                u.Name?.ToString().Trim() is "System.Environment" or "Environment" or "System.Console" or "Console" or "global::System.Environment" or "global::System.Console")
            {
                skipReason = $"forbidden-using-static:{u.Name}";
                return false;
            }
        }

        // Each sample lives in its own .cs file, so file-scoped #nullable/#pragma warning and `file` types stay isolated.
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            switch (trivia.Kind())
            {
                case SyntaxKind.DefineDirectiveTrivia:
                case SyntaxKind.UndefDirectiveTrivia:
                case SyntaxKind.PragmaChecksumDirectiveTrivia:
                    skipReason = $"directive-{trivia.Kind()}";
                    return false;
            }
        }

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case NamespaceDeclarationSyntax:
                case FileScopedNamespaceDeclarationSyntax:
                    skipReason = "has-namespace";
                    return false;
                case BaseTypeDeclarationSyntax td:
                    if (td.Identifier.ValueText == "__BatchDriver" ||
                        td.Identifier.ValueText.StartsWith("__Entry_", StringComparison.Ordinal))
                    {
                        skipReason = "reserved-type-name";
                        return false;
                    }
                    break;
                case DelegateDeclarationSyntax dd:
                    if (dd.Identifier.ValueText == "__BatchDriver" ||
                        dd.Identifier.ValueText.StartsWith("__Entry_", StringComparison.Ordinal))
                    {
                        skipReason = "reserved-type-name";
                        return false;
                    }
                    break;
                case AliasQualifiedNameSyntax aq when aq.Alias.Identifier.ValueText == "global":
                    skipReason = "global-alias";
                    return false;
                case IdentifierNameSyntax id:
                    if (s_forbiddenIdentifiers.Contains(id.Identifier.ValueText))
                    {
                        skipReason = $"forbidden-id:{id.Identifier.ValueText}";
                        return false;
                    }
                    break;
                case MemberAccessExpressionSyntax ma:
                    var memberName = ma.Name.Identifier.ValueText;
                    var exprText = ma.Expression.ToString().Replace("global::", "", StringComparison.Ordinal);
                    // Per-process mutations (SetEnvironmentVariable, Console.SetOut/In/Error, CultureInfo.Current*)
                    // are safe because every sample runs in its own fresh OS process via __BatchDriver.
                    if ((exprText is "Assembly" or "System.Reflection.Assembly") ||
                        ((exprText is "Environment" or "System.Environment") && memberName == "Exit") ||
                        ((exprText is "AppContext" or "System.AppContext") && memberName == "SetSwitch"))
                    {
                        skipReason = $"forbidden-call:{exprText}.{memberName}";
                        return false;
                    }
                    break;
            }
        }

        var globalStatements = root.Members.OfType<GlobalStatementSyntax>().ToList();
        var otherMembers = root.Members.Where(m => m is not GlobalStatementSyntax).ToList();

        var usingsText = new StringBuilder();
        foreach (var u in root.Usings)
            usingsText.AppendLine(u.ToFullString().TrimEnd());

        if (globalStatements.Count > 0)
        {
            if (otherMembers.SelectMany(m => m.DescendantNodesAndSelf())
                .OfType<MethodDeclarationSyntax>()
                .Any(md => md.Identifier.ValueText == "Main" &&
                           md.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword))))
            {
                skipReason = "top-level-with-static-main";
                return false;
            }

            var hasAwait = false;
            foreach (var gs in globalStatements)
            {
                if (UsesTopLevelArgs(gs))
                {
                    skipReason = "uses-args";
                    return false;
                }
                if (HasTopLevelReturn(gs.Statement))
                {
                    skipReason = "top-level-return";
                    return false;
                }
                if (HasTopLevelAwait(gs.Statement))
                    hasAwait = true;
            }

            var partialPrograms = otherMembers
                .OfType<TypeDeclarationSyntax>()
                .Where(td => td is (ClassDeclarationSyntax or StructDeclarationSyntax) &&
                             td.Identifier.ValueText == "Program" &&
                             td.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
                .ToList();

            if (partialPrograms.Count > 0)
            {
                if (partialPrograms.Any(p => p.TypeParameterList is not null || p.Modifiers.Any(m => m.IsKind(SyntaxKind.FileKeyword))))
                {
                    skipReason = "unsupported-partial-program";
                    return false;
                }
                if (root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "Program"))
                {
                    skipReason = "references-program";
                    return false;
                }

                var partialSet = new HashSet<MemberDeclarationSyntax>(partialPrograms, ReferenceEqualityComparer.Instance);
                CollectGlobalTypes(otherMembers, skipSet: partialSet, sampleTypes);
                if (sampleTypes.Overlaps(s_shadowedSystemTypes))
                {
                    skipReason = "shadows-system-type";
                    return false;
                }

                var isStruct = partialPrograms[0] is StructDeclarationSyntax;
                var kindKw = isStruct ? "struct" : "class";
                var rewriters = new Dictionary<MemberDeclarationSyntax, EntryTypeRewriter>(ReferenceEqualityComparer.Instance);
                foreach (var p in partialPrograms)
                    rewriters[p] = new EntryTypeRewriter(new HashSet<MemberDeclarationSyntax>(ReferenceEqualityComparer.Instance) { p }, entryClass, null);

                var sb = new StringBuilder();
                sb.AppendLine($"namespace {ns}");
                sb.AppendLine("{");
                if (usingsText.Length > 0)
                    sb.AppendLine(usingsText.ToString());
                sb.AppendLine(hasAwait
                    ? $"internal partial {kindKw} {entryClass} {{ internal static async global::System.Threading.Tasks.Task __Run() {{"
                    : $"internal partial {kindKw} {entryClass} {{ internal static void __Run() {{");
                foreach (var gs in globalStatements)
                    sb.AppendLine(gs.ToFullString());
                sb.AppendLine("} }");
                foreach (var m in otherMembers)
                {
                    var text = rewriters.TryGetValue(m, out var rw)
                        ? rw.Visit(m).ToFullString()
                        : m.ToFullString();
                    sb.AppendLine(text);
                }
                sb.AppendLine("}");

                var call = hasAwait
                    ? $"{ns}.{entryClass}.__Run().GetAwaiter().GetResult(); return 0;"
                    : $"{ns}.{entryClass}.__Run(); return 0;";

                prepared = new PreparedSample(entry.Name, ns, sb.ToString(), call);
                return true;
            }
            else
            {
                if (root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "Program"))
                {
                    skipReason = "references-program";
                    return false;
                }
                CollectGlobalTypes(otherMembers, skipSet: null, sampleTypes);
                if (sampleTypes.Overlaps(s_shadowedSystemTypes))
                {
                    skipReason = "shadows-system-type";
                    return false;
                }

                var sb = new StringBuilder();
                sb.AppendLine($"namespace {ns}");
                sb.AppendLine("{");
                if (usingsText.Length > 0)
                    sb.AppendLine(usingsText.ToString());
                sb.AppendLine(hasAwait
                    ? $"internal static class {entryClass} {{ internal static async global::System.Threading.Tasks.Task __Run() {{"
                    : $"internal static class {entryClass} {{ internal static void __Run() {{");
                foreach (var gs in globalStatements)
                    sb.AppendLine(gs.ToFullString());
                sb.AppendLine("} }");
                foreach (var m in otherMembers)
                    sb.AppendLine(m.ToFullString());
                sb.AppendLine("}");

                var call = hasAwait
                    ? $"{ns}.{entryClass}.__Run().GetAwaiter().GetResult(); return 0;"
                    : $"{ns}.{entryClass}.__Run(); return 0;";

                prepared = new PreparedSample(entry.Name, ns, sb.ToString(), call);
                return true;
            }
        }

        // Explicit static Main() case.
        var allMains = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(md => md.Identifier.ValueText == "Main" &&
                         md.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword)))
            .ToList();

        if (allMains.Count != 1)
        {
            skipReason = $"main-count:{allMains.Count}";
            return false;
        }

        var entryMethod = allMains[0];
        var entryType = entryMethod.Parent as TypeDeclarationSyntax;
        if (entryType is null ||
            entryType is not (ClassDeclarationSyntax or StructDeclarationSyntax) ||
            !otherMembers.Contains(entryType) ||
            entryType.TypeParameterList is not null ||
            entryType.Modifiers.Any(m => m.IsKind(SyntaxKind.FileKeyword)))
        {
            skipReason = "nested-or-generic-main";
            return false;
        }
        if (root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "Main"))
        {
            skipReason = "references-main";
            return false;
        }
        if (entryMethod.ParameterList.Parameters.Count != 0)
        {
            skipReason = "main-has-params";
            return false;
        }
        if (entryMethod.TypeParameterList is not null)
        {
            skipReason = "main-generic";
            return false;
        }

        string? renameTo = null;
        string targetTypeName = entryType.Identifier.ValueText;
        var entryParts = new HashSet<MemberDeclarationSyntax>(ReferenceEqualityComparer.Instance) { entryType };
        var skipForTypes = new HashSet<MemberDeclarationSyntax>(ReferenceEqualityComparer.Instance);
        if (entryType.Identifier.ValueText == "Program" &&
            !root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "Program"))
        {
            renameTo = entryClass;
            targetTypeName = entryClass;
            foreach (var part in otherMembers.OfType<TypeDeclarationSyntax>())
            {
                if (part.Identifier.ValueText == "Program" &&
                    part.TypeParameterList is null &&
                    part.Modifiers.Any(mod => mod.IsKind(SyntaxKind.PartialKeyword)))
                {
                    entryParts.Add(part);
                }
            }
            foreach (var part in entryParts) skipForTypes.Add(part);
        }

        CollectGlobalTypes(otherMembers, skipSet: skipForTypes, sampleTypes);
        if (sampleTypes.Overlaps(s_shadowedSystemTypes))
        {
            skipReason = "shadows-system-type";
            return false;
        }

        var retText = entryMethod.ReturnType.ToString().Trim();
        string dispatchCall;
        switch (retText)
        {
            case "void":
                dispatchCall = $"{ns}.{targetTypeName}.__BatchMain(); return 0;";
                break;
            case "int":
            case "Int32":
            case "System.Int32":
                dispatchCall = $"return {ns}.{targetTypeName}.__BatchMain();";
                break;
            case "Task":
            case "System.Threading.Tasks.Task":
                dispatchCall = $"{ns}.{targetTypeName}.__BatchMain().GetAwaiter().GetResult(); return 0;";
                break;
            case "Task<int>":
            case "System.Threading.Tasks.Task<int>":
            case "Task<Int32>":
            case "Task<System.Int32>":
            case "System.Threading.Tasks.Task<Int32>":
            case "System.Threading.Tasks.Task<System.Int32>":
                dispatchCall = $"return {ns}.{targetTypeName}.__BatchMain().GetAwaiter().GetResult();";
                break;
            default:
                skipReason = $"unsupported-main-return:{retText}";
                return false;
        }

        var rewriter = new EntryTypeRewriter(entryParts, renameTo, entryMethod);
        var wrapped = new StringBuilder();
        wrapped.AppendLine($"namespace {ns}");
        wrapped.AppendLine("{");
        if (usingsText.Length > 0)
            wrapped.AppendLine(usingsText.ToString());
        foreach (var m in otherMembers)
        {
            var rewritten = entryParts.Contains(m) ? rewriter.Visit(m) : m;
            wrapped.AppendLine(rewritten.ToFullString());
        }
        wrapped.AppendLine("}");

        prepared = new PreparedSample(entry.Name, ns, wrapped.ToString(), dispatchCall);
        return true;
    }

    private static void CollectGlobalTypes(
        List<MemberDeclarationSyntax> otherMembers,
        HashSet<MemberDeclarationSyntax>? skipSet,
        HashSet<string> outNames)
    {
        foreach (var m in otherMembers)
        {
            if (skipSet is not null && skipSet.Contains(m))
                continue;
            switch (m)
            {
                case BaseTypeDeclarationSyntax td:
                    if (!td.Modifiers.Any(mod => mod.IsKind(SyntaxKind.FileKeyword)))
                        outNames.Add(td.Identifier.ValueText);
                    break;
                case DelegateDeclarationSyntax dd:
                    if (!dd.Modifiers.Any(mod => mod.IsKind(SyntaxKind.FileKeyword)))
                        outNames.Add(dd.Identifier.ValueText);
                    break;
            }
        }
    }

    private static bool TryPrepare(
        SampleEntry entry,
        string ns,
        List<string> manifestDirectives,
        out PreparedSample? prepared,
        out string skipReason)
    {
        prepared = null;
        skipReason = "";

        if (!File.Exists(entry.Path))
        {
            skipReason = "missing-file";
            return false;
        }

        var raw = File.ReadAllText(entry.Path);
        if (!CheckDirectivesMatch(raw, manifestDirectives, out skipReason))
            return false;
        var stripped = StripLeadingDirectives(raw);
        var tree = CSharpSyntaxTree.ParseText(stripped, s_parseOptions, entry.Path);

        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            skipReason = "syntax-error";
            return false;
        }

        var root = tree.GetCompilationUnitRoot();

        if (root.Externs.Count > 0)
        {
            skipReason = "extern-alias";
            return false;
        }
        if (root.AttributeLists.Count > 0)
        {
            skipReason = "assembly-or-module-attribute";
            return false;
        }

        foreach (var u in root.Usings)
        {
            if (!u.GlobalKeyword.IsKind(SyntaxKind.None))
            {
                skipReason = "global-using";
                return false;
            }
            if (!u.StaticKeyword.IsKind(SyntaxKind.None) &&
                u.Name?.ToString().Trim() is "System.Environment" or "Environment" or "System.Console" or "Console" or "global::System.Environment" or "global::System.Console")
            {
                skipReason = $"forbidden-using-static:{u.Name}";
                return false;
            }
        }

        // Reject file-wide preprocessor trivia.
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            switch (trivia.Kind())
            {
                case SyntaxKind.DefineDirectiveTrivia:
                case SyntaxKind.UndefDirectiveTrivia:
                case SyntaxKind.NullableDirectiveTrivia:
                case SyntaxKind.PragmaWarningDirectiveTrivia:
                case SyntaxKind.PragmaChecksumDirectiveTrivia:
                    skipReason = $"directive-{trivia.Kind()}";
                    return false;
            }
        }

        // Reject file-local types, namespaces, global:: references, and runtime-coupled APIs.
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case NamespaceDeclarationSyntax:
                case FileScopedNamespaceDeclarationSyntax:
                    skipReason = "has-namespace";
                    return false;
                case BaseTypeDeclarationSyntax td:
                    if (td.Modifiers.Any(m => m.IsKind(SyntaxKind.FileKeyword)))
                    {
                        skipReason = "file-local-type";
                        return false;
                    }
                    if (td.Identifier.ValueText is "__Entry" or "__BatchDriver" ||
                        td.Identifier.ValueText.StartsWith("__B_", StringComparison.Ordinal))
                    {
                        skipReason = "reserved-type-name";
                        return false;
                    }
                    break;
                case AliasQualifiedNameSyntax aq when aq.Alias.Identifier.ValueText == "global":
                    skipReason = "global-alias";
                    return false;
                case IdentifierNameSyntax id:
                    if (s_forbiddenIdentifiers.Contains(id.Identifier.ValueText))
                    {
                        skipReason = $"forbidden-id:{id.Identifier.ValueText}";
                        return false;
                    }
                    break;
                case MemberAccessExpressionSyntax ma:
                    var memberName = ma.Name.Identifier.ValueText;
                    var exprText = ma.Expression.ToString().Replace("global::", "", StringComparison.Ordinal);
                    if ((exprText is "Assembly" or "System.Reflection.Assembly") ||
                        ((exprText is "Environment" or "System.Environment") && memberName == "Exit") ||
                        ((exprText is "AppContext" or "System.AppContext") && memberName == "SetSwitch"))
                    {
                        skipReason = $"forbidden-call:{exprText}.{memberName}";
                        return false;
                    }
                    break;
            }
        }

        var globalStatements = root.Members.OfType<GlobalStatementSyntax>().ToList();
        var otherMembers = root.Members.Where(m => m is not GlobalStatementSyntax).ToList();

        // Reject global extension methods in single-file mode (overload resolution can leak across samples).
        foreach (var cd in otherMembers.OfType<ClassDeclarationSyntax>())
        {
            if (cd.Members.OfType<MethodDeclarationSyntax>().Any(md =>
                    md.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)) &&
                    md.ParameterList.Parameters.Count > 0 &&
                    md.ParameterList.Parameters[0].Modifiers.Any(m => m.IsKind(SyntaxKind.ThisKeyword))))
            {
                skipReason = "global-extension-method";
                return false;
            }
        }

        var usingsText = new StringBuilder();
        foreach (var u in root.Usings)
            usingsText.AppendLine(u.ToFullString().TrimEnd());

        if (globalStatements.Count > 0)
        {
            if (otherMembers.SelectMany(m => m.DescendantNodesAndSelf())
                .OfType<MethodDeclarationSyntax>()
                .Any(md => md.Identifier.ValueText == "Main" &&
                           md.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword))))
            {
                skipReason = "top-level-with-static-main";
                return false;
            }

            // Check for top-level `args`, `return <expr>;`, and top-level `await`.
            var hasAwait = false;
            foreach (var gs in globalStatements)
            {
                if (UsesTopLevelArgs(gs))
                {
                    skipReason = "uses-args";
                    return false;
                }
                if (HasTopLevelReturn(gs.Statement))
                {
                    skipReason = "top-level-return";
                    return false;
                }
                if (HasTopLevelAwait(gs.Statement))
                    hasAwait = true;
            }
            if (root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "Program"))
            {
                skipReason = "references-program";
                return false;
            }

            var partialPrograms = otherMembers
                .OfType<TypeDeclarationSyntax>()
                .Where(td => td is (ClassDeclarationSyntax or StructDeclarationSyntax) &&
                             td.Identifier.ValueText == "Program" &&
                             td.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
                .ToList();

            if (partialPrograms.Count > 0)
            {
                if (partialPrograms.Any(p => p.TypeParameterList is not null || p.Modifiers.Any(m => m.IsKind(SyntaxKind.FileKeyword))))
                {
                    skipReason = "unsupported-partial-program";
                    return false;
                }
                var isStruct = partialPrograms[0] is StructDeclarationSyntax;
                var kindKw = isStruct ? "struct" : "class";
                var rewriters = new Dictionary<MemberDeclarationSyntax, EntryTypeRewriter>(ReferenceEqualityComparer.Instance);
                foreach (var p in partialPrograms)
                    rewriters[p] = new EntryTypeRewriter(new HashSet<MemberDeclarationSyntax>(ReferenceEqualityComparer.Instance) { p }, "__Entry", null);

                var sb = new StringBuilder();
                sb.AppendLine($"namespace {ns}");
                sb.AppendLine("{");
                if (usingsText.Length > 0)
                    sb.AppendLine(usingsText.ToString());
                sb.AppendLine(hasAwait
                    ? $"internal partial {kindKw} __Entry {{ internal static async global::System.Threading.Tasks.Task __Run() {{"
                    : $"internal partial {kindKw} __Entry {{ internal static void __Run() {{");
                foreach (var gs in globalStatements)
                    sb.AppendLine(gs.ToFullString());
                sb.AppendLine("} }");
                foreach (var m in otherMembers)
                {
                    var text = rewriters.TryGetValue(m, out var rw)
                        ? rw.Visit(m).ToFullString()
                        : m.ToFullString();
                    sb.AppendLine(text);
                }
                sb.AppendLine("}");

                var call = hasAwait
                    ? $"{ns}.__Entry.__Run().GetAwaiter().GetResult(); return 0;"
                    : $"{ns}.__Entry.__Run(); return 0;";

                prepared = new PreparedSample(entry.Name, ns, sb.ToString(), call);
                return true;
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine($"namespace {ns}");
                sb.AppendLine("{");
                if (usingsText.Length > 0)
                    sb.AppendLine(usingsText.ToString());
                sb.AppendLine(hasAwait
                    ? "internal static class __Entry { internal static async global::System.Threading.Tasks.Task __Run() {"
                    : "internal static class __Entry { internal static void __Run() {");
                foreach (var gs in globalStatements)
                    sb.AppendLine(gs.ToFullString());
                sb.AppendLine("} }");
                foreach (var m in otherMembers)
                    sb.AppendLine(m.ToFullString());
                sb.AppendLine("}");

                var call = hasAwait
                    ? $"{ns}.__Entry.__Run().GetAwaiter().GetResult(); return 0;"
                    : $"{ns}.__Entry.__Run(); return 0;";

                prepared = new PreparedSample(entry.Name, ns, sb.ToString(), call);
                return true;
            }
        }

        // Explicit Main method case: collect all static Main methods across the file.
        var allMains = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(md => md.Identifier.ValueText == "Main" &&
                         md.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword)))
            .ToList();

        if (allMains.Count != 1)
        {
            skipReason = $"main-count:{allMains.Count}";
            return false;
        }

        var entryMethod = allMains[0];
        var entryType = entryMethod.Parent as TypeDeclarationSyntax;
        if (entryType is null ||
            entryType is not (ClassDeclarationSyntax or StructDeclarationSyntax) ||
            !otherMembers.Contains(entryType) ||
            entryType.TypeParameterList is not null)
        {
            skipReason = "nested-or-generic-main";
            return false;
        }

        if (root.DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Any(id => id.Identifier.ValueText == "Main"))
        {
            skipReason = "references-main";
            return false;
        }

        if (entryMethod.ParameterList.Parameters.Count != 0)
        {
            skipReason = "main-has-params";
            return false;
        }
        if (entryMethod.TypeParameterList is not null)
        {
            skipReason = "main-generic";
            return false;
        }

        var retText = entryMethod.ReturnType.ToString().Trim();
        string dispatchCall;
        switch (retText)
        {
            case "void":
                dispatchCall = $"{ns}.{entryType.Identifier.ValueText}.__BatchMain(); return 0;";
                break;
            case "int":
            case "Int32":
            case "System.Int32":
                dispatchCall = $"return {ns}.{entryType.Identifier.ValueText}.__BatchMain();";
                break;
            case "Task":
            case "System.Threading.Tasks.Task":
                dispatchCall = $"{ns}.{entryType.Identifier.ValueText}.__BatchMain().GetAwaiter().GetResult(); return 0;";
                break;
            case "Task<int>":
            case "System.Threading.Tasks.Task<int>":
                dispatchCall = $"return {ns}.{entryType.Identifier.ValueText}.__BatchMain().GetAwaiter().GetResult();";
                break;
            default:
                skipReason = $"unsupported-main-return:{retText}";
                return false;
        }

        var rewriter = new InternalEntryRewriter(entryType, entryMethod);
        var wrapped = new StringBuilder();
        wrapped.AppendLine($"namespace {ns}");
        wrapped.AppendLine("{");
        if (usingsText.Length > 0)
            wrapped.AppendLine(usingsText.ToString());
        foreach (var m in otherMembers)
        {
            var rewritten = ReferenceEquals(m, entryType) ? rewriter.Visit(m) : m;
            wrapped.AppendLine(rewritten.ToFullString());
        }
        wrapped.AppendLine("}");

        prepared = new PreparedSample(entry.Name, ns, wrapped.ToString(), dispatchCall);
        return true;
    }

    private class EntryTypeRewriter(HashSet<MemberDeclarationSyntax> entryTypes, string? newTypeName, MethodDeclarationSyntax? entryMethod)
        : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
            if (!entryTypes.Contains(node))
                return visited;
            if (newTypeName is not null)
                visited = visited.WithIdentifier(SyntaxFactory.Identifier(visited.Identifier.LeadingTrivia, newTypeName, visited.Identifier.TrailingTrivia));
            return visited.WithModifiers(MakeInternal(visited.Modifiers));
        }

        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        {
            var visited = (StructDeclarationSyntax)base.VisitStructDeclaration(node)!;
            if (!entryTypes.Contains(node))
                return visited;
            if (newTypeName is not null)
                visited = visited.WithIdentifier(SyntaxFactory.Identifier(visited.Identifier.LeadingTrivia, newTypeName, visited.Identifier.TrailingTrivia));
            return visited.WithModifiers(MakeInternal(visited.Modifiers));
        }

        public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            var visited = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
            if (newTypeName is not null && node.Parent is TypeDeclarationSyntax parent && entryTypes.Contains(parent))
                visited = visited.WithIdentifier(SyntaxFactory.Identifier(visited.Identifier.LeadingTrivia, newTypeName, visited.Identifier.TrailingTrivia));
            return visited;
        }

        public override SyntaxNode? VisitDestructorDeclaration(DestructorDeclarationSyntax node)
        {
            var visited = (DestructorDeclarationSyntax)base.VisitDestructorDeclaration(node)!;
            if (newTypeName is not null && node.Parent is TypeDeclarationSyntax parent && entryTypes.Contains(parent))
                visited = visited.WithIdentifier(SyntaxFactory.Identifier(visited.Identifier.LeadingTrivia, newTypeName, visited.Identifier.TrailingTrivia));
            return visited;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (entryMethod is null || !ReferenceEquals(node, entryMethod))
                return node;
            var renamed = node.WithIdentifier(
                SyntaxFactory.Identifier(node.Identifier.LeadingTrivia, "__BatchMain", node.Identifier.TrailingTrivia));
            return renamed.WithModifiers(MakeInternal(renamed.Modifiers));
        }

        private static SyntaxTokenList MakeInternal(SyntaxTokenList mods)
        {
            var leading = mods.Count > 0 ? mods[0].LeadingTrivia : SyntaxTriviaList.Empty;
            var kept = mods
                .Where(m => !m.IsKind(SyntaxKind.PrivateKeyword) &&
                            !m.IsKind(SyntaxKind.ProtectedKeyword) &&
                            !m.IsKind(SyntaxKind.InternalKeyword) &&
                            !m.IsKind(SyntaxKind.PublicKeyword) &&
                            !m.IsKind(SyntaxKind.FileKeyword))
                .Select(m => m.WithLeadingTrivia(SyntaxTriviaList.Empty))
                .ToList();
            var internalTok = SyntaxFactory.Token(leading, SyntaxKind.InternalKeyword, SyntaxFactory.TriviaList(SyntaxFactory.Space));
            kept.Insert(0, internalTok);
            return SyntaxFactory.TokenList(kept);
        }
    }

    private sealed class InternalEntryRewriter(TypeDeclarationSyntax entryType, MethodDeclarationSyntax entryMethod)
        : EntryTypeRewriter(new HashSet<MemberDeclarationSyntax>(ReferenceEqualityComparer.Instance) { entryType }, null, entryMethod)
    {
    }

    private static readonly HashSet<string> s_shadowedSystemTypes = new(StringComparer.Ordinal)
    {
        "Console", "Environment", "Math", "String", "Object", "Exception", "Task",
        "Convert", "Array", "Enum", "Guid", "DateTime", "TimeSpan", "GC", "Buffer",
        "BitConverter", "Path", "File", "Directory", "Stream", "MemoryStream",
        "Encoding", "Regex", "Uri", "JsonSerializer",
    };

    private static bool CheckDirectivesMatch(string text, List<string> manifestDirectives, out string skipReason)
    {
        skipReason = "";
        var expected = new HashSet<string>(
            manifestDirectives.Select(d => d.Trim()).Where(d => d.Length > 0),
            StringComparer.Ordinal);
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith("#:", StringComparison.Ordinal))
            {
                if (!expected.Contains(line.Trim()))
                {
                    skipReason = $"directive-mismatch:{line.Trim()}";
                    return false;
                }
                continue;
            }
            if (!string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                break;
        }
        return true;
    }

    private static string StripLeadingDirectives(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inHeader = true;
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (inHeader && line.StartsWith("#:", StringComparison.Ordinal))
                continue;
            if (inHeader && !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                inHeader = false;
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static bool IsNestedFunctionBoundary(SyntaxNode node) =>
        node is LocalFunctionStatementSyntax
            or AnonymousMethodExpressionSyntax
            or SimpleLambdaExpressionSyntax
            or ParenthesizedLambdaExpressionSyntax
            or MethodDeclarationSyntax
            or AccessorDeclarationSyntax
            or ConstructorDeclarationSyntax;

    private static bool UsesTopLevelArgs(GlobalStatementSyntax gs)
    {
        foreach (var id in gs.DescendantNodes(n => !IsNestedFunctionBoundary(n)).OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.ValueText == "args")
                return true;
        }
        return false;
    }

    private static bool HasTopLevelReturn(StatementSyntax stmt) =>
        stmt.DescendantNodesAndSelf(n => !IsNestedFunctionBoundary(n))
            .OfType<ReturnStatementSyntax>()
            .Any(r => r.Expression is not null);

    private static bool HasTopLevelAwait(StatementSyntax stmt)
    {
        foreach (var node in stmt.DescendantNodesAndSelf(n => !IsNestedFunctionBoundary(n)))
        {
            if (node is AwaitExpressionSyntax)
                return true;
            if (node is ForEachStatementSyntax fe && !fe.AwaitKeyword.IsKind(SyntaxKind.None))
                return true;
            if (node is ForEachVariableStatementSyntax fev && !fev.AwaitKeyword.IsKind(SyntaxKind.None))
                return true;
            if (node is UsingStatementSyntax us && !us.AwaitKeyword.IsKind(SyntaxKind.None))
                return true;
            if (node is LocalDeclarationStatementSyntax ld && !ld.AwaitKeyword.IsKind(SyntaxKind.None))
                return true;
        }
        return false;
    }

    private static string EmitDriver(List<string> directives, List<PreparedSample> samples)
    {
        var sb = new StringBuilder();
        foreach (var d in directives)
            sb.AppendLine(d);
        sb.AppendLine("internal static class __BatchDriver");
        sb.AppendLine("{");
        sb.AppendLine("    internal static int Main(string[] args)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (args.Length != 1) return 2;");
        sb.AppendLine("        switch (args[0])");
        sb.AppendLine("        {");
        foreach (var s in samples)
        {
            var escaped = s.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
            sb.AppendLine($"            case \"{escaped}\": {s.DispatchCall}");
        }
        sb.AppendLine("            default: return 3;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string EmitCombined(List<string> directives, List<PreparedSample> samples)
    {
        var sb = new StringBuilder();
        foreach (var d in directives)
            sb.AppendLine(d);
        sb.AppendLine("public static class __BatchDriver");
        sb.AppendLine("{");
        sb.AppendLine("    public static int Main(string[] args)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (args.Length != 1) return 2;");
        sb.AppendLine("        switch (args[0])");
        sb.AppendLine("        {");
        foreach (var s in samples)
        {
            var escaped = s.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
            sb.AppendLine($"            case \"{escaped}\": {s.DispatchCall}");
        }
        sb.AppendLine("            default: return 3;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        foreach (var s in samples)
        {
            sb.AppendLine();
            sb.AppendLine(s.WrappedSource);
        }
        return sb.ToString();
    }
}
