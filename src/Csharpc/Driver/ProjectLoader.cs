using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Csharpc.Frontend;

namespace Csharpc.Driver;

/// <summary>An evaluated .csproj: what the SDK would hand to csc, gathered for csharpc.</summary>
public sealed record ProjectInfo
{
    public required string ProjectPath { get; init; }
    public required string AssemblyName { get; init; }
    public required string OutputType { get; init; }
    public List<string> Files { get; } = [];
    public List<string> Defines { get; } = [];
    public string? LanguageVersion { get; init; }
    public string? Nullable { get; init; }
    public bool AllowUnsafe { get; init; }
    public bool ImplicitUsings { get; init; }
    /// <summary>&lt;StartupObject&gt;: the type whose Main is the entry point (csc -main).</summary>
    public string? StartupObject { get; init; }
    /// <summary>&lt;InvariantGlobalization&gt; / &lt;PredefinedCulturesOnly&gt;: the runtimeconfig switches
    /// System.Globalization.Invariant / PredefinedCulturesOnly, compiled into the program (null: not set).</summary>
    public bool? InvariantGlobalization { get; init; }
    public bool? PredefinedCulturesOnly { get; init; }
    /// <summary>The assembly's version as the SDK stamps it (FrontendSettings.AssemblyVersion).</summary>
    public string? AssemblyVersion { get; init; } = "1.0.0.0";
    /// <summary>The SDK-generated AssemblyInfo (`[assembly: ...]` lines of the AssemblyAttribute items), null when none.</summary>
    public string? AssemblyInfo { get; set; }
    public List<string> GlobalUsings { get; } = [];
    public List<string> ProjectReferences { get; } = [];
    /// <summary>Explicit &lt;PackageReference&gt; items ("Id Version").</summary>
    public List<string> PackageReferences { get; } = [];
    /// <summary>&lt;Reference&gt; items with an assembly file: compiled from IL (docs/adr/0010-il-frontend.md).</summary>
    public List<string> AssemblyReferences { get; } = [];
    /// <summary>RuntimeHostConfigurationOption items (runtimeconfig.json configProperties), in item order.</summary>
    public List<KeyValuePair<string, string>> RuntimeConfig { get; } = [];
    /// <summary>&lt;FrameworkReference&gt; items other than Microsoft.NETCore.App (Microsoft.AspNetCore.App from Microsoft.NET.Sdk.Web).</summary>
    public List<string> FrameworkReferences { get; } = [];
    /// <summary>&lt;Reference&gt; items csharpc could not map to a file (e.g. GAC-style names).</summary>
    public List<string> UnresolvedReferences { get; } = [];
    /// <summary>What stack traces show of this project (Optimize, DebugType/DebugSymbols, PathMap).</summary>
    public DebugSymbolSettings Symbols { get; init; } = new();
    /// <summary>The source generators csc would run and their inputs (from the csc command line the SDK's Compile target computes).</summary>
    public GeneratorInputs? Generators { get; set; }
    /// <summary>EmbeddedResource files (csc's /resource: arguments): manifest resource name and file.</summary>
    public List<(string Name, string Path)> EmbeddedResources { get; } = [];
    /// <summary>The native libraries NuGet selected for the target's runtime identifier (runtimes/&lt;rid&gt;/native): copied next to the executable.</summary>
    public List<string> NativeAssets { get; } = [];
    /// <summary>NativeAOT's native-linking items (--directpinvoke &amp; co., CompilerOptions): DirectPInvoke, DirectPInvokeList, NativeLibrary, NativeSystemLibrary, LinkerArg.</summary>
    public List<string> DirectPInvokes { get; } = [];
    public List<string> DirectPInvokeLists { get; } = [];
    public List<string> NativeLibraries { get; } = [];
    public List<string> NativeSystemLibraries { get; } = [];
    public List<string> LinkerArgs { get; } = [];
    /// <summary>
    /// NativeAOT's hosting properties (docs/04-runtime.md, "Native hosting"): NativeLib (Shared | Static; a Library project
    /// defaults to Shared, as NativeAOT's targets do), ExportsFile, and the UnmanagedEntryPointsAssembly items
    /// (--generateunmanagedentrypoints).
    /// </summary>
    public string? NativeLib { get; init; }
    public string? ExportsFile { get; init; }
    /// <summary>CustomNativeMain=true: --splitinit.</summary>
    public bool CustomNativeMain { get; init; }
    public bool DisableTransitiveProjectReferences { get; init; }
    public List<string> UnmanagedEntryPointsAssemblies { get; } = [];
    /// <summary>NativeAOT's remaining project properties: OptimizationPreference, IlcInstructionSet, StackTraceSupport,
    /// StripSymbols, IlcFrameworkNativePath, AutoreleasePoolSupport, IlcExportUnmanagedEntrypoints.</summary>
    public string? OptimizationPreference { get; init; }
    public string? InstructionSet { get; init; }
    public string? StackTraceSupport { get; init; }
    public string? StackTraceLineNumberSupport { get; init; }
    public string? StripSymbols { get; init; }
    public string? IlcTrimMetadata { get; init; }
    public string? IlcGenerateDgmlFile { get; init; }
    public string? TypeMapEntryAssembly { get; init; }
    public string? FrameworkNativePath { get; init; }
    public string? OpenSslPath { get; init; }
    public string? AutoreleasePoolSupport { get; init; }
    public string? ExportUnmanagedEntrypoints { get; init; }
    public string? OrderFile { get; init; }
    public string? IntermediateOutputPath { get; init; }
    internal string? EffectiveRestoreRid { get; set; }
    public List<string> TrimmerRootDescriptors { get; } = [];
    public List<string> RdXmlFiles { get; } = [];
    public string ProjectDirectory => Path.GetDirectoryName(ProjectPath)!;
}

/// <summary>
/// Evaluates projects with MSBuild itself (`dotnet msbuild -getProperty/-getItem`, .NET 8+), so
/// globs, Directory.Build.props, conditions, implicit usings and SDK defaults are exactly what
/// `dotnet build` sees. ProjectReferences are evaluated recursively and their sources are folded
/// into the same closed-world compilation (whole-program, like NativeAOT).
/// </summary>
public static class ProjectLoader
{
    private static readonly string[] Properties =
    [
        "AssemblyName", "OutputType", "DefineConstants", "LangVersion", "Nullable", "AllowUnsafeBlocks",
        "ImplicitUsings", "TargetFramework", "TargetFrameworks", "MSBuildProjectFullPath",
        "StartupObject", "InvariantGlobalization", "PredefinedCulturesOnly", "JsonSerializerIsReflectionEnabledByDefault", "PublishAot",
        "AssemblyVersion", "Version", "GenerateAssemblyInfo", "GenerateAssemblyVersionAttribute", "SignAssembly",
        "Optimize", "DebugType", "DebugSymbols", "PathMap", "CopyDebugSymbolFilesFromPackages", "RuntimeIdentifier",
        "TargetFrameworkMoniker", "TargetFrameworkMonikerDisplayName", "GenerateTargetFrameworkAttribute",
        "NativeLib", "ExportsFile", "CustomNativeMain", "DisableTransitiveProjectReferences",
        "OptimizationPreference", "IlcInstructionSet", "StackTraceSupport", "StackTraceLineNumberSupport", "StripSymbols",
        "IlcTrimMetadata", "IlcGenerateDgmlFile", "TypeMapEntryAssembly",
        "IlcFrameworkNativePath", "CsharpcOpenSslPath", "AutoreleasePoolSupport", "IlcExportUnmanagedEntrypoints", "IlcOrderFile",
        "ServerGarbageCollection", "DebuggerSupport",
        "MSBuildProjectExtensionsPath", "MSBuildAllProjects", "IntermediateOutputPath", "BaseIntermediateOutputPath",
    ];

    /// <summary>
    /// [TargetFramework] as the SDK's GenerateTargetFrameworkMonikerAttribute target writes it (its own
    /// "&lt;TFM&gt;.AssemblyAttributes.cs", not an AssemblyAttribute item).
    /// </summary>
    private static string? TargetFrameworkAttribute(string? moniker, string? displayName, string? generate) =>
        moniker is null || string.Equals(generate, "false", StringComparison.OrdinalIgnoreCase) ? null
            : $"[assembly: global::System.Runtime.Versioning.TargetFrameworkAttribute({Literal(moniker)}{(displayName is null ? "" : $", FrameworkDisplayName = {Literal(displayName)}")})]\n";

    /// <summary>
    /// The SDK adds the target-framework symbols (NET, NET11_0, NETCOREAPP, NET5_0_OR_GREATER ...
    /// NETCOREAPP3_1_OR_GREATER) to DefineConstants in this target, not during evaluation, so the
    /// project evaluation runs it: the values reported then are exactly what csc receives.
    /// </summary>
    private const string DefineConstantsTarget = "AddImplicitDefineConstants";

