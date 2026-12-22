using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Csharpc.Frontend;

/// <summary>
/// Which framework assemblies are compiled from the shared framework's IL instead of being served by
/// the corelib (docs/adr/0013-framework-il.md). By default an assembly of Microsoft.NETCore.App is taken
/// as IL when
///   - the program *uses* it: the sources name one of its namespaces and a public type of it (or one of
///     its extension methods, when no other framework assembly shares the namespace), or an assembly
///     compiled from IL references it (transitively), and
///   - it is *eligible*: it is not System.Private.CoreLib or a facade of what the corelib serves, csharpc
///     implements none of its types (no corelib shadow, no intrinsic), and it calls no native code of the
///     runtime (QCalls, libSystem.*.Native) other than the shims csharpc links statically from the
///     NativeAOT runtime pack, as NativeAOT does (NativeAotPack: libSystem.IO.Compression.Native, ...).
/// `--framework-il A,B` forces eligible assemblies in, and `--framework-il none` turns the automatic
/// choice off. The result joins the IL references like a `-r`: Roslyn binds against the implementation
/// assembly instead of its reference-pack twin, and reachable methods are lowered from its IL. Facades of
/// a chosen System.Private.* library (System.Xml.ReaderWriter for System.Private.Xml) come along, so the
/// types the program binds to are the implementation's.
/// </summary>
public static partial class FrameworkIl
{
    /// <param name="NativeModules">The .NET shims its IL calls (NativeAotPack.Shims), linked from the NativeAOT runtime pack.</param>
    public sealed record Choice(string Name, string Path, string Reason, IReadOnlyList<string> NativeModules);

    /// <summary>One framework assembly as the index records it.</summary>
    private sealed class Assembly
    {
        public required string Name { get; init; }
        /// <summary>The shared-framework directory it is in (not part of the cached index).</summary>
        public string Directory { get; set; } = "";
        /// <summary>Why it can't be compiled from IL; null if it can.</summary>
        public string? Ineligible { get; set; }
        public string[] References { get; set; } = [];
        /// <summary>Assemblies it forwards types to (a facade such as System.Xml.ReaderWriter forwards everything).</summary>
        public string[] ForwardsTo { get; set; } = [];
        /// <summary>
        /// The types it forwards to a System.Private.* library other than CoreLib, with that library (System.Runtime: System.Uri to
        /// System.Private.Uri): an assembly naming one of them through this facade uses that library (ImplementationTwin.cs).
        /// </summary>
        public Dictionary<string, string> ImplementationForwards { get; } = new(StringComparer.Ordinal);
        /// <summary>The full names of the types it forwards into System.Private.* (only while the index is built).</summary>
        public HashSet<string> ForwardedToPrivate { get; } = new(StringComparer.Ordinal);
        /// <summary>.NET shims it P/Invokes (NativeAotPack.Shims): eligible where their archives can be linked.</summary>
        public string[] NativeModules { get; set; } = [];
        /// <summary>Namespace → public top-level type names (no arity).</summary>
        public Dictionary<string, string[]> Types { get; } = new(StringComparer.Ordinal);
        /// <summary>Namespace → public methods of its public static classes (extension methods are used without naming their class).</summary>
        public Dictionary<string, string[]> Extensions { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Assemblies with some types csharpc implements itself (corelib shadows) and the rest portable IL:
    /// eligible anyway. Every member of a shadowed type is redirected to its shadow (the IL of those types
    /// is never lowered, so the native calls in them are not either), and the other types are compiled
    /// from IL. System.Net.Primitives: the whole assembly is IL (over the libSystem.Native contract, corelib/Net/SystemNative.Net.cs, on
    /// Linux and macOS; over iphlpapi on Windows); it had Windows shadows until #441 and stays listed, so its eligibility is unchanged.
    /// System.Net.NetworkInformation: on macOS NetworkInterface and its property types are shadows (getifaddrs in the corelib) and
    /// PhysicalAddress, NetworkInformationException and the rest the program may name (a List&lt;PhysicalAddress&gt; in ASP.NET Core)
    /// come from IL; on Linux all of it is IL over the contract, on Windows over iphlpapi and Winsock (#441).
    /// </summary>
    private static readonly string[] MixedWithShadows = ["System.Net.Primitives", "System.Net.NetworkInformation"];

    /// <summary>
    /// References of an assembly that are not followed when it is chosen: System.ComponentModel.TypeConverter names
    /// System.Net.Security (the native crypto shims), System.Xml.XDocument, System.Resources.Writer and the binary formatter
    /// for designer and serialization types no converter reaches, and the closure must not load (and link the native
    /// shims of) them for a program that creates a PointConverter. A list of what is left out, not of what is kept: a
    /// reference the list misses costs compile time, while one an allow-list misses fails to compile code that is
    /// reached (ColorConverter's static constructor sorts its colors with System.Linq's OrderBy, #376).
    /// </summary>
    private static readonly Dictionary<string, string[]> SkippedReferences = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.ComponentModel.TypeConverter"] = ["System.Net.Security", "System.Xml.XDocument", "System.Resources.Writer", "System.Runtime.Serialization.Formatters"],
    };

    private static readonly string[] CorelibDependencies = ["System.Collections.NonGeneric", "System.Collections", "System.Collections.Concurrent", "System.ComponentModel.TypeConverter"];

    private static string[] Followed(Assembly a) =>
        SkippedReferences.TryGetValue(a.Name, out var skipped) ? [.. a.References.Where(r => !skipped.Contains(r, StringComparer.OrdinalIgnoreCase))] : a.References;

