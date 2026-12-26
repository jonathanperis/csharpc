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
        "ModuleInitializer",
        "DefaultThreadCurrentCulture",
        "CurrentCulture",
    };

    private sealed record PreparedSample(
        string Name,
        string NamespaceName,
        string WrappedSource,
        string DispatchCall);

    private static int Main(string[] args)
    {
        string? manifestPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--manifest" && i + 1 < args.Length)
                manifestPath = args[++i];
            else
            {
                Console.Error.WriteLine($"batch-merger: unknown argument '{args[i]}'");
                return 2;
            }
        }

        if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
        {
            Console.Error.WriteLine("usage: BatchMerger --manifest <manifest.json>");
            return 2;
        }

        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))
            ?? throw new InvalidOperationException("empty manifest");

        var result = new MergeResult();
        var prepared = new List<PreparedSample>(manifest.Samples.Count);

        for (var i = 0; i < manifest.Samples.Count; i++)
        {
            var entry = manifest.Samples[i];
            var ns = $"__B_{i}";
            if (!TryPrepare(entry, ns, out var sample, out var skipReason))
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

    private static bool TryPrepare(
        SampleEntry entry,
        string ns,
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
                    var exprText = ma.Expression.ToString();
                    if ((exprText is "Assembly" or "System.Reflection.Assembly") ||
                        ((exprText is "Environment" or "System.Environment") && memberName == "Exit") ||
                        ((exprText is "Console" or "System.Console") && memberName is "SetOut" or "SetIn" or "SetError"))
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

    private sealed class InternalEntryRewriter(TypeDeclarationSyntax entryType, MethodDeclarationSyntax entryMethod)
        : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
            return ReferenceEquals(node, entryType)
                ? visited.WithModifiers(MakeInternal(visited.Modifiers))
                : visited;
        }

        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        {
            var visited = (StructDeclarationSyntax)base.VisitStructDeclaration(node)!;
            return ReferenceEquals(node, entryType)
                ? visited.WithModifiers(MakeInternal(visited.Modifiers))
                : visited;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (!ReferenceEquals(node, entryMethod))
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