    /// <summary>
    /// What `DefineConstants` holds for a net11.0 C# build when there is no project file (single
    /// files): the C# SDK's configuration symbols plus the target's framework symbols.
    /// </summary>
    public static IEnumerable<string> ImplicitDefines(string configuration)
    {
        yield return "TRACE";
        if (configuration.Equals("Debug", StringComparison.OrdinalIgnoreCase)) yield return "DEBUG";
        else if (configuration.Equals("Release", StringComparison.OrdinalIgnoreCase)) yield return "RELEASE";
        yield return "NET";
        yield return "NET11_0";
        yield return "NETCOREAPP";
        for (var v = 5; v <= 11; v++) yield return $"NET{v}_0_OR_GREATER";
        foreach (var v in new[] { "1_0", "1_1", "2_0", "2_1", "2_2", "3_0", "3_1" }) yield return $"NETCOREAPP{v}_OR_GREATER";
    }

    private static readonly string[] Items = ["Compile", "Using", "ProjectReference", "PackageReference", "Reference", "RuntimeHostConfigurationOption", "FrameworkReference", "AssemblyAttribute",
        "DirectPInvoke", "DirectPInvokeList", "NativeLibrary", "NativeSystemLibrary", "LinkerArg", "UnmanagedEntryPointsAssembly", "TrimmerRootDescriptor", "RdXmlFile"];

    /// <summary>Computes the AssemblyAttribute items the SDK's GenerateAssemblyInfo writes (with the git commit SourceLink adds).</summary>
    private const string AssemblyAttributesTarget = "GetAssemblyAttributes";

    internal sealed record FileDirectives(
        Dictionary<string, string> Properties,
        bool PublishAot,
        Dictionary<string, string> FeatureOverrides,
        bool? InvariantGlobalization,
        bool? PredefinedCulturesOnly);

    internal static FileDirectives ParseFileDirectives(string entryFile)
    {
        var path = Path.GetFullPath(entryFile);
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        var publishAot = true;
        bool? invariant = null, predefined = null;
        var inHeader = true;
        try
        {
            if (File.Exists(path))
                foreach (var raw in File.ReadLines(path))
                {
                    var text = raw.Trim();
                    if (inHeader)
                    {
                        if (text.Length == 0 || text.StartsWith("#!", StringComparison.Ordinal)) continue;
                        if (!text.StartsWith("#:", StringComparison.Ordinal)) inHeader = false;
                    }
                    if (!text.StartsWith("#:property", StringComparison.Ordinal)) continue;
                    var hasSpacePrefix = text.StartsWith("#:property ", StringComparison.Ordinal);
                    var body = text["#:property".Length..].Trim();
                    if (inHeader && hasSpacePrefix)
                        ApplyGlobalizationProperty(body, ref invariant, ref predefined);
                    var eq = body.IndexOfAny(['=', ' ']);
                    if (eq <= 0) continue;
                    var property = body[..eq].Trim();
                    var value = body[(eq + 1)..].Trim().Trim('"');
                    if (property.Equals("PublishAot", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out var aot))
                        publishAot = aot;
                    foreach (var (msbuild, feature) in s_featureSwitchProperties)
                        if (property.Equals(msbuild, StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out var on))
                            overrides[feature] = on ? "true" : "false";
                    if (hasSpacePrefix)
                        properties[property] = value;
                }
        }
        catch (IOException) { }
        return new FileDirectives(properties, publishAot, overrides, invariant, predefined);
    }

    /// <summary>
    /// configProperties of a file-based app (`dotnet run app.cs`, which defaults to PublishAot=true and
    /// so gets the AOT feature switches), as the .NET 11 SDK writes them; EntryPointFilePath and
    /// EntryPointFileDirectoryPath are added per file. Single-file compilations behave like that.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> FileBasedRuntimeConfig(string entryFile) =>
        FileBasedRuntimeConfig(entryFile, ParseFileDirectives(entryFile));

    internal static IEnumerable<KeyValuePair<string, string>> FileBasedRuntimeConfig(string entryFile, FileDirectives directives)
    {
        var path = Path.GetFullPath(entryFile);
        yield return new("EntryPointFilePath", path);
        yield return new("EntryPointFileDirectoryPath", Path.GetDirectoryName(path)!);
        string[] enabled = ["Microsoft.Extensions.DependencyInjection.VerifyOpenGenericServiceTrimmability", "System.Linq.Enumerable.IsSizeOptimized"];
        string[] disabled =
        [
            "System.ComponentModel.DefaultValueAttribute.IsSupported", "System.ComponentModel.Design.IDesignerHost.IsSupported",
            "System.ComponentModel.TypeConverter.EnableUnsafeBinaryFormatterInDesigntimeLicenseContextSerialization",
            "System.ComponentModel.TypeDescriptor.IsComObjectDescriptorSupported", "System.Data.DataSet.XmlSerializationIsSupported",
            "System.Diagnostics.Tracing.EventSource.IsSupported", "System.Net.SocketsHttpHandler.Http3Support",
            "System.Resources.ResourceManager.AllowCustomResourceTypes", "System.Resources.UseSystemResourceKeys",
            "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "System.Runtime.InteropServices.BuiltInComInterop.IsSupported",
            "System.Runtime.InteropServices.EnableConsumingManagedCodeFromNativeHosting", "System.Runtime.InteropServices.EnableCppCLIHostActivation",
            "System.Runtime.InteropServices.Marshalling.EnableGeneratedComInterfaceComImportInterop",
            "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", "System.StartupHookProvider.IsSupported",
            "System.Text.Encoding.EnableUnsafeUTF7Encoding", "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault",
            "System.Threading.Thread.EnableAutoreleasePool", "System.Linq.Expressions.CanEmitObjectArrayDelegate",
        ];
        // `#:property EventSourceSupport=true` and friends: the MSBuild property behind a feature switch wins.
        var overrides = new Dictionary<string, string>(directives.FeatureOverrides, StringComparer.Ordinal);
        var publishAot = directives.PublishAot;
        // File-based apps are published AOT by default and the SDK writes the AOT feature switches; `#:property PublishAot=false`
        // leaves only the binary formatter one (the runtimeconfig `dotnet build app.cs` writes), so the framework's reflection-based
        // JSON, DefaultValueAttribute and the like are on, as in .NET.
        if (publishAot)
        {
            foreach (var name in enabled) yield return new(name, overrides.Remove(name, out var v) ? v : "true");
            foreach (var name in disabled) yield return new(name, overrides.Remove(name, out var v) ? v : "false");
        }
        else
        {
            yield return new("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", overrides.Remove("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", out var binary) ? binary : "false");
            // .NET leaves the JSON switch unset (reflection on) without PublishAot; said here, so csharpc's AOT default doesn't apply.
            yield return new(JsonReflectionSwitch, overrides.Remove(JsonReflectionSwitch, out var json) ? json : "true");
        }
        foreach (var (name, value) in overrides) yield return new(name, value);
    }

    internal const string JsonReflectionSwitch = "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault";

    /// <summary>MSBuild properties the SDK turns into runtimeconfig feature switches (RuntimeHostConfigurationOption).</summary>
    private static readonly (string Property, string Switch)[] s_featureSwitchProperties =
    [
        ("EventSourceSupport", "System.Diagnostics.Tracing.EventSource.IsSupported"),
        ("UseSystemResourceKeys", "System.Resources.UseSystemResourceKeys"),
        ("JsonSerializerIsReflectionEnabledByDefault", "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault"),
        ("UseSizeOptimizedLinq", "System.Linq.Enumerable.IsSizeOptimized"),
        ("AutoreleasePoolSupport", "System.Threading.Thread.EnableAutoreleasePool"),
        ("StackTraceSupport", "System.Diagnostics.StackTrace.IsSupported"),
        ("ServerGarbageCollection", "System.GC.Server"),
        ("DebuggerSupport", "System.Diagnostics.Debugger.IsSupported"),
    ];