    /// <summary>
    /// Assemblies the program uses that were not compiled from IL, and why (the NativeAOT runtime pack could not be restored, a shim
    /// is missing from it ...): the code generator adds it to "creating instances of X is not supported" so the error says what is missing.
    /// </summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> NotCompiledFromIl = new(StringComparer.OrdinalIgnoreCase);

    // System.Security.Cryptography and System.Net.Security are the framework's IL whole on every target but WASI (their shadow files are
    // WASI-only, #449): over the OpenSSL and GSS-API contracts on Linux (corelib/Crypto/CryptoNative*.cs, corelib/Net/NetSecurityNative.cs),
    // over the OS (Windows) or the pack's shims (macOS, Linux's native TLS mode) in the native TLS mode, which takes them whatever they call.
    public static bool IsMixedWithShadows(string? assembly) => assembly is not null && (MixedWithShadows.Contains(assembly, StringComparer.OrdinalIgnoreCase)
        || NativeTls.On && NativeTls.Family.Contains(assembly, StringComparer.OrdinalIgnoreCase));

    /// <summary>Shared frameworks a project can reference besides Microsoft.NETCore.App.</summary>
    public static readonly string[] SupportedFrameworks = ["Microsoft.AspNetCore.App"];

    /// <summary>
    /// Framework assemblies to compile from IL for these sources. <paramref name="forced"/> are names from
    /// --framework-il; <paramref name="automatic"/> = false is `--framework-il none`. Assemblies already
    /// among the IL references (<paramref name="ilPaths"/>) are not repeated.
    /// </summary>
    public static List<Choice> Select(FrontendSettings settings, IReadOnlyList<string> ilPaths, IReadOnlyList<string> forced, bool automatic, string triple)
    {
        var result = new List<Choice>();
        foreach (var framework in settings.SharedFrameworks)
            if (!SupportedFrameworks.Contains(framework, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"the framework reference '{framework}' is not supported by csharpc yet (supported: Microsoft.NETCore.App, {string.Join(", ", SupportedFrameworks)})");
        if (!automatic && forced.Count == 0) return result;
        if (SharedFramework.Directory is not { } dir)
        {
            if (forced.Count > 0 || settings.SharedFrameworks.Count > 0) throw new InvalidOperationException("--framework-il: the .NET 11 shared framework (Microsoft.NETCore.App) was not found");
            return result;
        }
        var index = Index(dir);
        // Other shared frameworks (ASP.NET Core) have no corelib counterpart: everything of theirs the
        // program uses comes from their IL, with Microsoft.NETCore.App underneath.
        foreach (var framework in settings.SharedFrameworks)
        {
            var frameworkDir = SharedFramework.DirectoryOf(framework)
                ?? throw new InvalidOperationException($"the shared framework {framework} (version 11) was not found next to {dir}; install the matching runtime");
            foreach (var (name, a) in Index(frameworkDir)) index.TryAdd(name, a);
        }
        var given = new HashSet<string>(ilPaths.Select(p => Path.GetFileNameWithoutExtension(p)), StringComparer.OrdinalIgnoreCase);
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(Assembly a, string reason)
        {
            if (given.Contains(a.Name) || !chosen.Add(a.Name)) return;
            result.Add(new Choice(a.Name, Path.Combine(a.Directory, a.Name + ".dll"), reason, a.NativeModules));
        }

        // An assembly that calls .NET's native shims is usable where their static archives can be linked
        // (checked, and the NativeAOT pack restored, only for assemblies the program would take).
        string? Unusable(Assembly a)
        {
            if (a.Ineligible is { } why) return why;
            if (a.NativeModules.Length == 0) return null;
            if (NativeAotPack.ShimDirectory(triple, out var reason) is not { } native)
                return $"it calls .NET's native {string.Join(", ", a.NativeModules)}, {reason}";
            return a.NativeModules.FirstOrDefault(m => !NativeAotPack.HasShim(native, m)) is { } missing
                ? $"it calls .NET's native {missing}, which {NativeAotPack.ShimSource(triple)} doesn't ship as a static library" : null;
        }

        foreach (var name in forced)
        {
            if (!index.TryGetValue(name, out var a))
                throw new InvalidOperationException($"--framework-il: '{name}' is not an assembly of the shared framework ({dir})");
            if (Unusable(a) is { } why) throw new InvalidOperationException($"--framework-il: '{name}' can't be compiled from IL: {why}");
            Add(a, "--framework-il");
        }
        if (!automatic) return result;

        // Uses: a namespace named by the sources (every segment is one of their identifiers) and one of its types.
        var identifiers = SourceIdentifiers(settings);
        // The types of preserialized resources are created by name at run time (ResourceConverters): the assemblies that define
        // them are used as if the sources named them.
        foreach (var type in settings.ResourceTypes)
            foreach (var segment in type.Split('.', '+')) identifiers.Add(segment);
        bool Named(string ns) => ns.Split('.').All(identifiers.Contains);
        var owners = index.Values.SelectMany(a => a.Types.Keys).GroupBy(n => n, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        // In a namespace several assemblies share (System.Linq), an extension method only one of them defines
        // still names it: AsParallel is System.Linq.Parallel's, while Select is everybody's (System.Linq.Queryable's on
        // IQueryable, System.Linq.Parallel's on ParallelQuery). A name several define counts for the assembly named like the
        // namespace, the base one: it is the one every plain collection reaches (Select on an IEnumerable<T> is System.Linq's).
        var methodOwners = index.Values.SelectMany(a => a.Extensions.SelectMany(n => n.Value.Distinct(StringComparer.Ordinal).Select(m => n.Key + "." + m)))
            .GroupBy(m => m, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var a in index.Values.Where(a => a.Ineligible is null).OrderBy(a => a.Name, StringComparer.Ordinal))
        {
            var use = a.Types.Where(n => Named(n.Key)).SelectMany(n => n.Value.Where(identifiers.Contains).Select(t => n.Key + "." + t))
                .Concat(a.Extensions.Where(n => Named(n.Key))
                    .SelectMany(n => n.Value.Where(m => identifiers.Contains(m)
                            && (owners.GetValueOrDefault(n.Key) == 1 || methodOwners.GetValueOrDefault(n.Key + "." + m) == 1
                                || string.Equals(a.Name, n.Key, StringComparison.OrdinalIgnoreCase)))
                        .Select(m => n.Key + "." + m + "()")))
                .OrderBy(u => u, StringComparer.Ordinal).FirstOrDefault();
            if (use is null) continue;
            if (Unusable(a) is { } skipped) NotCompiledFromIl[a.Name] = skipped;
            else Add(a, $"the program uses {use}");
        }

        // Their converters are System.ComponentModel.TypeConverter's (PointConverter, ColorConverter, EnumConverter ...).
        if (settings.ResourceTypes.Count > 0 && index.TryGetValue("System.ComponentModel.TypeConverter", out var converters) && Unusable(converters) is null)
            Add(converters, $"a resource of type {settings.ResourceTypes[0]} is created by its TypeConverter");

        // [DefaultValue(typeof(T), "text")]: the corelib's DefaultValueAttribute converts the text with TypeDescriptor.GetConverter.
        if (identifiers.Contains("DefaultValue") && Named("System.ComponentModel") && index.TryGetValue("System.ComponentModel.TypeConverter", out var defaultValueConverters) && Unusable(defaultValueConverters) is null)
            Add(defaultValueConverters, "the program uses DefaultValueAttribute, which converts its text with TypeDescriptor");

        // TypeDescriptor.GetConverter(typeof(X)) in the sources: the converters it gives (ResourceConverters) are that assembly's.
        if (identifiers.Contains("GetConverter") && Named("System.ComponentModel") && index.TryGetValue("System.ComponentModel.TypeConverter", out var described) && Unusable(described) is null)
            Add(described, "the program calls TypeDescriptor.GetConverter");

        // What the corelib's shadows build on, reached from whichever call the program makes (it names none of these): the X509 certificate
        // collections derive from the real CollectionBase, Parallel.ForEach and Task.Run's helpers use Partitioner, SemaphoreSlim and the
        // JSON shadows use LinkedList and Stack.
        foreach (var dependency in CorelibDependencies)
            if (index.TryGetValue(dependency, out var needed) && needed.Ineligible is null && Unusable(needed) is null)
                Add(needed, "the corelib uses its types");

        // Event sources turned on (EventSourceSupport=true): the start-up's EventSource.InitializeDefaultEventSources preregisters
        // System.Diagnostics.Metrics, whose source (MetricsEventSource) an EventListener creates through an [UnsafeAccessor] naming
        // System.Diagnostics.DiagnosticSource (#455): that assembly is part of the program, as ILCompiler resolves the accessor for NativeAOT.
        if (DefaultEventSourcesOn(settings.RuntimeConfig) && MeterSupported(settings.RuntimeConfig)
            && index.TryGetValue("System.Diagnostics.DiagnosticSource", out var metrics) && Unusable(metrics) is null)
            Add(metrics, "event sources are on, and their start-up preregisters System.Diagnostics.Metrics");

        // The networking types (Socket, Dns, NetworkInterface, and the corelib's SslStream shadow) take and return types of
        // System.Net.Primitives, which come from its IL (IPAddress, IPEndPoint, DnsEndPoint): a program that names any
        // System.Net namespace needs them, even when it never names one of those types (Dns.GetHostAddresses).
        if (Named("System.Net") && index.TryGetValue("System.Net.Primitives", out var primitives) && primitives.Ineligible is null)
            Add(primitives, "the corelib's networking types use its IPAddress and EndPoint types");

        // Closure: what the IL assemblies (the program's and the chosen framework ones) reference.
        // An assembly that names a type through a facade forwarding it to a System.Private.* library (System.Net.Http's
        // [System.Runtime]System.Uri, System.Private.Uri's) uses that library too: it serves the type (ImplementationTwin.cs).
        // The facades an assembly's SkippedReferences leave out are not followed this way either (System.ComponentModel.TypeConverter names
        // [System.Xml.XDocument]XDocument, which would bring System.Private.Xml.Linq, System.Private.Xml, System.Net.Http and their native shims
        // into every program).
        string[] Uses(string name, string path, string[] references) =>
            [.. references, .. ThroughFacades(path, index, SkippedReferences.GetValueOrDefault(name) ?? [])];
        var queue = new Queue<(string Name, string[] References)>();
        var ilNeedsPrincipal = false;
        var ilNeedsRsaXml = false;
        var hasImplementationForwards = index.Values.Any(a => a.ImplementationForwards.Count > 0);
        foreach (var path in ilPaths.Where(File.Exists))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var skipped = SkippedReferences.GetValueOrDefault(name) ?? [];
            var (references, facades) = InspectIlAssembly(path, index, skipped, hasImplementationForwards, ref ilNeedsPrincipal, ref ilNeedsRsaXml);
            queue.Enqueue((name, [.. references, .. facades]));
        }
        // AppDomain.SetPrincipalPolicy / Thread.CurrentPrincipal: GenericPrincipal lives in System.Security.Claims.
        if ((Named("System.Security.Principal") || identifiers.Contains("SetPrincipalPolicy") || identifiers.Contains("CurrentPrincipal") || ilNeedsPrincipal)
            && index.TryGetValue("System.Security.Claims", out var claims) && Unusable(claims) is null)
            Add(claims, "principal policy uses System.Security.Principal.GenericPrincipal");
        // RSA.FromXmlString (System.Security.Cryptography.XmlKeyHelper) binds System.Private.Xml.Linq via [UnsafeAccessorType].
        if ((identifiers.Contains("FromXmlString") || identifiers.Contains("ToXmlString") || ilNeedsRsaXml)
            && index.TryGetValue("System.Private.Xml.Linq", out var xmlLinq) && Unusable(xmlLinq) is null)
            Add(xmlLinq, "RSA.FromXmlString binds System.Xml.Linq via [UnsafeAccessorType]");
        foreach (var choice in result.ToList()) queue.Enqueue((choice.Name, Uses(choice.Name, choice.Path, Followed(index[choice.Name]))));
        while (queue.Count > 0)
        {
            var (from, references) = queue.Dequeue();
            foreach (var reference in references)
            {
                if (chosen.Contains(reference) || given.Contains(reference) || !index.TryGetValue(reference, out var a)) continue;
                if (Unusable(a) is { } skipped)
                {
                    // Kept for the diagnostics of the types it would have given: without it a survey only says "creating instances of ...".
                    NotCompiledFromIl.TryAdd(a.Name, skipped);
                    continue;
                }
                Add(a, $"referenced by {from}");
                queue.Enqueue((a.Name, Uses(a.Name, Path.Combine(a.Directory, a.Name + ".dll"), Followed(a))));
            }
        }

        // Facades of a chosen assembly (System.Xml.ReaderWriter, System.Xml.XDocument for System.Private.Xml and
        // System.Private.Xml.Linq): their reference-pack twins define the types the program binds to, which
        // the implementation defines again; taking the facade instead makes Roslyn follow its forwards.
        foreach (var a in index.Values.Where(a => a.Ineligible is null && a.ForwardsTo.Length > 0).OrderBy(a => a.Name, StringComparer.Ordinal))
            if (a.ForwardsTo.FirstOrDefault(t => t.StartsWith("System.Private.", StringComparison.Ordinal) && chosen.Contains(t)) is { } target)
                Add(a, $"a facade of {target}");
        return result;
    }

    /// <summary>EventSourceSupport=true (System.Diagnostics.Tracing.EventSource.IsSupported): the default event sources are created at start-up.</summary>
    public static bool DefaultEventSourcesOn(IEnumerable<KeyValuePair<string, string>> runtimeConfig) => Switch(runtimeConfig, "System.Diagnostics.Tracing.EventSource.IsSupported") == true;

    /// <summary>EventSource.IsMeterSupported: System.Diagnostics.Metrics.Meter.IsSupported, true unless the configuration turns it off.</summary>
    public static bool MeterSupported(IEnumerable<KeyValuePair<string, string>> runtimeConfig) => Switch(runtimeConfig, "System.Diagnostics.Metrics.Meter.IsSupported") != false;

    private static bool? Switch(IEnumerable<KeyValuePair<string, string>> runtimeConfig, string name) =>
        runtimeConfig.LastOrDefault(c => c.Key == name).Value is { } value && bool.TryParse(value, out var on) ? on : null;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> s_throughFacades = new(StringComparer.Ordinal);

    private static (string[] References, string[] Facades) InspectIlAssembly(
        string path, Dictionary<string, Assembly> index, string[] skipped, bool hasImplementationForwards,
        ref bool needsPrincipal, ref bool needsRsaXml)
    {
        var facadeKey = path + "|" + index.Count + "|" + string.Join(",", skipped);
        var hasCachedRefs = ReferencePackIndex.TryGetCachedAssemblyReferences(path, out var refs);
        var hasCachedFacades = !hasImplementationForwards || s_throughFacades.TryGetValue(facadeKey, out _);
        if (hasCachedRefs && hasCachedFacades && needsPrincipal && needsRsaXml)
            return (refs, hasImplementationForwards ? s_throughFacades[facadeKey] : []);

        using var pe = new PEReader(File.OpenRead(path));
        var md = pe.GetMetadataReader();
        if (!hasCachedRefs)
        {
            refs = ReferencePackIndex.ReadAssemblyReferences(md);
            ReferencePackIndex.RecordAssemblyReferences(path, refs);
        }
        string[] facades = [];
        if (hasImplementationForwards)
        {
            facades = s_throughFacades.TryGetValue(facadeKey, out var cachedFacades)
                ? cachedFacades
                : ReadThroughFacades(md, index, skipped);
            s_throughFacades.TryAdd(facadeKey, facades);
        }
        ScanImplicitIlNeeds(md, ref needsPrincipal, ref needsRsaXml);
        return (refs, facades);
    }

    /// <summary>The System.Private.* libraries (not CoreLib) the assembly's type references reach through a facade's forwards.</summary>
    private static string[] ThroughFacades(string path, Dictionary<string, Assembly> index, string[] skipped)
    {
        if (!index.Values.Any(a => a.ImplementationForwards.Count > 0)) return [];
        return s_throughFacades.GetOrAdd(path + "|" + index.Count + "|" + string.Join(",", skipped), _ =>
        {
            try
            {
                using var pe = new PEReader(File.OpenRead(path));
                return ReadThroughFacades(pe.GetMetadataReader(), index, skipped);
            }
            catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException) { return []; }
        });
    }

    private static string[] ReadThroughFacades(MetadataReader md, Dictionary<string, Assembly> index, string[] skipped)
    {
        var targets = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var h in md.TypeReferences)
            {
                var t = md.GetTypeReference(h);
                if (t.ResolutionScope.Kind != HandleKind.AssemblyReference
                    || md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)t.ResolutionScope).Name) is var scope
                        && skipped.Contains(scope, StringComparer.OrdinalIgnoreCase)
                    || !index.TryGetValue(scope, out var facade)
                    || facade.ImplementationForwards.Count == 0) continue;
                var name = md.GetString(t.Namespace) is { Length: > 0 } ns ? ns + "." + md.GetString(t.Name) : md.GetString(t.Name);
                if (facade.ImplementationForwards.TryGetValue(name, out var target)) targets.Add(target);
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException) { }
        return [.. targets];
    }

    private static void ScanImplicitIlNeeds(MetadataReader md, ref bool needsPrincipal, ref bool needsRsaXml)
    {
        if (needsPrincipal && needsRsaXml) return;
        try
        {
            foreach (var h in md.MemberReferences)
            {
                var name = md.GetString(md.GetMemberReference(h).Name);
                if (name is "SetPrincipalPolicy" or "get_CurrentPrincipal" or "set_CurrentPrincipal") needsPrincipal = true;
                else if (name is "FromXmlString" or "ToXmlString") needsRsaXml = true;
                if (needsPrincipal && needsRsaXml) return;
            }
            if (!needsPrincipal)
            {
                foreach (var h in md.TypeReferences)
                {
                    var t = md.GetTypeReference(h);
                    if (md.GetString(t.Namespace) == "System.Security.Principal"
                        && md.GetString(t.Name) is "PrincipalPolicy" or "IPrincipal" or "GenericPrincipal" or "GenericIdentity")
                    {
                        needsPrincipal = true;
                        break;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException) { }
    }

    /// <summary>What a query expression calls: it ends with `select` or `group`, and the other clauses are these methods (`from int x in xs` is Cast).</summary>
    private static readonly string[] QueryMethods =
        ["Select", "SelectMany", "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "GroupBy", "Join", "GroupJoin", "Cast"];

    /// <summary>Identifiers of the program's sources (and global usings), comments and strings included: a superset of the names it binds to.</summary>
    private static HashSet<string> SourceIdentifiers(FrontendSettings settings)
    {
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        void Scan(string text)
        {
            for (var i = 0; i < text.Length;)
            {
                if (char.IsLetter(text[i]) || text[i] == '_')
                {
                    var start = i;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                    identifiers.Add(text[start..i]);
                }
                else i++;
            }
        }
        foreach (var file in settings.Files.Concat(settings.Projects.SelectMany(p => p.Files)).Distinct(StringComparer.Ordinal))
            if (File.Exists(file)) Scan(File.ReadAllText(file));
        if (settings.GlobalUsings is { } usings) Scan(usings);
        foreach (var project in settings.Projects)
            if (project.GlobalUsings is { } projectUsings) Scan(projectUsings);
        // Query expressions name no method: `from x in xs where x > 1 select x` is Where and Select (System.Linq) to the compiler.
        if (identifiers.Contains("select") || identifiers.Contains("group"))
            foreach (var method in QueryMethods) identifiers.Add(method);
        return identifiers;
    }

    // ---- the index ---------------------------------------------------------------------------

    /// <summary>
    /// Every assembly of the shared framework with its eligibility, references, namespaces, types and
    /// extension methods. Building it reads ~170 metadata tables (~100 ms), so it is cached in the csharpc
    /// cache directory, keyed on the framework directory (whose contents never change) and on this build
    /// of csharpc (eligibility depends on what the corelib implements).
    /// </summary>
    private static Dictionary<string, Assembly> Index(string dir)
    {
        var index = LoadIndex(dir);
        foreach (var a in index.Values) a.Directory = dir;
        return index;
    }

    private static Dictionary<string, Assembly> LoadIndex(string dir)
    {
        var build = typeof(FrameworkIl).Assembly.ManifestModule.ModuleVersionId;
        var shadowHash = CoreLibShadowHash();
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{dir}|{build}|{shadowHash}|6{(IlFirst.On ? "|" + IlFirst.Key : "")}{(NativeTls.On ? "|native-tls" : "")}")))[..16];
        // Named by build, then by framework directory: an index per framework (Microsoft.NETCore.App's and ASP.NET Core's).
        var buildTag = build.ToString("N")[..8];
        var cache = Path.Combine(Driver.Toolchain.CacheDirectoryPath, $"framework-il-{buildTag}-{key}.txt");
        if (File.Exists(cache) && ReadIndex(cache) is { Count: > 0 } cached) return cached;

        var index = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(dir, "*.dll").Order(StringComparer.Ordinal))
        {
            try
            {
                using var pe = new PEReader(File.OpenRead(path));
                if (!pe.HasMetadata) continue;
                var md = pe.GetMetadataReader();
                if (!md.IsAssembly) continue;
                var a = Read(md);
                index[a.Name] = a;
            }
            catch (BadImageFormatException) { }
        }
        MarkFacades(index);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            var temp = cache + "." + Environment.ProcessId + ".tmp";
            File.WriteAllLines(temp, index.Values.OrderBy(a => a.Name, StringComparer.Ordinal).SelectMany(WriteAssembly));
            File.Move(temp, cache, overwrite: true);
            // Indexes of earlier csharpc builds are dead weight.
            foreach (var stale in Directory.EnumerateFiles(Path.GetDirectoryName(cache)!, "framework-il-*.txt"))
                if (!Path.GetFileName(stale).StartsWith($"framework-il-{buildTag}-", StringComparison.Ordinal)) File.Delete(stale);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return index;
    }

    private static Assembly Read(MetadataReader md)
    {
        var a = new Assembly { Name = md.GetString(md.GetAssemblyDefinition().Name) };
        a.References = [.. md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name))];
        a.ForwardsTo = [.. md.ExportedTypes.Select(h => md.GetExportedType(h).Implementation)
            .Where(i => i.Kind == HandleKind.AssemblyReference)
            .Select(i => md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)i).Name)).Distinct(StringComparer.Ordinal)];
        foreach (var h in md.ExportedTypes)
        {
            var e = md.GetExportedType(h);
            if (e.Implementation.Kind == HandleKind.AssemblyReference
                && md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)e.Implementation).Name) is var target
                && target.StartsWith("System.Private.", StringComparison.Ordinal))
            {
                a.ForwardedToPrivate.Add(md.GetString(e.Namespace) + "." + md.GetString(e.Name));
                if (target != "System.Private.CoreLib") a.ImplementationForwards[md.GetString(e.Namespace) + "." + md.GetString(e.Name)] = target;
            }
        }
        var types = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var extensions = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fullNames = new List<string>();
        foreach (var th in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(th);
            if (!t.GetDeclaringType().IsNil || (t.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
            var ns = md.GetString(t.Namespace);
            var name = md.GetString(t.Name);
            var simple = name.IndexOf('`') is var tick and >= 0 ? name[..tick] : name;
            fullNames.Add(ns.Length == 0 ? simple : ns + "." + simple);
            if (ns.Length == 0) continue;
            if (!types.TryGetValue(ns, out var list)) types[ns] = list = [];
            list.Add(simple);
            if ((t.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) != (TypeAttributes.Abstract | TypeAttributes.Sealed)) continue;
            if (!extensions.TryGetValue(ns, out var methods)) extensions[ns] = methods = [];
            foreach (var mh in t.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                if ((m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public) methods.Add(md.GetString(m.Name));
            }
        }
        foreach (var (ns, list) in types) a.Types[ns] = [.. list.Distinct(StringComparer.Ordinal)];
        foreach (var (ns, list) in extensions) a.Extensions[ns] = [.. list.Distinct(StringComparer.Ordinal)];

        var known = KnownTypes();
        // Native code of the .NET runtime it calls: the shims csharpc links from the NativeAOT pack are
        // recorded (eligible where that works), any other (QCalls, libSystem.Native ...) rules it out.
        var shims = new List<string>();
        string? ModuleOfRuntime()
        {
            for (var i = 1; i <= md.GetTableRowCount(TableIndex.ModuleRef); i++)
            {
                var handle = MetadataTokens.ModuleReferenceHandle(i);
                var module = md.GetString(md.GetModuleReference(handle).Name);
                if (!(module.StartsWith("libSystem.", StringComparison.Ordinal) || module.StartsWith("System.", StringComparison.Ordinal) || module == "QCall")) continue;
                // macOS's own libraries (libSystem.dylib: mach_timebase_info in System.Diagnostics.Process's macOS build) are the OS, not .NET's shims.
                if (module.EndsWith(".dylib", StringComparison.Ordinal)) continue;
                // libSystem.Native served by csharpc's C# contract (corelib/IO/SystemNative.cs, corelib/Net/SystemNative.Net.cs): no shim to link,
                // as long as the contract exports every entry point the assembly imports from it.
                if (module == "libSystem.Native" && ServedByNativeContract(md, handle)) continue;
                // The OpenSSL shim, served by the corelib's C# contract over libcrypto/libssl on Linux (corelib/Crypto/CryptoNative*.cs).
                if ((module == CodeGen.ModuleCodeGen.CryptoNativeLibrary || module == CodeGen.ModuleCodeGen.NetSecurityNativeLibrary) && !NativeTls.On
                    && ServedByNativeContract(md, handle)) continue;
                if (!NativeAotPack.MayCall(a.Name, module)) return module;
                shims.Add(module);
            }
            return null;
        }
        // System.Private.CoreLib is the runtime's own code (FCalls, intrinsics, the type system); the other
        // System.Private.* assemblies (Xml, Xml.Linq, DataContractSerialization, Uri) are ordinary libraries
        // behind facades and get the same checks as any other assembly.
        // An assembly of the native TLS mode P/Invokes its shim (the Apple crypto shim on macOS): recorded, whatever else it calls.
        if (NativeTls.On && NativeTls.Family.Contains(a.Name, StringComparer.OrdinalIgnoreCase)) _ = ModuleOfRuntime();
        a.Ineligible = a.Name.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase) ? "it is part of the runtime itself"
            : IsMixedWithShadows(a.Name) ? null
            : ModuleOfRuntime() is { } native ? $"it calls native code of the .NET runtime ({native})"
            : fullNames.FirstOrDefault(known.Contains) is { } shadowed ? $"csharpc implements its type '{shadowed}' itself"
            : null;
        a.NativeModules = [.. shims.Distinct(StringComparer.Ordinal)];
        return a;
    }

    /// <summary>
    /// Facades: an assembly that forwards types into System.Private.* can only be compiled from IL when the
    /// target can (System.Xml.ReaderWriter → System.Private.Xml); System.Runtime, System.Collections ...
    /// are facades of CoreLib, which the corelib serves. Forwards to other assemblies are harmless — Roslyn
    /// follows them to a reference assembly or another assembly compiled from IL: System.Diagnostics.DiagnosticSource
    /// forwards only IsExternalInit to System.Runtime, ASP.NET Core's assemblies forward types they once
    /// defined to their neighbours (FeatureCollection to Microsoft.Extensions.Features).
    /// </summary>
    private static void MarkFacades(Dictionary<string, Assembly> index)
    {
        foreach (var a in index.Values)
        {
            if (a.Ineligible is not null) continue;
            // A library with types of its own that also forwards a few to CoreLib (System.Data.Common: DBNull)
            // stands on its own. It stays a facade when it forwards types its reference-pack twin defines
            // (System.Runtime.InteropServices: DllImportAttribute): with the implementation in the twin's place,
            // those would resolve back to it through the CoreLib facade, and binding would loop, unless the assembly
            // is one whose twin is kept under another name (TwinReference).
            if (a.Types.Values.Any(types => types.Length > 0) && (!ForwardsTwinTypes(a) || TwinReference.Supported(a.Name))) continue;
            var blocked = a.ForwardsTo.FirstOrDefault(t => t.StartsWith("System.Private.", StringComparison.Ordinal)
                && (!index.TryGetValue(t, out var target) || target.Ineligible is not null));
            if (blocked is not null) a.Ineligible = $"it forwards types to {blocked} (a facade)";
        }
    }

    private static bool ForwardsTwinTypes(Assembly a)
    {
        if (a.ForwardedToPrivate.Count == 0) return false;
        var twin = RoslynFrontend.ReferenceAssemblies().OfType<Microsoft.CodeAnalysis.PortableExecutableReference>().Select(r => r.FilePath)
            .FirstOrDefault(p => p is not null && Path.GetFileNameWithoutExtension(p).Equals(a.Name, StringComparison.OrdinalIgnoreCase));
        if (twin is null) return false;
        try
        {
            using var pe = new PEReader(File.OpenRead(twin));
            var md = pe.GetMetadataReader();
            foreach (var th in md.TypeDefinitions)
            {
                var t = md.GetTypeDefinition(th);
                if (t.GetDeclaringType().IsNil && a.ForwardedToPrivate.Contains(md.GetString(t.Namespace) + "." + md.GetString(t.Name))) return true;
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException) { return true; }
        return false;
    }

    // Lines: "A\tname\treason-or-empty\treferences\tforwarded-to\tnative-shims", then "T\tnamespace\ttypes" / "E\tnamespace\tmethods" for it.
    private static IEnumerable<string> WriteAssembly(Assembly a)
    {
        yield return $"A\t{a.Name}\t{a.Ineligible}\t{string.Join(' ', a.References)}\t{string.Join(' ', a.ForwardsTo)}\t{string.Join(' ', a.NativeModules)}";
        foreach (var (ns, names) in a.Types) yield return $"T\t{ns}\t{string.Join(' ', names)}";
        foreach (var (ns, names) in a.Extensions) yield return $"E\t{ns}\t{string.Join(' ', names)}";
        foreach (var (type, target) in a.ImplementationForwards) yield return $"F\t{type}\t{target}";
    }

    private static Dictionary<string, Assembly>? ReadIndex(string path)
    {
        var index = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        Assembly? current = null;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split('\t');
                if (parts is ["A", var name, var reason, var references, var forwards, var natives])
                {
                    current = new Assembly
                    {
                        Name = name, Ineligible = reason.Length == 0 ? null : reason,
                        References = references.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                        ForwardsTo = forwards.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                        NativeModules = natives.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                    };
                    index[name] = current;
                }
                else if (current is not null && parts is ["T" or "E", var ns, var names])
                    (parts[0] == "T" ? current.Types : current.Extensions)[ns] = names.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                else if (current is not null && parts is ["F", var type, var target])
                    current.ImplementationForwards[type] = target;
                else return null;
            }
        }
        catch (IOException) { return null; }
        return index;
    }

    private static string CoreLibShadowHash()
    {
        var corelib = Path.Combine(AppContext.BaseDirectory, "corelib");
        if (!Directory.Exists(corelib)) return "none";
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> lengthPrefix = stackalloc byte[4];
        foreach (var file in Directory.EnumerateFiles(corelib, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var rel = System.Text.Encoding.UTF8.GetBytes(Path.GetRelativePath(corelib, file).Replace('\\', '/'));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, rel.Length);
            hasher.AppendData(lengthPrefix);
            hasher.AppendData(rel);
            var bytes = File.ReadAllBytes(file);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, bytes.Length);
            hasher.AppendData(lengthPrefix);
            hasher.AppendData(bytes);
        }
        return Convert.ToHexString(hasher.GetHashAndReset())[..16];
    }

    private static HashSet<string>? s_known;

    /// <summary>
    /// Top-level library types csharpc implements itself: corelib shadows (`[Shadows]`/`[ShadowMembers]`
    /// in the shipped corelib sources) and the types of hand-written intrinsics.
    /// </summary>
    private static HashSet<string> KnownTypes()
    {
        if (s_known is { } cached) return cached;
        var known = new HashSet<string>(StringComparer.Ordinal);
        var corelib = Path.Combine(AppContext.BaseDirectory, "corelib");
        if (Directory.Exists(corelib))
            foreach (var file in Directory.EnumerateFiles(corelib, "*.cs", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                // A file compiled only into some targets' corelib (its first directive is `#if CSHARPC_TARGET_WINDOWS` or an `||` of such
                // symbols, closed by its last line) shadows nothing on the others. The index describes the host's shared framework, whose
                // IL is that OS's build.
                if (!ForHostTarget(text)) continue;
                foreach (Match m in ShadowAttribute().Matches(text))
                {
                    if (IlFirst.Excluded(m.Groups[1].Value)) continue;
                    var top = m.Groups[1].Value.Split('+')[0];
                    known.Add(top.IndexOf('`') is var tick and >= 0 ? top[..tick] : top);
                }
            }
        known.UnionWith(CodeGen.FunctionCodeGen.TypesLoweredByName);
        // Intrinsic keys are display strings ("System.Console.WriteLine(int)", "System.Array.Length"): every
        // dotted prefix before the parameter list may be a type.
        foreach (var key in CodeGen.Intrinsics.All.Concat(CodeGen.BclValueTypes.All))
        {
            var head = key.IndexOf('(') is var paren and >= 0 ? key[..paren] : key;
            while (head.Contains('<')) head = GenericArguments().Replace(head, "");
            for (var i = head.IndexOf('.'); i >= 0; i = head.IndexOf('.', i + 1)) known.Add(head[..i]);
        }
        // --il-first: an assembly named there is eligible whatever the hand-written intrinsics say about its types.
        if (IlFirst.On) known.RemoveWhere(IlFirst.InListedAssembly);
        return s_known = known;
    }

    private static HashSet<string>? s_contractEntries;

    /// <summary>
    /// The libSystem.Native entry points the corelib exports itself ([RuntimeExport("SystemNative_X", ...)] in its sources), and on Linux the OpenSSL
    /// shim's (CryptoNative_X, corelib/Crypto/CryptoNative*.cs; the other hosts' IL calls their own OS's crypto).
    /// </summary>
    private static HashSet<string> NativeContractEntries()
    {
        if (s_contractEntries is { } cached) return cached;
        var entries = new HashSet<string>(StringComparer.Ordinal);
        var corelib = Path.Combine(AppContext.BaseDirectory, "corelib");
        // The contract is Unix's (Windows' CoreLib and libraries call kernel32 and Winsock directly).
        if (Directory.Exists(corelib) && !OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(corelib, "*.cs", SearchOption.AllDirectories))
                foreach (Match m in NativeContractExport().Matches(File.ReadAllText(file)))
                    if (m.Groups[1].Value.StartsWith("SystemNative_", StringComparison.Ordinal) || OperatingSystem.IsLinux())
                        entries.Add(m.Groups[1].Value);
        return s_contractEntries = entries;
    }

    /// <summary>Whether every method the assembly imports from this module reference is an entry point of the contract.</summary>
    private static bool ServedByNativeContract(MetadataReader md, ModuleReferenceHandle module)
    {
        var entries = NativeContractEntries();
        if (entries.Count == 0) return false;
        foreach (var h in md.MethodDefinitions)
        {
            var import = md.GetMethodDefinition(h).GetImport();
            if (import.Module.IsNil || import.Module != module) continue;
            var name = import.Name.IsNil ? md.GetString(md.GetMethodDefinition(h).Name) : md.GetString(import.Name);
            if (!entries.Contains(name)) return false;
        }
        return true;
    }

    [GeneratedRegex(@"\[RuntimeExport\(""((?:SystemNative|CryptoNative|NetSecurityNative)_\w+)""")]
    private static partial Regex NativeContractExport();

    private static bool ForHostTarget(string source)
    {
        var lines = source.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)).ToList();
        if (lines is not [var first, .., var last] || last != "#endif" || !first.StartsWith("#if CSHARPC_TARGET_", StringComparison.Ordinal)) return true;
        var targets = first["#if ".Length..].Split("||", StringSplitOptions.TrimEntries);
        // WASI is never the host: a file for WASI (and other OSes) shadows nothing in the host's index, whose IL is the host OS's build.
        if (!targets.All(t => t is "CSHARPC_TARGET_WINDOWS" or "CSHARPC_TARGET_MACOS" or "CSHARPC_TARGET_LINUX" or "CSHARPC_TARGET_WASI" or "CSHARPC_TARGET_ANDROID")) return true;
        var host = OperatingSystem.IsWindows() ? "CSHARPC_TARGET_WINDOWS" : OperatingSystem.IsMacOS() ? "CSHARPC_TARGET_MACOS" : "CSHARPC_TARGET_LINUX";
        return targets.Contains(host);
    }

    [GeneratedRegex(@"\[(?:Shadows|ShadowMembers)\(""([^""]+)""\)\]")]
    private static partial Regex ShadowAttribute();

    [GeneratedRegex(@"<[^<>]*>")]
    private static partial Regex GenericArguments();
}