    /// <summary>
    /// The version the SDK's generated AssemblyInfo gives the assembly: AssemblyVersion, else Version
    /// without its prerelease/build suffix, else 1.0.0.0. "source" when the SDK generates no
    /// [AssemblyVersion] (the program's own attribute, or 0.0.0.0, applies); null when it can't be
    /// told at compile time (signed assemblies, wildcard versions).
    /// </summary>
    public static string? AssemblyVersionOf(Func<string, string?> property)
    {
        static bool IsFalse(string? v) => string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(property("SignAssembly"), "true", StringComparison.OrdinalIgnoreCase)) return null;
        if (IsFalse(property("GenerateAssemblyInfo")) || IsFalse(property("GenerateAssemblyVersionAttribute"))) return "source";
        var text = property("AssemblyVersion") ?? property("Version")?.Split('-', '+')[0];
        if (text is null) return "1.0.0.0";
        if (!Version.TryParse(text, out var v)) return null;
        return $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}.{Math.Max(v.Revision, 0)}";
    }

    /// <summary>
    /// AssemblyVersionOf for a file-based app: `#:property Name=Value` directives at the top of the
    /// entry file set MSBuild properties.
    /// </summary>
    public static string? FileBasedAssemblyVersion(string entryFile) =>
        FileBasedAssemblyVersion(FileBasedProperties(entryFile));

    internal static string? FileBasedAssemblyVersion(IReadOnlyDictionary<string, string> properties) =>
        AssemblyVersionOf(name => properties.TryGetValue(name, out var v) && v.Length > 0 ? v : null);

    internal static Dictionary<string, string> FileBasedProperties(string entryFile) =>
        ParseFileDirectives(entryFile).Properties;

    /// <summary>
    /// The assembly attributes the SDK's GenerateAssemblyInfo target writes for a file-based app
    /// (Microsoft.NET.GenerateAssemblyInfo.targets with Microsoft.NET.DefaultAssemblyInfo.targets' defaults):
    /// Company/Product/Title default to the assembly name, versions to 1.0.0, and the informational
    /// version gets "+commit" when the file is in a git repository (SourceLink's SourceRevisionId).
    /// </summary>
    public static string? FileBasedAssemblyInfo(string entryFile, string configuration) =>
        FileBasedAssemblyInfo(entryFile, configuration, FileBasedProperties(entryFile));

    internal static string? FileBasedAssemblyInfo(string entryFile, string configuration, IReadOnlyDictionary<string, string> properties)
    {
        string? Prop(string name) => properties.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
        static bool IsFalse(string? v) => string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
        if (IsFalse(Prop("GenerateAssemblyInfo"))) return null;
        var name = Prop("AssemblyName") ?? Path.GetFileNameWithoutExtension(entryFile);
        var versionPrefix = Prop("VersionPrefix") ?? "1.0.0";
        var version = Prop("Version") ?? (Prop("VersionSuffix") is { } suffix ? versionPrefix + "-" + suffix : versionPrefix);
        var assemblyVersion = AssemblyVersionOf(n => n == "Version" ? version : Prop(n));
        var attributes = new List<(string Type, string? Value, string Property)>
        {
            ("AssemblyCompanyAttribute", Prop("Company") ?? name, "GenerateAssemblyCompanyAttribute"),
            ("AssemblyConfigurationAttribute", configuration, "GenerateAssemblyConfigurationAttribute"),
            ("AssemblyCopyrightAttribute", Prop("Copyright"), "GenerateAssemblyCopyrightAttribute"),
            ("AssemblyDescriptionAttribute", Prop("Description"), "GenerateAssemblyDescriptionAttribute"),
            ("AssemblyFileVersionAttribute", Prop("FileVersion") ?? (assemblyVersion is "source" or null ? null : assemblyVersion), "GenerateAssemblyFileVersionAttribute"),
            ("AssemblyInformationalVersionAttribute", Prop("InformationalVersion") ?? InformationalVersion(version, Path.GetDirectoryName(Path.GetFullPath(entryFile))!,
                !IsFalse(Prop("IncludeSourceRevisionInInformationalVersion"))), "GenerateAssemblyInformationalVersionAttribute"),
            ("AssemblyProductAttribute", Prop("Product") ?? name, "GenerateAssemblyProductAttribute"),
            ("AssemblyTitleAttribute", Prop("AssemblyTitle") ?? name, "GenerateAssemblyTitleAttribute"),
            ("AssemblyVersionAttribute", assemblyVersion is "source" ? null : assemblyVersion, "GenerateAssemblyVersionAttribute"),
        };
        var source = new StringBuilder(TargetFrameworkAttribute(".NETCoreApp,Version=v11.0", ".NET 11.0", Prop("GenerateTargetFrameworkAttribute")));
        foreach (var (type, value, property) in attributes)
            if (value is not null && !IsFalse(Prop(property)))
                source.AppendLine($"[assembly: global::System.Reflection.{type}({Literal(value)})]");
        return source.ToString();
    }

    /// <summary>$(InformationalVersion): $(Version), plus "+" and the HEAD commit inside a git repository.</summary>
    private static string InformationalVersion(string version, string directory, bool includeRevision) =>
        includeRevision && GitHeadCommit(directory) is { } commit ? version + "+" + commit : version;

    /// <summary>The commit HEAD points to in the git repository containing <paramref name="directory"/> (what Microsoft.Build.Tasks.Git reads), or null.</summary>
    internal static string? GitHeadCommit(string directory)
    {
        try
        {
            for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                string gitDir;
                if (Directory.Exists(dotGit)) gitDir = dotGit;
                else if (File.Exists(dotGit) && File.ReadAllText(dotGit).Trim() is var link && link.StartsWith("gitdir:", StringComparison.Ordinal))
                    gitDir = Path.GetFullPath(link["gitdir:".Length..].Trim(), dir.FullName);
                else continue;
                // Worktrees keep HEAD in their own directory and refs in the common one.
                var common = File.Exists(Path.Combine(gitDir, "commondir"))
                    ? Path.GetFullPath(File.ReadAllText(Path.Combine(gitDir, "commondir")).Trim(), gitDir) : gitDir;
                var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
                if (!head.StartsWith("ref:", StringComparison.Ordinal)) return head.Length == 40 ? head : null;
                var reference = head["ref:".Length..].Trim();
                foreach (var root in new[] { gitDir, common })
                    if (File.Exists(Path.Combine(root, reference))) return File.ReadAllText(Path.Combine(root, reference)).Trim();
                var packed = Path.Combine(common, "packed-refs");
                if (File.Exists(packed))
                    foreach (var line in File.ReadLines(packed))
                        if (line.EndsWith(" " + reference, StringComparison.Ordinal)) return line[..line.IndexOf(' ')];
                return null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string Literal(string value) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, quote: true);

    /// <summary>
    /// `[assembly: ...]` lines for the SDK's AssemblyAttribute items (GetAssemblyAttributes target, written by
    /// WriteCodeFragment): _Parameter1..N are positional (strings unless _ParameterN_IsLiteral), other
    /// custom metadata named arguments.
    /// </summary>
    private static string? AssemblyAttributeSource(IEnumerable<JsonElement> items)
    {
        var source = new StringBuilder();
        foreach (var item in items)
        {
            if (!item.TryGetProperty("Identity", out var identity) || identity.GetString() is not { Length: > 0 } type) continue;
            var positional = new SortedDictionary<int, string>();
            var named = new List<string>();
            foreach (var meta in item.EnumerateObject())
            {
                var value = meta.Value.GetString() ?? "";
                if (meta.Name.StartsWith("_Parameter", StringComparison.Ordinal))
                {
                    var rest = meta.Name["_Parameter".Length..];
                    if (int.TryParse(rest, out var index))
                    {
                        var literal = item.TryGetProperty(meta.Name + "_IsLiteral", out var isLiteral) && string.Equals(isLiteral.GetString(), "true", StringComparison.OrdinalIgnoreCase);
                        positional[index] = literal ? value : Literal(value);
                    }
                }
                else if (!s_wellKnownItemMetadata.Contains(meta.Name)) named.Add($"{meta.Name} = {Literal(value)}");
            }
            source.AppendLine($"[assembly: global::{type}({string.Join(", ", positional.Values.Concat(named))})]");
        }
        return source.Length > 0 ? source.ToString() : null;
    }

    private static readonly HashSet<string> s_wellKnownItemMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        "Identity", "FullPath", "RootDir", "Filename", "Extension", "RelativeDir", "Directory", "RecursiveDir",
        "ModifiedTime", "CreatedTime", "AccessedTime", "DefiningProjectFullPath", "DefiningProjectDirectory",
        "DefiningProjectName", "DefiningProjectExtension",
    };

    /// <summary>Finds the single project file in a directory (like `dotnet build` with no arguments).</summary>
    public static string? FindProject(string directory)
    {
        var projects = Directory.GetFiles(directory, "*.csproj");
        return projects.Length switch
        {
            0 => null,
            1 => projects[0],
            _ => throw new ArgumentException($"multiple project files in '{directory}'; specify which one to compile"),
        };
    }

    /// <summary>An MSBuild boolean property as the runtimeconfig would get it ("true"/"false", any case).</summary>
    private static bool? Switch(string? value) =>
        value is null ? null : string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase) ? true
        : string.Equals(value.Trim(), "false", StringComparison.OrdinalIgnoreCase) ? false : null;

    /// <summary>
    /// The corelib symbols for the globalization switches (Globalization/GlobalizationMode.cs): csharpc has no
    /// runtimeconfig.json, so the project's values are compiled in; the DOTNET_SYSTEM_GLOBALIZATION_*
    /// environment variables still override them at run time, as in .NET.
    /// </summary>
    public static IEnumerable<string> GlobalizationDefines(bool? invariant, bool? predefinedCulturesOnly)
    {
        if (invariant == true) yield return "CSHARPC_INVARIANT_GLOBALIZATION";
        if (predefinedCulturesOnly == true) yield return "CSHARPC_PREDEFINED_CULTURES_ONLY";
        if (predefinedCulturesOnly == false) yield return "CSHARPC_PREDEFINED_CULTURES_ONLY_FALSE";
    }

    /// <summary>
    /// File-based apps (`dotnet run app.cs`): `#:property InvariantGlobalization=true` and
    /// `#:property PredefinedCulturesOnly=...` directives at the top of an input file.
    /// </summary>
    public static (bool? Invariant, bool? PredefinedCulturesOnly) FileGlobalizationProperties(IEnumerable<string> files)
    {
        bool? invariant = null, predefined = null;
        ApplyFileGlobalizationProperties(files, ref invariant, ref predefined);
        return (invariant, predefined);
    }

    internal static void ApplyFileGlobalizationProperties(IEnumerable<string> files, ref bool? invariant, ref bool? predefined)
    {
        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#!", StringComparison.Ordinal)) continue;
                if (!line.StartsWith("#:", StringComparison.Ordinal)) break;
                if (!line.StartsWith("#:property ", StringComparison.Ordinal)) continue;
                ApplyGlobalizationProperty(line["#:property ".Length..].Trim(), ref invariant, ref predefined);
            }
        }
    }

    private static void ApplyGlobalizationProperty(string assignment, ref bool? invariant, ref bool? predefined)
    {
        var eq = assignment.IndexOf('=');
        if (eq < 0) return;
        var name = assignment[..eq].Trim();
        var value = Switch(assignment[(eq + 1)..]);
        if (name.Equals("InvariantGlobalization", StringComparison.OrdinalIgnoreCase)) invariant = value;
        else if (name.Equals("PredefinedCulturesOnly", StringComparison.OrdinalIgnoreCase)) predefined = value;
    }

    public static ProjectInfo Evaluate(string projectPath, string configuration, IReadOnlyDictionary<string, string>? globalProperties = null, string? runtimeIdentifier = null)
    {
        projectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(projectPath)) throw new FileNotFoundException($"project file '{projectPath}' not found");
        var directory = Path.GetDirectoryName(projectPath)!;

        var info = ParseProjectInfo(projectPath, RunEvaluateJson(projectPath, configuration, globalProperties),
            out var projectRid, out var extensionsPath, out var allProjects);

        // A project with packages is restored for the target's runtime identifier (what `dotnet build -r` and PublishAot
        // do), so NuGet selects runtimes/<rid>/lib assemblies and runtimes/<rid>/native libraries for it; the RID a
        // project or the command line sets wins.
        var rid = info.PackageReferences.Count > 0 && projectRid is null && globalProperties?.ContainsKey("RuntimeIdentifier") != true
            ? runtimeIdentifier : null;
        info.EffectiveRestoreRid = rid;
        var nugetImportsBefore = SnapshotNugetImports(directory, extensionsPath);
        var (packageAssemblies, nativeAssets, generators, resources, didRestore) = ResolveCompilerInputs(
            projectPath, configuration, globalProperties, info.PackageReferences.Count > 0, rid, extensionsPath, allProjects, info.ProjectReferences);
        // Cold compiles (or restores that change obj/*.nuget.g.props/targets) ran the initial evaluation before
        // NuGet generated package buildTransitive imports; re-evaluate now so injected Compile/Using/define/etc.
        // items match a warm compile identically.
        var nugetImportsAfter = didRestore ? SnapshotNugetImports(directory, extensionsPath) : nugetImportsBefore;
        if (didRestore && (nugetImportsBefore is null || nugetImportsAfter is null || !string.Equals(nugetImportsBefore, nugetImportsAfter, StringComparison.Ordinal)))
        {
            info = ParseProjectInfo(projectPath, RunEvaluateJson(projectPath, configuration, globalProperties),
                out var nextProjectRid, out var nextExtensionsPath, out var nextAllProjects);
            var nextRid = info.PackageReferences.Count > 0 && nextProjectRid is null && globalProperties?.ContainsKey("RuntimeIdentifier") != true
                ? runtimeIdentifier : null;
            info.EffectiveRestoreRid = nextRid;
            if (!string.Equals(nextRid, rid, StringComparison.Ordinal))
            {
                (packageAssemblies, nativeAssets, generators, resources, _) = ResolveCompilerInputs(
                    projectPath, configuration, globalProperties, info.PackageReferences.Count > 0, nextRid, nextExtensionsPath, nextAllProjects, info.ProjectReferences);
            }
        }

        info.EmbeddedResources.AddRange(resources);
        info.NativeAssets.AddRange(nativeAssets);
        // NuGet packages ship assemblies: the runtime assets NuGet selected for this target framework (the
        // implementation assemblies, transitive closure included), compiled from IL like any other
        // <Reference> (docs/adr/0010-il-frontend.md).
        info.AssemblyReferences.AddRange(packageAssemblies);
        info.Generators = generators;
        return info;
    }

    /// <summary>
    /// Runs MSBuild's <c>Build</c> target with <c>EmitCompilerGeneratedFiles=true</c> so standalone
    /// NativeAOT csharpc (which cannot dynamically load third-party analyzer DLLs) can reuse the exact
    /// <c>.g.cs</c> files emitted by csc instead of failing with <c>CS8034</c>.
    /// </summary>
    private static List<string> ResolvePreGeneratedFiles(
        string projectPath, string configuration, IReadOnlyDictionary<string, string>? globalProperties,
        string? runtimeIdentifier, string? intermediateOutputPath)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        if (intermediateOutputPath is { Length: > 0 } relObj)
        {
            var objRoot = Path.GetFullPath(Path.Combine(directory, relObj));
            var candidates = new List<string> { Path.GetFullPath(Path.Combine(objRoot, "generated")) };
            if (runtimeIdentifier is { Length: > 0 })
                candidates.Add(Path.GetFullPath(Path.Combine(objRoot, runtimeIdentifier, "generated")));
            foreach (var defaultGenDir in candidates)
            {
                if (defaultGenDir.StartsWith(objRoot, StringComparison.Ordinal) && Directory.Exists(defaultGenDir))
                {
                    try { Directory.Delete(defaultGenDir, recursive: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        var args = new List<string>
        {
            "msbuild", projectPath, "-nologo",
            $"-p:Configuration={configuration}",
            "-t:Build",
            "-p:EmitCompilerGeneratedFiles=true",
            "-p:RestoreRecursive=false",
            "-p:NonExistentFile=__csharpc_NonExistentFile__",
            "-getProperty:CompilerGeneratedFilesOutputPath",
            "-getProperty:IntermediateOutputPath",
        };
        foreach (var (k, v) in globalProperties ?? new Dictionary<string, string>())
            args.Add($"-p:{k}={EscapeGlobalPropertyValue(v)}");
        if (runtimeIdentifier is not null)
            args.AddRange([$"-p:RuntimeIdentifier={runtimeIdentifier}", "-p:UseAppHost=false", "-p:SelfContained=false"]);

        string json;
        try { json = RunDotnetJson(args, directory); }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException($"could not pre-generate source-generator outputs for '{Path.GetFileName(projectPath)}' via MSBuild: {e.Message}", e);
        }
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Properties", out var props)) return [];
        var customDir = props.TryGetProperty("CompilerGeneratedFilesOutputPath", out var cg) ? cg.GetString() : null;
        var objDir = props.TryGetProperty("IntermediateOutputPath", out var io) ? io.GetString() : null;
        string? genDir = !string.IsNullOrWhiteSpace(customDir)
            ? Path.GetFullPath(customDir, directory)
            : !string.IsNullOrWhiteSpace(objDir)
                ? Path.GetFullPath(Path.Combine(objDir, "generated"), directory)
                : null;
        if (genDir is null || !Directory.Exists(genDir)) return [];
        return [.. Directory.EnumerateFiles(genDir, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Order(StringComparer.Ordinal)];
    }

    private static string RunEvaluateJson(string projectPath, string configuration, IReadOnlyDictionary<string, string>? globalProperties)
    {
        var args = new List<string> { "msbuild", projectPath, "-nologo", $"-p:Configuration={configuration}", $"-t:{DefineConstantsTarget};{AssemblyAttributesTarget}" };
        foreach (var (k, v) in globalProperties ?? new Dictionary<string, string>()) args.Add($"-p:{k}={EscapeGlobalPropertyValue(v)}");
        args.AddRange(Properties.Select(p => $"-getProperty:{p}"));
        args.AddRange(Items.Select(i => $"-getItem:{i}"));
        return RunDotnetJson(args, Path.GetDirectoryName(projectPath)!);
    }

    private static string? SnapshotNugetImports(string directory, string? extensionsPath)
    {
        try
        {
            var extDir = !string.IsNullOrEmpty(extensionsPath) ? Path.GetFullPath(extensionsPath, directory) : Path.Combine(directory, "obj");
            if (!Directory.Exists(extDir)) return "";
            var files = Directory.EnumerateFiles(extDir, "*.nuget.g.props")
                .Concat(Directory.EnumerateFiles(extDir, "*.nuget.g.targets"))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToList();
            if (files.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var file in files)
            {
                sb.Append(Path.GetFileName(file)).Append(':');
                sb.Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))).Append('\n');
            }
            return sb.ToString();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static ProjectInfo ParseProjectInfo(string projectPath, string json, out string? projectRid, out string? extensionsPath, out string? allProjects)
    {
        using var doc = JsonDocument.Parse(json);
        var props = doc.RootElement.GetProperty("Properties");
        var items = doc.RootElement.GetProperty("Items");
        string? Prop(string name) => props.TryGetProperty(name, out var v) && v.GetString() is { Length: > 0 } s ? s : null;
        IEnumerable<JsonElement> Item(string name) =>
            items.TryGetProperty(name, out var arr) ? arr.EnumerateArray() : [];
        static string? Meta(JsonElement item, string name) =>
            item.TryGetProperty(name, out var v) && v.GetString() is { Length: > 0 } s ? s : null;

        if (Prop("TargetFramework") is null && Prop("TargetFrameworks") is { } tfms)
            throw new InvalidOperationException($"multi-targeted project ({tfms}); pass -p:TargetFramework=<tfm>");

        var info = new ProjectInfo
        {
            ProjectPath = projectPath,
            AssemblyName = Prop("AssemblyName") ?? Path.GetFileNameWithoutExtension(projectPath),
            OutputType = Prop("OutputType") ?? "Library",
            LanguageVersion = Prop("LangVersion"),
            Nullable = Prop("Nullable"),
            AllowUnsafe = string.Equals(Prop("AllowUnsafeBlocks"), "true", StringComparison.OrdinalIgnoreCase),
            ImplicitUsings = Prop("ImplicitUsings") is "enable" or "true",
            StartupObject = Prop("StartupObject"),
            InvariantGlobalization = Switch(Prop("InvariantGlobalization")),
            PredefinedCulturesOnly = Switch(Prop("PredefinedCulturesOnly")),
            AssemblyVersion = AssemblyVersionOf(Prop),
            NativeLib = Prop("NativeLib") ?? (string.Equals(Prop("OutputType") ?? "Library", "Library", StringComparison.OrdinalIgnoreCase) ? "Shared" : null),
            CustomNativeMain = string.Equals(Prop("CustomNativeMain"), "true", StringComparison.OrdinalIgnoreCase),
            DisableTransitiveProjectReferences = string.Equals(Prop("DisableTransitiveProjectReferences"), "true", StringComparison.OrdinalIgnoreCase),
            ExportsFile = Prop("ExportsFile") is { } exports ? Path.GetFullPath(exports, Path.GetDirectoryName(projectPath)!) : null,
            OptimizationPreference = Prop("OptimizationPreference")?.Trim(),
            InstructionSet = Prop("IlcInstructionSet")?.Trim(),
            StackTraceSupport = Prop("StackTraceSupport")?.Trim(),
            StackTraceLineNumberSupport = Prop("StackTraceLineNumberSupport")?.Trim(),
            StripSymbols = Prop("StripSymbols")?.Trim(),
            IlcTrimMetadata = Prop("IlcTrimMetadata")?.Trim(),
            IlcGenerateDgmlFile = Prop("IlcGenerateDgmlFile")?.Trim(),
            TypeMapEntryAssembly = Prop("TypeMapEntryAssembly")?.Trim(),
            FrameworkNativePath = Prop("IlcFrameworkNativePath")?.Trim() is { Length: > 0 } nativePath
                ? Path.GetFullPath(nativePath, Path.GetDirectoryName(projectPath)!)
                : null,
            OpenSslPath = Prop("CsharpcOpenSslPath")?.Trim() is { Length: > 0 } openSslPath
                ? Path.GetFullPath(openSslPath, Path.GetDirectoryName(projectPath)!)
                : null,
            AutoreleasePoolSupport = Prop("AutoreleasePoolSupport")?.Trim(),
            ExportUnmanagedEntrypoints = Prop("IlcExportUnmanagedEntrypoints")?.Trim(),
            OrderFile = Prop("IlcOrderFile")?.Trim() is { Length: > 0 } orderFile
                ? Path.GetFullPath(orderFile, Path.GetDirectoryName(projectPath)!)
                : null,
            IntermediateOutputPath = Prop("IntermediateOutputPath") is { } iop
                ? Path.GetFullPath(iop, Path.GetDirectoryName(projectPath)!)
                : Prop("BaseIntermediateOutputPath") is { } biop
                    ? Path.GetFullPath(biop, Path.GetDirectoryName(projectPath)!)
                    : Path.Combine(Path.GetDirectoryName(projectPath)!, "obj"),
            // csc gets /optimize from Optimize, and writes a PDB (which gives stack traces their
            // " in file:line N") for any DebugType but none; DebugSymbols (false in Release) only
            // matters without a DebugType.
            Symbols = new DebugSymbolSettings
            {
                Optimize = string.Equals(Prop("Optimize"), "true", StringComparison.OrdinalIgnoreCase),
                HasPdb = Prop("DebugType") is { } debugType
                    ? !debugType.Equals("none", StringComparison.OrdinalIgnoreCase)
                    : !string.Equals(Prop("DebugSymbols"), "false", StringComparison.OrdinalIgnoreCase),
                PathMap = Prop("PathMap"),
                PackagePdbs = string.Equals(Prop("CopyDebugSymbolFilesFromPackages"), "true", StringComparison.OrdinalIgnoreCase),
            },
        };

        info.AssemblyInfo = TargetFrameworkAttribute(Prop("TargetFrameworkMoniker"), Prop("TargetFrameworkMonikerDisplayName"), Prop("GenerateTargetFrameworkAttribute"))
            + AssemblyAttributeSource(Item("AssemblyAttribute"));
        info.Defines.AddRange((Prop("DefineConstants") ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        foreach (var c in Item("Compile"))
            if (Meta(c, "FullPath") is { } path && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                info.Files.Add(path);

        // <Using Include="X" [Alias="Y"] [Static="true"] /> -> global using lines (what the SDK's
        // GenerateGlobalUsings target writes to obj/.../X.GlobalUsings.g.cs during a build).
        foreach (var u in Item("Using"))
        {
            var ns = Meta(u, "Identity")!;
            if (Meta(u, "Alias") is { } alias) info.GlobalUsings.Add($"global using {alias} = global::{ns};");
            else if (string.Equals(Meta(u, "Static"), "true", StringComparison.OrdinalIgnoreCase)) info.GlobalUsings.Add($"global using static global::{ns};");
            else info.GlobalUsings.Add($"global using global::{ns};");
        }

        foreach (var r in Item("ProjectReference"))
            if (Meta(r, "FullPath") is { } path) info.ProjectReferences.Add(path);

        // Microsoft.NET.Sdk.Web adds Microsoft.AspNetCore.App implicitly; Microsoft.NETCore.App is always there.
        foreach (var f in Item("FrameworkReference"))
            if (Meta(f, "Identity") is { } framework && !framework.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)
                && !info.FrameworkReferences.Contains(framework, StringComparer.OrdinalIgnoreCase))
                info.FrameworkReferences.Add(framework);

        // <Reference Include="Name"><HintPath>path/Name.dll</HintPath></Reference> or Include="path/Name.dll".
        foreach (var r in Item("Reference"))
        {
            if (string.Equals(Meta(r, "IsImplicitlyDefined"), "true", StringComparison.OrdinalIgnoreCase)) continue;
            var identity = Meta(r, "Identity") ?? "";
            var candidate = Meta(r, "HintPath") is { } hint ? Path.GetFullPath(hint, info.ProjectDirectory)
                : identity.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? Meta(r, "FullPath") ?? Path.GetFullPath(identity, info.ProjectDirectory)
                : null;
            if (candidate is not null && File.Exists(candidate)) info.AssemblyReferences.Add(candidate);
            else info.UnresolvedReferences.Add(candidate ?? identity);
        }

        // runtimeconfig.json writes the last value of each option; boolean JSON values reach the runtime as "true"/"false".
        foreach (var o in Item("RuntimeHostConfigurationOption"))
            if (Meta(o, "Identity") is { } name)
            {
                var value = Meta(o, "Value") ?? "";
                info.RuntimeConfig.RemoveAll(kv => kv.Key == name);
                info.RuntimeConfig.Add(new(name, bool.TryParse(value, out var flag) ? (flag ? "true" : "false") : value));
            }
        // <PublishAot>false</PublishAot>: what .NET evaluates for it leaves reflection-based JSON on, so csharpc's AOT default doesn't apply
        // (Compiler.WithAotFeatureDefaults); a project that says nothing gets NativeAOT's.
        if (string.Equals(Prop("PublishAot"), "false", StringComparison.OrdinalIgnoreCase) && !info.RuntimeConfig.Any(kv => kv.Key == JsonReflectionSwitch))
            info.RuntimeConfig.Add(new(JsonReflectionSwitch, "true"));
        foreach (var (msbuildProp, switchName) in (ReadOnlySpan<(string, string)>)[
            ("AutoreleasePoolSupport", "System.Threading.Thread.EnableAutoreleasePool"),
            ("StackTraceSupport", "System.Diagnostics.StackTrace.IsSupported"),
            ("ServerGarbageCollection", "System.GC.Server"),
            ("DebuggerSupport", "System.Diagnostics.Debugger.IsSupported")])
        {
            if (Switch(Prop(msbuildProp)) is { } flag && !info.RuntimeConfig.Any(kv => kv.Key == switchName))
                info.RuntimeConfig.Add(new(switchName, flag ? "true" : "false"));
        }
        if (string.Equals(Prop("PublishAot"), "true", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Prop("DebuggerSupport"), "true", StringComparison.OrdinalIgnoreCase)
            && !info.RuntimeConfig.Any(kv => kv.Key == "System.Diagnostics.Debugger.IsSupported"))
            info.RuntimeConfig.Add(new("System.Diagnostics.Debugger.IsSupported", "false"));

        // NativeAOT's native-linking items (Microsoft.NETCore.Native.targets): library names whose P/Invokes are direct calls,
        // and what the linker gets. File items (a list, an archive) are relative to the project; NativeLibrary and LinkerArg
        // may also be plain linker words (-lfoo), which stay as written.
        foreach (var d in Item("DirectPInvoke")) if (Meta(d, "Identity") is { } name) info.DirectPInvokes.Add(name);
        foreach (var d in Item("DirectPInvokeList")) if ((Meta(d, "FullPath") ?? Meta(d, "Identity")) is { } list) info.DirectPInvokeLists.Add(Path.GetFullPath(list, info.ProjectDirectory));
        foreach (var n in Item("NativeLibrary"))
            if (Meta(n, "Identity") is { } library)
                info.NativeLibraries.Add(File.Exists(Path.GetFullPath(library, info.ProjectDirectory)) ? Path.GetFullPath(library, info.ProjectDirectory) : library);
        foreach (var n in Item("NativeSystemLibrary")) if (Meta(n, "Identity") is { } name) info.NativeSystemLibraries.Add(name);
        foreach (var a in Item("LinkerArg")) if (Meta(a, "Identity") is { } arg) info.LinkerArgs.Add(arg);
        foreach (var u in Item("UnmanagedEntryPointsAssembly")) if (Meta(u, "Identity") is { } assembly) info.UnmanagedEntryPointsAssemblies.Add(assembly);
        foreach (var t in Item("TrimmerRootDescriptor"))
            if ((Meta(t, "FullPath") ?? Meta(t, "Identity")) is { } descriptor)
                info.TrimmerRootDescriptors.Add(Path.GetFullPath(descriptor, info.ProjectDirectory));
        foreach (var r in Item("RdXmlFile"))
            if ((Meta(r, "FullPath") ?? Meta(r, "Identity")) is { } rdXml)
                info.RdXmlFiles.Add(Path.GetFullPath(rdXml, info.ProjectDirectory));

        foreach (var p in Item("PackageReference"))
            if (!string.Equals(Meta(p, "IsImplicitlyDefined"), "true", StringComparison.OrdinalIgnoreCase))
                info.PackageReferences.Add(Meta(p, "Identity") + (Meta(p, "Version") is { } v ? " " + v : ""));

        projectRid = Prop("RuntimeIdentifier");
        extensionsPath = Prop("MSBuildProjectExtensionsPath");
        allProjects = Prop("MSBuildAllProjects");
        return info;
    }

    /// <summary>
    /// Restores the project, then runs the SDK's PrepareResources (a .resx becomes obj/.../Name.resources, which csc
    /// then gets as /resource:) and Compile targets (ResolveReferences ... CoreCompile; CoreCompile
    /// alone resolves no references nor targeting-pack analyzers) without running the compiler
    /// (SkipCompilerExecution + ProvideCommandLineArgs, what design-time builds use): the Csc task then
    /// reports the command line csc would get. Its /analyzer, /additionalfile, /analyzerconfig and /features
    /// are the source generators' inputs after everything the SDK does to compute them — targeting packs'
    /// and packages' analyzers (ResolveTargetingPackAssets, ResolvePackageAssets), the Razor SDK's generator
    /// and its .cshtml/.razor additional files with their metadata, the GeneratedMSBuildEditorConfig built from
    /// CompilerVisibleProperty/CompilerVisibleItemMetadata, .editorconfig/.globalconfig discovery, interceptor
    /// namespaces — so csharpc needs no copy of that logic, and it follows the SDK and the packages exactly.
    /// The same run gives the package DLLs `dotnet build` would copy to the output (RuntimeCopyLocalItems).
    /// It writes what a build's Compile prerequisites write in obj/ (restore output, AssemblyInfo, the
    /// editorconfig), never the assembly. NonExistentFile is CoreCompile's always-out-of-date input, so an
    /// earlier `dotnet build` can't make it skip; referenced projects aren't built (BuildProjectReferences=false)
    /// nor restored here (RestoreRecursive=false: each is evaluated, and restored, on its own, in parallel).
    /// </summary>
    private static (List<string> PackageAssemblies, List<string> NativeAssets, GeneratorInputs? Generators, List<(string Name, string Path)> Resources, bool DidRestore) ResolveCompilerInputs(
        string projectPath, string configuration, IReadOnlyDictionary<string, string>? globalProperties, bool hasPackages, string? runtimeIdentifier,
        string? extensionsPath, string? allProjects, IReadOnlyList<string> projectReferences)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        var args = new List<string> { "msbuild", projectPath, "-nologo" };
        var canTrack = CanTrackRestore(globalProperties, projectReferences, extensionsPath);
        var didRestore = !CanSkipRestore(projectPath, directory, configuration, globalProperties, runtimeIdentifier, extensionsPath, allProjects, projectReferences);
        string? restoreFingerprint = null;
        string? stampPath = null;
        if (didRestore)
        {
            args.Add("-restore");
            if (canTrack)
            {
                var extDir = Path.GetFullPath(extensionsPath!, directory);
                var extPrefix = extDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                stampPath = Path.Combine(extDir, RestoreStampFileName);
                restoreFingerprint = RestoreInputFingerprint(projectPath, directory, configuration, runtimeIdentifier, globalProperties, allProjects, extPrefix, out _);
            }
        }
        args.AddRange([$"-p:Configuration={configuration}",
            "-t:ResolvePackageAssets;PrepareResources;Compile", "-p:SkipCompilerExecution=true", "-p:ProvideCommandLineArgs=true",
            "-p:BuildProjectReferences=false", "-p:RestoreRecursive=false", "-p:NonExistentFile=__csharpc_NonExistentFile__",
            "-getItem:RuntimeCopyLocalItems", "-getItem:NativeCopyLocalItems", "-getItem:CscCommandLineArgs"]);
        foreach (var (k, v) in globalProperties ?? new Dictionary<string, string>()) args.Add($"-p:{k}={EscapeGlobalPropertyValue(v)}");
        // The apphost and runtime packs of a RID are not needed to select a package's assets: don't restore them.
        if (runtimeIdentifier is not null) args.AddRange([$"-p:RuntimeIdentifier={runtimeIdentifier}", "-p:UseAppHost=false", "-p:SelfContained=false"]);
        string json;
        try { json = RunDotnetJson(args, directory); }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException(hasPackages
                ? $"could not restore the NuGet packages of '{Path.GetFileName(projectPath)}': {e.Message}"
                : $"could not compute the compiler inputs (source generators) of '{Path.GetFileName(projectPath)}': {e.Message}", e);
        }
        if (didRestore && stampPath is not null && restoreFingerprint is not null)
        {
            try
            {
                var tmp = stampPath + $".{Environment.ProcessId}.tmp";
                File.WriteAllText(tmp, restoreFingerprint, Encoding.UTF8);
                File.Move(tmp, stampPath, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        using var doc = JsonDocument.Parse(json);
        List<string> assemblies = [];
        List<string> natives = [];
        List<string> cscArgs = [];
        if (doc.RootElement.TryGetProperty("Items", out var items))
        {
            if (items.TryGetProperty("NativeCopyLocalItems", out var nativeAssets))
                natives.AddRange(nativeAssets.EnumerateArray()
                    .Select(a => a.TryGetProperty("FullPath", out var p) ? p.GetString() : null)
                    .OfType<string>().Where(File.Exists));
            if (items.TryGetProperty("RuntimeCopyLocalItems", out var assets))
                assemblies.AddRange(assets.EnumerateArray()
                    .Select(a => a.TryGetProperty("FullPath", out var p) ? p.GetString() : null)
                    .Where(p => p is not null && p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p!));
            if (items.TryGetProperty("CscCommandLineArgs", out var cscItems))
                cscArgs.AddRange(cscItems.EnumerateArray().Select(a => a.TryGetProperty("Identity", out var i) ? i.GetString() : null).OfType<string>());
        }
        // A project whose CoreCompile doesn't run the Csc task: the SDK's implicit generators, as for single files.
        if (cscArgs.Count == 0) return (assemblies, natives, null, [], didRestore);
        // Roslyn's own csc command-line parser: the same quoting and path rules as csc.
        var parsed = Microsoft.CodeAnalysis.CSharp.CSharpCommandLineParser.Default.Parse(cscArgs, directory, sdkDirectory: null);
        var generators = new GeneratorInputs
        {
            Analyzers = [.. parsed.AnalyzerReferences.Select(r => Path.GetFullPath(r.FilePath, directory))],
            AdditionalFiles = [.. parsed.AdditionalFiles.Select(f => Path.GetFullPath(f.Path, directory))],
            AnalyzerConfigFiles = [.. parsed.AnalyzerConfigPaths.Select(p => Path.GetFullPath(p, directory))],
            Features = parsed.ParseOptions.Features.ToDictionary(),
            GeneratedFilesDirectory = parsed.GeneratedFilesOutputDirectory ?? parsed.OutputDirectory,
        };
        return (assemblies, natives, generators, EmbeddedResourceArguments(cscArgs, directory), didRestore);
    }

    /// <summary>
    /// The /resource:file[,name[,private]] arguments of the csc command line: the SDK's CoreCompile has already run
    /// GenerateResource (a .resx becomes obj/.../Name.resources) and named each file by its manifest resource name.
    /// Linked resources (/linkresource) are not embedded.
    /// </summary>
    private const string RestoreStampFileName = ".csharpc.restore.stamp";

    private static bool CanTrackRestore(
        IReadOnlyDictionary<string, string>? globalProperties,
        IReadOnlyList<string> projectReferences,
        string? extensionsPath) =>
        // Projects with ProjectReferences can inherit PackageReference changes from transitive graphs.
        projectReferences.Count == 0 && !string.IsNullOrEmpty(extensionsPath);

    private static string? RestoreInputFingerprint(
        string projectPath,
        string directory,
        string configuration,
        string? runtimeIdentifier,
        IReadOnlyDictionary<string, string>? globalProperties,
        string? allProjects,
        string extPrefix,
        out bool hasDirectoryPackagesProps)
    {
        hasDirectoryPackagesProps = false;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var tracked = new SortedDictionary<string, string>(pathComparer);
        bool Record(string file)
        {
            var info = new FileInfo(file);
            if (!info.Exists) return false;
            tracked[Path.GetFullPath(file, directory)] = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            return true;
        }
        try
        {
            if (!Record(projectPath)) return null;
            if (!string.IsNullOrEmpty(allProjects))
            {
                foreach (var entry in allProjects.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var full = Path.GetFullPath(entry, directory);
                    if (full.StartsWith(extPrefix, pathComparison))
                        continue; // Generated by restore itself inside obj/.
                    if (!Record(full)) return null;
                }
            }
            for (var dir = directory; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir)!)
            {
                foreach (var name in (ReadOnlySpan<string>)["Directory.Packages.props", "Directory.Build.props", "Directory.Build.targets", "packages.lock.json", "nuget.config", "NuGet.Config"])
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        if (name == "Directory.Packages.props") hasDirectoryPackagesProps = true;
                        if (!Record(candidate)) return null;
                    }
                }
                if (Path.GetDirectoryName(dir) == dir) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        var sb = new StringBuilder();
        sb.Append("csharpc-restore-v2\n");
        sb.Append("cfg=").Append(configuration).Append('\n');
        sb.Append("rid=").Append(runtimeIdentifier ?? "").Append('\n');
        if (globalProperties is { Count: > 0 })
        {
            foreach (var (key, value) in globalProperties.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append("prop:").Append(key).Append('=').Append(value).Append('\n');
        }
        foreach (var (path, stat) in tracked)
            sb.Append(path).Append('\t').Append(stat).Append('\n');
        return sb.ToString();
    }

    private static bool CanSkipRestore(
        string projectPath,
        string directory,
        string configuration,
        IReadOnlyDictionary<string, string>? globalProperties,
        string? runtimeIdentifier,
        string? extensionsPath,
        string? allProjects,
        IReadOnlyList<string> projectReferences)
    {
        if (!CanTrackRestore(globalProperties, projectReferences, extensionsPath)) return false;
        try
        {
            var extDir = Path.GetFullPath(extensionsPath!, directory);
            var extPrefix = extDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var assetsPath = Path.Combine(extDir, "project.assets.json");
            var cachePath = Path.Combine(extDir, "project.nuget.cache");
            var stampPath = Path.Combine(extDir, RestoreStampFileName);
            var assetsInfo = new FileInfo(assetsPath);
            var cacheInfo = new FileInfo(cachePath);
            var stampInfo = new FileInfo(stampPath);
            if (!assetsInfo.Exists || assetsInfo.Length == 0 || !cacheInfo.Exists || cacheInfo.Length == 0
                || !stampInfo.Exists || stampInfo.Length == 0)
                return false;
            if (stampInfo.LastWriteTimeUtc < assetsInfo.LastWriteTimeUtc || stampInfo.LastWriteTimeUtc < cacheInfo.LastWriteTimeUtc)
                return false;
            var currentFingerprint = RestoreInputFingerprint(projectPath, directory, configuration, runtimeIdentifier, globalProperties, allProjects, extPrefix, out var hasDirectoryPackagesProps);
            if (currentFingerprint is null || !string.Equals(File.ReadAllText(stampPath, Encoding.UTF8), currentFingerprint, StringComparison.Ordinal))
                return false;

            var cutoff = assetsInfo.LastWriteTimeUtc <= cacheInfo.LastWriteTimeUtc ? assetsInfo.LastWriteTimeUtc : cacheInfo.LastWriteTimeUtc;
            bool IsOlder(string file) => File.Exists(file) && File.GetLastWriteTimeUtc(file) < cutoff;

            using (var cacheDoc = JsonDocument.Parse(File.ReadAllBytes(cachePath)))
            {
                var cacheRoot = cacheDoc.RootElement;
                if (cacheRoot.ValueKind != JsonValueKind.Object) return false;
                if (!cacheRoot.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True) return false;
                if (!cacheRoot.TryGetProperty("expectedPackageFiles", out var expected) || expected.ValueKind != JsonValueKind.Array) return false;
                foreach (var item in expected.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } pkgFile || !File.Exists(pkgFile))
                        return false;
                }
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(assetsPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (runtimeIdentifier is not null)
            {
                if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object) return false;
                var suffix = "/" + runtimeIdentifier;
                var foundRid = false;
                foreach (var target in targets.EnumerateObject())
                {
                    if (target.Name.EndsWith(suffix, StringComparison.Ordinal)) { foundRid = true; break; }
                }
                if (!foundRid) return false;
            }
            if (root.TryGetProperty("project", out var project))
            {
                if (project.ValueKind != JsonValueKind.Object) return false;
                if (project.TryGetProperty("restore", out var restore))
                {
                    if (restore.ValueKind != JsonValueKind.Object) return false;
                    if (restore.TryGetProperty("configFilePaths", out var configFiles))
                    {
                        if (configFiles.ValueKind != JsonValueKind.Array) return false;
                        foreach (var cfg in configFiles.EnumerateArray())
                        {
                            if (cfg.ValueKind != JsonValueKind.String) return false;
                            if (cfg.GetString() is { Length: > 0 } cfgPath && !IsOlder(cfgPath)) return false;
                        }
                    }
                    if (restore.TryGetProperty("centralPackageVersionsManagementEnabled", out var cpm)
                        && cpm.ValueKind == JsonValueKind.True && !hasDirectoryPackagesProps)
                        return false;
                }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    // MSBuild splits -p:K1=V1;K2=V2 on raw ';' before unescaping %XX, so escaping ';' and ','
    // blocks property injection while preserving caller-supplied escapes such as %2C in CLI flags.
    private static string EscapeGlobalPropertyValue(string value) =>
        value.Replace(";", "%3B", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    private static List<string> SplitResourceFields(string value)
    {
        List<string> fields = [];
        var sb = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (c == ',' && !inQuotes)
            {
                fields.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    private static List<(string Name, string Path)> EmbeddedResourceArguments(IEnumerable<string> cscArgs, string directory)
    {
        List<(string Name, string Path)> resources = [];
        foreach (var argument in cscArgs)
        {
            var text = argument.Length >= 2 && argument[0] == '"' && argument[^1] == '"'
                ? argument[1..^1]
                : argument;
            string? value = null;
            foreach (var prefix in new[] { "/resource:", "-resource:", "/res:", "-res:" })
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { value = text[prefix.Length..]; break; }
            if (value is null) continue;
            var parts = SplitResourceFields(value);
            var file = Path.GetFullPath(parts[0], directory);
            string name;
            if (File.Exists(file))
            {
                name = parts.Count > 1 && parts[1].Length > 0 ? parts[1] : Path.GetFileName(file);
            }
            else if (parts.Count > 1 && File.Exists(Path.GetFullPath(value.Trim('"'), directory)))
            {
                file = Path.GetFullPath(value.Trim('"'), directory);
                name = Path.GetFileName(file);
            }
            else
            {
                continue; // the item list repeats entries and carries a stray directory
            }
            if (!resources.Any(r => r.Name == name)) resources.Add((name, file));
        }
        return resources;
    }

    /// <summary>
    /// Evaluates the root project and every transitively referenced project, and merges them into
    /// one whole-program compilation input. Each project's files are parsed with its own symbols;
    /// compilation settings (language version, nullable) come from the root; global usings are the
    /// union (they're compilation-wide in a single compilation). Diagnostics come from per-project
    /// compilations (RoslynFrontend.ProjectDiagnostics), like `dotnet build`.
    /// </summary>
    public static (FrontendSettings Settings, ProjectInfo Root, IReadOnlyList<ProjectInfo> All) Load(
        string projectPath, string configuration, TextWriter? log = null, IReadOnlyDictionary<string, string>? globalProperties = null, string? runtimeIdentifier = null)
    {
        var root = Evaluate(projectPath, configuration, globalProperties, runtimeIdentifier);
        var all = new List<ProjectInfo> { root };
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.ProjectPath };
        // Breadth-first over the reference graph; each level's evaluations run in parallel
        // (every `dotnet msbuild` evaluation costs ~1 s of process startup).
        var level = root.ProjectReferences.Select(Path.GetFullPath).Where(seen.Add).ToList();
        while (level.Count > 0)
        {
            foreach (var reference in level) log?.WriteLine($"  project reference: {reference}");
            List<ProjectInfo> evaluated;
            try { evaluated = level.AsParallel().AsOrdered().Select(r => Evaluate(r, configuration, globalProperties, runtimeIdentifier)).ToList(); }
            // PLINQ wraps a failed evaluation; the driver reports the original (as for the root project), not a crash.
            catch (AggregateException e) when (e.Flatten().InnerExceptions.Count > 0)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
                throw;
            }
            all.AddRange(evaluated);
            level = [.. evaluated.SelectMany(p => p.ProjectReferences).Select(Path.GetFullPath).Where(seen.Add)];
        }

        var delegateGenerators = !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
            || Environment.GetEnvironmentVariable("CSHARPC_DELEGATE_GENERATORS") == "1";
        if (delegateGenerators)
        {
            // Run after all projects are restored so `-t:Compile` on a project with ProjectReferences never races a sibling restore.
            for (var i = all.Count - 1; i >= 0; i--)
            {
                var p = all[i];
                if (p.Generators is null || !SourceGenerators.NeedsExternalDelegation(p.Generators, p.Files)) continue;
                var preGenerated = ResolvePreGeneratedFiles(p.ProjectPath, configuration, globalProperties, p.EffectiveRestoreRid, p.IntermediateOutputPath);
                p.Generators = p.Generators with { PreGenerated = true, PreGeneratedFiles = preGenerated };
            }
        }

        var files = all.SelectMany(p => p.Files).Distinct(StringComparer.Ordinal).ToList();
        // Source generators run per project, on that project's own compilation with its own analyzers, options and
        // additional files (RoslynFrontend.Analyze); the merged settings carry the root's, for the parse
        // features and the JSON contexts csharpc synthesizes for the merged program.
        var generators = root.Generators;
        var usings = all.SelectMany(p => p.GlobalUsings).Distinct(StringComparer.Ordinal).ToList();
        var settings = new FrontendSettings
        {
            Files = files,
            Defines = root.Defines,
            LanguageVersion = root.LanguageVersion,
            Nullable = root.Nullable,
            AllowUnsafe = all.Any(p => p.AllowUnsafe),
            GlobalUsings = usings.Count > 0 ? string.Join('\n', usings) : null,
            AssemblyName = root.AssemblyName,
            AssemblyVersion = root.AssemblyVersion,
            AssemblyInfo = root.AssemblyInfo,
            MainTypeName = root.StartupObject,
            IlReferencePaths = [.. all.SelectMany(p => p.AssemblyReferences).Distinct(StringComparer.Ordinal)],
            NativeAssets = [.. all.SelectMany(p => p.NativeAssets).Distinct(StringComparer.Ordinal)],
            SharedFrameworks = [.. all.SelectMany(p => p.FrameworkReferences).Distinct(StringComparer.OrdinalIgnoreCase)],
            RuntimeConfig = root.RuntimeConfig,
            EmbeddedResources = [.. all.SelectMany(p => p.EmbeddedResources.Select(r => new ProgramResource(p.AssemblyName, r.Name, r.Path)))],
            Symbols = root.Symbols,
            Generators = generators,
            Projects = all.Count > 1 ? [.. all.Select(p => new ProjectUnit
            {
                ProjectPath = p.ProjectPath,
                AssemblyName = p.AssemblyName,
                AssemblyVersion = p.AssemblyVersion,
                AssemblyInfo = p.AssemblyInfo,
                IsRoot = ReferenceEquals(p, root),
                Files = p.Files,
                Defines = p.Defines,
                LanguageVersion = p.LanguageVersion,
                Nullable = p.Nullable,
                AllowUnsafe = p.AllowUnsafe,
                GlobalUsings = p.GlobalUsings.Count > 0 ? string.Join('\n', p.GlobalUsings) : null,
                References = [.. p.ProjectReferences.Select(Path.GetFullPath)],
                DisableTransitiveProjectReferences = p.DisableTransitiveProjectReferences,
                Generators = p.Generators,
            })] : [],
        };
        return (settings, root, all);
    }

    private static string RunDotnetJson(List<string> args, string workingDirectory)
    {
        var resultFile = Path.Combine(Path.GetTempPath(), $"csharpc-msbuild-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        args.Add($"-getResultOutputFile:{resultFile}");
        try
        {
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host) ? host : "dotnet";
            var psi = new ProcessStartInfo(dotnet)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = workingDirectory,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            // When invoked from inside an MSBuild build (our targets), don't inherit the parent's node
            // settings — run a fresh, independent evaluation.
            foreach (var key in new[] { "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBUILD_EXE_PATH", "MSBuildLoadMicrosoftTargetsReadOnly" })
                psi.Environment.Remove(key);

            Process process;
            try { process = Process.Start(psi)!; }
            catch (System.ComponentModel.Win32Exception e)
            {
                throw new InvalidOperationException($"could not run '{dotnet}' to evaluate the project ({e.Message})", e);
            }
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            var errText = stderr.Result;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"project evaluation failed (dotnet msbuild exit {process.ExitCode}):\n{stdout}{errText}");
            if (!File.Exists(resultFile))
                throw new InvalidOperationException($"unexpected msbuild output (result file missing):\n{stdout}{errText}");
            return File.ReadAllText(resultFile, Encoding.UTF8);
        }
        finally
        {
            try { File.Delete(resultFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
