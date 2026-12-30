namespace Csharpc.Driver;

public enum EmitKind { Exe, Obj, Asm, LlvmIr, LlvmBc }

/// <summary>NativeAOT's NativeLib: none (an executable), a shared library, or a static archive (docs/04-runtime.md, "Native hosting").</summary>
public enum NativeLibKind { None, Shared, Static }

public sealed record CompilerOptions
{
    public List<string> Inputs { get; } = [];
    public string? Output { get; set; }
    public EmitKind Emit { get; set; } = EmitKind.Exe;
    public int OptLevel { get; set; } = 2;
    /// <summary>0 = optimize for speed, 1 = -Os, 2 = -Oz (smallest).</summary>
    public int SizeLevel { get; set; }
    /// <summary>Whether an explicit <c>-O*</c> / <c>-Os</c> / <c>-Oz</c> flag was passed on the CLI.</summary>
    public bool OptLevelExplicit { get; set; }
    /// <summary>Strip symbols from executables (null = default: strip unless -g).</summary>
    public bool? Strip { get; set; }
    /// <summary>Link a fully static executable (no libc.so at run time).</summary>
    public bool Static { get; set; }
    public string? Target { get; set; }
    /// <summary>--sysroot &lt;dir&gt; (or $CSHARPC_SYSROOT): target sysroot forwarded to clang for runtime compilation and linking (#980).</summary>
    public string? Sysroot { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_SYSROOT") is { } sr && !string.IsNullOrWhiteSpace(sr) ? sr : null;
    public string? Cpu { get; set; }
    public string? Features { get; set; }
    /// <summary>Whether non-enabled hardware ISAs may be tested optimistically at run time (false with <c>-optimistic</c>).</summary>
    public bool OptimisticIsa { get; set; } = true;
    public bool DumpCfg { get; set; }
    /// <summary>Print the decoded IL blocks of methods compiled from IL (--dump-il).</summary>
    public bool DumpIl { get; set; }
    /// <summary>--il-survey: lower every non-generic method of the IL assemblies, reachable or not (tools/il-survey).</summary>
    public bool IlSurvey { get; set; }
    /// <summary>--il-survey=A,B: survey only these IL assemblies (default: all of them).</summary>
    public List<string> IlSurveyAssemblies { get; } = [];
    /// <summary>--il-survey-shard i/n: survey only the types whose name hashes to shard i of n (bounded memory on large assemblies).</summary>
    public (int Index, int Count) IlSurveyShard { get; set; } = (0, 1);
    /// <summary>Assemblies without sources (-r): bound against and compiled from IL (docs/adr/0010-il-frontend.md).</summary>
    public List<string> References { get; } = [];
    /// <summary>
    /// --directpinvoke (NativeAOT's ILC option, MSBuild item DirectPInvoke): library names ("foo") or single entry points
    /// ("foo!entry") whose [DllImport]s are direct calls resolved by the linker, not dlopen at run time.
    /// </summary>
    public List<string> DirectPInvokes { get; } = [];
    /// <summary>--directpinvokelist (MSBuild item DirectPInvokeList): text files with one DirectPInvoke entry per line.</summary>
    public List<string> DirectPInvokeLists { get; } = [];
    /// <summary>--native-library (MSBuild item NativeLibrary): static archives, objects or libraries added to the link line.</summary>
    public List<string> NativeLibraries { get; } = [];
    /// <summary>--native-system-library (MSBuild item NativeSystemLibrary): system libraries linked by name (-l&lt;name&gt;).</summary>
    public List<string> NativeSystemLibraries { get; } = [];
    /// <summary>--linker-arg (MSBuild item LinkerArg): extra arguments for the linker driver.</summary>
    public List<string> LinkerArgs { get; } = [];
    /// <summary>
    /// --framework-native-path (NativeAOT's IlcFrameworkNativePath): the directory of .NET's native shim archives
    /// (libSystem.IO.Compression.Native.a, ...) instead of the NativeAOT runtime pack's; the only source on WebAssembly.
    /// </summary>
    public string? FrameworkNativePath { get; set; }
    /// <summary>
    /// --openssl-path (env CSHARPC_OPENSSL_PATH, MSBuild CsharpcOpenSslPath): directory of bundled OpenSSL 3
    /// static (libssl.a, libcrypto.a) or shared (libssl.so.3, libcrypto.so.3) libraries for Linux/Android targets.
    /// </summary>
    public string? OpenSslPath { get; set; }
    /// <summary>
    /// --nativelib (MSBuild NativeLib=Shared|Static): a library entered through its [UnmanagedCallersOnly(EntryPoint)] exports.
    /// The command line gives a shared library, or a static archive when the output is named *.a / *.lib.
    /// </summary>
    public NativeLibKind NativeLib { get; set; }
    /// <summary>--splitinit (MSBuild CustomNativeMain=true): the program's entry is __managed__Main, the host's main calls it.</summary>
    public bool SplitInit { get; set; }
    /// <summary>--exportsfile:&lt;file&gt; (MSBuild ExportsFile): where the list of exported symbols is written (an ELF version script,
    /// an Apple exported-symbols list or a Windows .def), as ILC writes it; the link uses it.</summary>
    public string? ExportsFile { get; set; }
    /// <summary>--order (MSBuild IlcOrderFile): file listing symbol order for the linked binary.</summary>
    public string? OrderFile { get; set; }
    /// <summary>--pgo-gen[=&lt;path&gt;] (MSBuild CsharpcPgoGenerate): instrument the binary with LLVM IR PGO counters.</summary>
    public bool PgoGenerate { get; set; }
    /// <summary>Optional default output path passed to <c>__llvm_profile_set_filename</c> when <c>LLVM_PROFILE_FILE</c> is unset.</summary>
    public string? PgoGenOutputPath { get; set; }
    /// <summary>--pgo-use=&lt;profdata&gt; (MSBuild PgoDataFile / CsharpcPgoUse): optimize using an indexed or text LLVM IR profile.</summary>
    public string? PgoUseProfile { get; set; }
    /// <summary>--sample-profile=&lt;prof&gt; (MSBuild CsharpcSampleProfile): optimize using an LLVM SamplePGO profile.</summary>
    public string? SampleProfile { get; set; }
    /// <summary>--bolt=&lt;profile&gt; (MSBuild CsharpcBoltProfile): run post-link llvm-bolt layout optimization on ELF targets.</summary>
    public string? BoltProfile { get; set; }
    /// <summary>--descriptor (MSBuild TrimmerRootDescriptor): ILLink descriptor XML paths.</summary>
    public List<string> Descriptors { get; } = [];
    /// <summary>--root (MSBuild TrimmerRootAssembly): assembly simple names whose types are rooted for reflection.</summary>
    public List<string> RootAssemblies { get; } = [];
    /// <summary>--typemap-entry-assembly (MSBuild TypeMapEntryAssembly): assembly name supplying root [TypeMap] attributes.</summary>
    public string? TypeMapEntryAssembly { get; set; }
    /// <summary>--dgmllog (ILC): optional path to write retained type metadata in DGML format.</summary>
    public string? DgmlLogPath { get; set; }
    /// <summary>--scandgmllog (ILC): optional path to write scanned/retained type metadata in DGML format.</summary>
    public string? ScanDgmlLogPath { get; set; }
    /// <summary>--rdxml (MSBuild RdXmlFile): NativeAOT runtime directives (rd.xml) paths.</summary>
    public List<string> RdXmlFiles { get; } = [];
    /// <summary>--substitution: standalone ILLink substitution XML paths.</summary>
    public List<string> Substitutions { get; } = [];
    /// <summary>--export-unmanaged-entrypoints (MSBuild IlcExportUnmanagedEntrypoints): the exports go into the exports file (null = default).</summary>
    public bool? ExportUnmanagedEntryPoints { get; set; }
    /// <summary>--export-dynamic-symbol:&lt;symbol&gt;[,DATA] (ILC): additional symbols to retain and export dynamically.</summary>
    public List<string> ExportDynamicSymbols { get; } = [];
    /// <summary>Subset of <see cref="ExportDynamicSymbols"/> specified with the COFF <c>,DATA</c> suffix.</summary>
    public HashSet<string> ExportDynamicDataSymbols { get; } = new(StringComparer.Ordinal);
    /// <summary>Warnings collected during CLI parsing and emitted before compilation proceeds.</summary>
    public List<string> Warnings { get; } = [];
    /// <summary>--generateunmanagedentrypoints:&lt;assembly&gt;[,HIDDEN] (MSBuild item UnmanagedEntryPointsAssembly).</summary>
    public List<string> UnmanagedEntryPointAssemblies { get; } = [];
    /// <summary>--aggregateexe:&lt;assembly&gt;=&lt;entrypoint&gt; (MSBuild ProjectReference IncludeInAggregateExecutable=true).</summary>
    public List<(string AssemblyName, string EntryPointSymbol)> AggregateExes { get; } = [];
    /// <summary>--framework-il: shared-framework assemblies forced to compile from IL (docs/adr/0013-framework-il.md).</summary>
    public List<string> FrameworkIl { get; } = [];
    /// <summary>--il-first (or $CSHARPC_IL_FIRST): shared-framework assemblies whose corelib shadows are dropped so they compile from IL (docs/adr/0023-framework-il-first.md).</summary>
    public List<string> IlFirst { get; } = [];
    /// <summary>--framework-il none: no automatic choice of framework assemblies to compile from IL.</summary>
    public bool FrameworkIlAutomatic { get; set; } = true;
    /// <summary>--framework: shared frameworks besides Microsoft.NETCore.App (a project's &lt;FrameworkReference&gt;).</summary>
    public List<string> SharedFrameworks { get; } = [];
    /// <summary>
    /// --corelib il|source: the corelib as a precompiled IL assembly lowered through the IL front-end
    /// (docs/adr/0015-corelib-il.md), or parsed and bound from its C# sources in every compilation.
    /// </summary>
    public bool CoreLibIl { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_CORELIB") != "source"
        // CSHARPC_CHECK_CORELIB=1 validates the corelib's sources inside a program's compilation.
        && Environment.GetEnvironmentVariable("CSHARPC_CHECK_CORELIB") != "1";
    /// <summary>Emit DWARF debug info (-g).</summary>
    public bool Debug { get; set; }
    public bool Verbose { get; set; }
    /// <summary>
    /// --stack-traces / --nostacktracedata: record stack traces even when the program never turns an exception
    /// into text (they then appear in the unhandled-exception report on stderr). False suppresses stack-trace
    /// recording (<c>StackTraceSupport=false</c>, <c>--nostacktracedata</c>, <c>--stacktracedata:none</c>); null = automatic.
    /// </summary>
    public bool? StackTraces { get; set; }
    /// <summary>Include source file names and line numbers in stack-trace metadata (<c>--stacktracedata:frames</c> disables them).</summary>
    public bool StackTraceLines { get; set; } = true;
    /// <summary>Invoked in <c>ilc</c>-compatible mode (<c>--ilc</c>, <c>CSHARPC_ILC_MODE=1</c>, or <c>ilc</c> executable).</summary>
    public bool IlcMode { get; set; }
    /// <summary>Keep full reflection metadata for used members/types (<c>--reflectiondata:all</c> / <c>IlcTrimMetadata=false</c>).</summary>
    public bool ReflectionDataAll { get; set; }
    /// <summary>Runtime configuration switches/knobs overridden from the command line (<c>--feature</c>, <c>--runtimeopt</c>, <c>--runtimeknob</c>).</summary>
    public List<KeyValuePair<string, string>> RuntimeConfig { get; } = [];
    /// <summary>
    /// --allow-unsupported (MSBuild: CsharpcAllowUnsupported=true): a porting aid, never the default (#295). A method csharpc can't
    /// compile is linked as a stub that throws NotSupportedException with the diagnostic's text, reported as a warning instead.
    /// </summary>
    public bool AllowUnsupported { get; set; }
    /// <summary>
    /// --shared-generics / --no-shared-generics (or CSHARPC_SHARED_GENERICS=0 to disable): compile generic code over reference
    /// types once per canonical form (ADR 0026). On by default; --no-shared-generics stays for one release as a way back.
    /// </summary>
    public bool SharedGenerics { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_SHARED_GENERICS") != "0";
    public bool ShowWarnings { get; set; }
    public bool ImplicitUsings { get; set; } = true;
    public HardeningLevel Hardening { get; set; } = HardeningLevel.Default;
    /// <summary>Sanitizers for the C runtime (e.g. "address,undefined"); test builds only.</summary>
    public string? Sanitize { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_SANITIZE") is { Length: > 0 } s ? ValidateSanitize(s) : null;

    /// <summary>Validates a comma-separated sanitizer list so untrusted text cannot inject clang flags.</summary>
    public static string ValidateSanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("invalid value for '--sanitize': expected comma-separated sanitizer names (e.g. address,undefined)");
        foreach (var raw in value.Split(','))
        {
            var token = raw.Trim();
            if (token.Length == 0 || token[0] is not (>= 'a' and <= 'z'))
                throw new ArgumentException($"invalid sanitizer name '{raw}' in '--sanitize={value}'");
            for (int i = 1; i < token.Length; i++)
            {
                char c = token[i];
                if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
                    throw new ArgumentException($"invalid sanitizer name '{raw}' in '--sanitize={value}'");
            }
        }
        return string.Join(',', value.Split(',').Select(static t => t.Trim()));
    }
    public bool RuntimeLto { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_NO_RUNTIME_LTO") != "1";
    /// <summary>Objects and delegates that do not escape their function live in its stack frame (-O1 and up; #457).</summary>
    public bool StackAllocation { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_NO_STACK_ALLOCATION") != "1";
    /// <summary>
    /// The program turns event sources on (EventSourceSupport=true): the runtime is compiled with its event points (runtime/events.c,
    /// -DCSRT_RUNTIME_EVENTS), which a default build never carries. Set by the compiler from the program's runtime configuration.
    /// </summary>
    public bool RuntimeEvents { get; set; }
    /// <summary>
    /// Emit heap write barriers and build the runtime with the nursery as the default collector
    /// (CSHARPC_GC_NURSERY=1 / --gc-nursery). Off by default: barriers inflate binaries past the
    /// size budgets and slow churn on coarse per-chunk cards (docs/adr/0004).
    /// </summary>
    public bool GcNursery { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_GC_NURSERY") == "1";
    /// <summary>
    /// The concurrent marker's write barrier (CSHARPC_GC_CONCURRENT=1 / --gc-concurrent; docs/adr/0020):
    /// a flag test per heap reference store. Experimental, off by default; not on wasm32 (no threads).
    /// </summary>
    public bool GcConcurrent { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_GC_CONCURRENT") == "1";
    public List<string> Defines { get; } = [];
    /// <summary>--no-cache (or $CSHARPC_NO_CACHE=1): disable both whole-build and object caching.</summary>
    public bool NoCache { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_NO_CACHE") == "1";
    /// <summary>--cache-dir &lt;dir&gt; (or $CSHARPC_CACHE_DIR): content-addressed build and object cache for incremental builds (default: &lt;IntermediateOutputPath&gt;/csharpc-cache for .csproj builds).</summary>
    public string? CacheDir { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_NO_CACHE") == "1"
        ? null
        : Environment.GetEnvironmentVariable("CSHARPC_CACHE_DIR") is { Length: > 0 } cd ? Path.GetFullPath(cd) : null;
    public string CC { get; set; } = Environment.GetEnvironmentVariable("CSHARPC_CC") ?? "clang";
    /// <summary>A .csproj to evaluate instead of loose files (drop-in mode).</summary>
    public string? Project { get; set; }
    /// <summary>
    /// Debug (default) or Release, as in `dotnet build`/`dotnet run`: selects the #if symbols
    /// (DEBUG/RELEASE) and project properties only. Optimization and debug info have their own
    /// options, so the default build is a Debug-configured program at -O2.
    /// </summary>
    public string Configuration { get; set; } = "Debug";
    public Dictionary<string, string> Properties { get; } = [];
    /// <summary>
    /// The program as an assembly built by csc (`csharpc app.dll`): everything, Main included, is lowered
    /// from its IL (docs/adr/0010-il-frontend.md, "The program as IL"); null for source and project input.
    /// </summary>
    public string? MainAssembly { get; set; }
    /// <summary>Default output name when the input is a project or an assembly (its AssemblyName).</summary>
    public string? DefaultOutputName { get; set; }

    public const string Usage = """
        csharpc — a C# compiler front-end for LLVM

        Usage: csharpc [options] <file.cs>...
               csharpc [options] <app.dll | app.exe>              (a program built by csc, compiled from its IL)
               csharpc [options] [<project.csproj> | <directory>]   (drop-in: compiles a .NET project)

        Options:
          -o, --output <path>    Output file, or directory (trailing '/' or existing dir) for <AssemblyName>
          -c, --configuration <c> Debug (default) | Release, like dotnet: #if symbols and project properties only
          -p:<Name>=<Value>      MSBuild global property used when evaluating a project
          --emit <kind>          exe (default) | obj | asm | llvm-ir | llvm-bc
          -O0 | -O1 | -O2 | -O3  Optimization level (default: -O2)
          -Os | -Oz              Optimize for size (-Oz: smallest), at -O2 speed otherwise
          --strip | --no-strip   Strip symbols from the executable (default: strip unless -g)
          --static               Link a fully static executable (no shared libc at run time)
          -g, --debug            Emit DWARF debug info (C# source-level debugging with gdb/lldb)
          -g0                    No debug info (default)
          --target <triple>      Target triple (default: host)
          --sysroot <dir>        Target sysroot directory for cross-compilation (also $CSHARPC_SYSROOT)
          --cpu <name>           Target CPU: native, x86-64-v3, znver4, ... (default: best x86-64-vN the host supports; host CPU on AArch64)
          --features <list>      Extra LLVM target features, e.g. +avx512f
          -D <symbol>            Define a preprocessor symbol
          -r, --reference <dll>  Reference an assembly that ships only IL; reachable code is compiled from its IL
          --directpinvoke <name> Bind [DllImport("name")] (or "name!entry") directly: the linker resolves it, as NativeAOT's
                                 <DirectPInvoke Include="name" />; use with --native-library to link the library statically
          --directpinvokelist <file>  A file with one --directpinvoke entry per line (<DirectPInvokeList>)
          --native-library <file>  Add a static archive, object or library to the link (<NativeLibrary Include="file" />)
          --native-system-library <name>  Link a system library by name, -l<name> (<NativeSystemLibrary Include="name" />)
          --linker-arg <arg>     Pass an extra argument to the linker driver (<LinkerArg Include="arg" />)
          --framework-native-path <dir>  Link .NET's native shims (libSystem.IO.Compression.Native.a, ...) from this directory
                                 instead of the NativeAOT runtime pack ($(IlcFrameworkNativePath)); needed on WebAssembly,
                                 which has no pack: archives built for wasm32-wasip1 with the WASI SDK
          --openssl-path <dir>   Use bundled OpenSSL 3 static (libssl.a, libcrypto.a) or shared (libssl.so.3, libcrypto.so.3)
                                 libraries on Linux and Android targets (also $CSHARPC_OPENSSL_PATH)
          --nativelib            Build a native library, as NativeAOT's <NativeLib>: a shared library, or a static archive
                                 when -o names a .a/.lib; entered through [UnmanagedCallersOnly(EntryPoint = "...")] exports
          --generateunmanagedentrypoints:<assembly>[,HIDDEN]
                                 Export the [UnmanagedCallersOnly(EntryPoint)] methods of this assembly too
                                 (<UnmanagedEntryPointsAssembly Include="..." />; HIDDEN: hidden visibility)
          --splitinit            The host provides main (<CustomNativeMain>true</CustomNativeMain>): the program's entry is
                                 int __managed__Main(int argc, char** argv), linked with the host's objects (--native-library)
          --exportsfile:<file>   Write the exported symbols there (version script / exported-symbols list) and link with it
          --order <file>         Order functions in the output according to a symbol-order file (<IlcOrderFile>)
          --pgo-gen[=<path>]     Instrument with LLVM IR PGO counters (writes <path> or $LLVM_PROFILE_FILE)
          --pgo-use <profdata>   Optimize using an LLVM IR profile (.profdata or text :ir)
          --sample-profile <f>   Optimize using an LLVM SamplePGO profile
          --bolt <profile>       Run post-link llvm-bolt layout optimization (ELF targets)
          --descriptor <file>    Keep types and members matched by an ILLink XML descriptor (<TrimmerRootDescriptor>)
          --substitution <file>  Apply an ILLink substitution XML (stub methods/fields, remove resources)
          --rdxml <file>         Apply NativeAOT runtime directives (rd.xml, <RdXmlFile>): keep types, members and generic
                                 instantiations, and give instantiations of the same shape the same directives
          --export-unmanaged-entrypoints  List the exports in the exports file (default for a shared library)
          --framework-il <names> Compile these shared-framework assemblies from their IL (comma-separated);
                                 'none' turns off the automatic choice (assemblies the program uses that
                                 csharpc's corelib does not implement)
          --il-first <names>     Opt-in: drop the corelib's shadows of these shared-framework assemblies (comma-separated;
                                 also $CSHARPC_IL_FIRST) so they compile from the framework's IL (to measure a library before its shadow goes)
          --framework <name>     Also reference this shared framework, like <FrameworkReference> in a project
                                 (Microsoft.AspNetCore.App); its assemblies are compiled from IL
          --corelib <il|source>  Lower the corelib from its precompiled IL (cached) or bind its C# sources
                                 (default: il, or $CSHARPC_CORELIB)
          --no-implicit-usings   Don't add the SDK's implicit global usings
          --no-runtime-lto       Link the runtime as objects instead of LTO-ing its bitcode
          --no-stack-allocation  Heap-allocate every object (no escape analysis; -O1 and up place objects
                                 that do not escape their method in its stack frame)
          --gc-concurrent        Emit the concurrent marker's write barrier (experimental, docs/adr/0020)
          --gc-nursery           Emit heap write barriers and enable the non-moving nursery by default
                                 (also CSHARPC_GC_NURSERY=1; off by default — see docs/adr/0004)
          --shared-generics      Shared generic code for reference types (ADR 0026; default)
          --no-shared-generics   Compile every reference-type generic instantiation separately
          --stack-traces         Record stack traces in every program (default: only programs that print
                                 an exception or read Exception.StackTrace)
          --allow-unsupported    Porting aid: link even when methods use constructs csharpc can't compile yet; each such
                                 method throws NotSupportedException with the diagnostic's text when called (the
                                 diagnostics are printed as warnings). Never on by default
          --hardening <level>    none | default (full RELRO, NX, stack probes, hardened runtime) | max (+ CET IBT/SHSTK or BTI/PAC, SLH)
          --sanitize <list>      Build the runtime with sanitizers, e.g. address,undefined (testing; $CSHARPC_SANITIZE)
          --cc <path>            C compiler used as linker driver (default: $CSHARPC_CC or clang)
          --cache-dir <dir>      Content-addressed build and object cache (default: <IntermediateOutputPath>/csharpc-cache for .csproj; opt-in for loose .cs; also $CSHARPC_CACHE_DIR)
          --no-cache             Disable both build and object caching (also $CSHARPC_NO_CACHE=1)
          --dump-cfg             Print Roslyn's control-flow graphs (csharpc's "MIR")
          --dump-il              Print the IL blocks of methods compiled from IL
          --il-survey            Also lower every non-generic method of the referenced IL assemblies (tools/il-survey)
          --il-survey=<names>    The same, for these IL assemblies only (comma-separated)
          --il-survey-shard <i>/<n>  Survey only the types in shard i of n (by a stable hash of the type name)
          --intrinsics           List the library members csharpc implements
          -j, --jobs <n>         Threads one compilation may use (default: $CSHARPC_THREADS or the processor count;
                                 parallel workers also stay within $CSHARPC_MEMORY_MB or available RAM)
          -W                     Show Roslyn warnings
          -v, --verbose          Print pipeline phases and timings
          --version              Print version information
          -h, --help             Show this help
        """;

    /// <summary>Returns null and prints the reason on invalid arguments.</summary>
    public static CompilerOptions? Parse(string[] args, out bool exitEarly)
    {
        exitEarly = false;
        var rawArgs = args;
        var initialIlcMode = IlcCompat.IsIlcInvocation(args);
        var ilcMode = initialIlcMode;
        args = IlcCompat.ExpandResponseFiles(args, ref ilcMode);
        if (!ilcMode && IlcCompat.IsIlcInvocation(args))
            ilcMode = true;
        if (!initialIlcMode && ilcMode)
        {
            var recheck = true;
            args = IlcCompat.ExpandResponseFiles(rawArgs, ref recheck);
        }
        if (ilcMode)
            return IlcCompat.Parse(args, out exitEarly);
        var o = new CompilerOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"missing value for '{a}'");
            switch (a)
            {
                case "-h" or "--help": Console.WriteLine(Usage); exitEarly = true; return o;
                case "--version": Console.WriteLine($"csharpc {typeof(CompilerOptions).Assembly.GetName().Version} (LLVM C API, Roslyn front-end)"); exitEarly = true; return o;
                case "--intrinsics":
                    foreach (var k in CodeGen.Intrinsics.All) Console.WriteLine(k);
                    exitEarly = true;
                    return o;
                case "-o" or "--output": o.Output = Next(); break;
                case "--emit":
                    o.Emit = Next() switch
                    {
                        "exe" or "link" => EmitKind.Exe,
                        "obj" => EmitKind.Obj,
                        "asm" => EmitKind.Asm,
                        "llvm-ir" or "ll" => EmitKind.LlvmIr,
                        "llvm-bc" or "bc" => EmitKind.LlvmBc,
                        var k => throw new ArgumentException($"unknown --emit kind '{k}'"),
                    };
                    break;
                case "-O0" or "-O1" or "-O2" or "-O3": o.OptLevel = a[2] - '0'; o.SizeLevel = 0; o.OptLevelExplicit = true; break;
                case "-Os" or "-Oz": o.OptLevel = 2; o.SizeLevel = a == "-Os" ? 1 : 2; o.OptLevelExplicit = true; break;
                case "--strip": o.Strip = true; break;
                case "--no-strip": o.Strip = false; break;
                case "--static": o.Static = true; break;
                case "-c" or "--configuration": o.Configuration = Next(); break;
                case var _ when a.StartsWith("-p:", StringComparison.Ordinal) || a.StartsWith("/p:", StringComparison.Ordinal):
                {
                    var kv = a[3..];
                    var eq = kv.IndexOf('=');
                    if (eq <= 0) throw new ArgumentException($"expected -p:Name=Value, got '{a}'");
                    o.Properties[kv[..eq]] = kv[(eq + 1)..];
                    break;
                }
                case "--target": o.Target = Next(); break;
                case "--sysroot":
                {
                    var sysroot = Next();
                    if (string.IsNullOrWhiteSpace(sysroot)) throw new ArgumentException("missing value for '--sysroot'");
                    o.Sysroot = sysroot;
                    break;
                }
                case var _ when a.StartsWith("--sysroot=", StringComparison.Ordinal) || a.StartsWith("--sysroot:", StringComparison.Ordinal):
                {
                    var sysroot = a["--sysroot=".Length..];
                    if (string.IsNullOrWhiteSpace(sysroot)) throw new ArgumentException("missing value for '--sysroot'");
                    o.Sysroot = sysroot;
                    break;
                }
                case "--cpu": o.Cpu = Next(); break;
                case "--features": o.Features = Next(); break;
                case "-D": o.Defines.Add(Next()); break;
                case "-r" or "--reference": o.References.Add(Path.GetFullPath(Next())); break;
                // NativeAOT's ILC spells these --directpinvoke:<name>; both forms work.
                case "--directpinvoke": o.DirectPInvokes.Add(Next()); break;
                case var _ when a.StartsWith("--directpinvoke:", StringComparison.Ordinal): o.DirectPInvokes.Add(a["--directpinvoke:".Length..]); break;
                case "--directpinvokelist": o.DirectPInvokeLists.Add(Path.GetFullPath(Next())); break;
                case var _ when a.StartsWith("--directpinvokelist:", StringComparison.Ordinal): o.DirectPInvokeLists.Add(Path.GetFullPath(a["--directpinvokelist:".Length..])); break;
                // NativeAOT's ILC options for hosting (docs/04-runtime.md, "Native hosting"), in its spelling (and with a space).
                case "--nativelib": o.NativeLib = NativeLibKind.Shared; break;
                case "--splitinit": o.SplitInit = true; break;
                case "--exportsfile": o.ExportsFile = Path.GetFullPath(Next()); break;
                case var _ when a.StartsWith("--exportsfile:", StringComparison.Ordinal): o.ExportsFile = Path.GetFullPath(a["--exportsfile:".Length..]); break;
                case "--order": o.OrderFile = Path.GetFullPath(Next()); break;
                case var _ when a.StartsWith("--order:", StringComparison.Ordinal): o.OrderFile = Path.GetFullPath(a["--order:".Length..]); break;
                case "--pgo-gen": o.PgoGenerate = true; break;
                case var _ when a.StartsWith("--pgo-gen=", StringComparison.Ordinal) || a.StartsWith("--pgo-gen:", StringComparison.Ordinal):
                {
                    var pgoOut = a["--pgo-gen=".Length..];
                    if (string.IsNullOrWhiteSpace(pgoOut)) throw new ArgumentException("missing value for '--pgo-gen'");
                    o.PgoGenerate = true;
                    o.PgoGenOutputPath = Pgo.NormalizeGenOutputPath(pgoOut);
                    break;
                }
                case "--pgo-use": o.PgoUseProfile = Path.GetFullPath(Next()); break;
                case var _ when a.StartsWith("--pgo-use=", StringComparison.Ordinal) || a.StartsWith("--pgo-use:", StringComparison.Ordinal):
                {
                    var pgoUse = a["--pgo-use=".Length..];
                    if (string.IsNullOrWhiteSpace(pgoUse)) throw new ArgumentException("missing value for '--pgo-use'");
                    o.PgoUseProfile = Path.GetFullPath(pgoUse);
                    break;
                }
                case "--sample-profile": o.SampleProfile = Path.GetFullPath(Next()); break;
                case var _ when a.StartsWith("--sample-profile=", StringComparison.Ordinal) || a.StartsWith("--sample-profile:", StringComparison.Ordinal):
                {
                    var sampleProf = a["--sample-profile=".Length..];
                    if (string.IsNullOrWhiteSpace(sampleProf)) throw new ArgumentException("missing value for '--sample-profile'");
                    o.SampleProfile = Path.GetFullPath(sampleProf);
                    break;
                }
                case "--bolt": o.BoltProfile = Path.GetFullPath(Next()); break;
                case var _ when a.StartsWith("--bolt=", StringComparison.Ordinal) || a.StartsWith("--bolt:", StringComparison.Ordinal):
                {
                    var boltProf = a["--bolt=".Length..];
                    if (string.IsNullOrWhiteSpace(boltProf)) throw new ArgumentException("missing value for '--bolt'");
                    o.BoltProfile = Path.GetFullPath(boltProf);
                    break;
                }
                case "--descriptor": o.Descriptors.Add(Path.GetFullPath(Next())); break;
                case var _ when a.StartsWith("--descriptor:", StringComparison.Ordinal): o.Descriptors.Add(Path.GetFullPath(a["--descriptor:".Length..])); break;
                case "--substitution": o.Substitutions.Add(Path.GetFullPath(Next())); break;
                case "--rdxml": o.RdXmlFiles.Add(Path.GetFullPath(Next())); break;
                case var _ when a.StartsWith("--rdxml:", StringComparison.Ordinal): o.RdXmlFiles.Add(Path.GetFullPath(a["--rdxml:".Length..])); break;
                case var _ when a.StartsWith("--substitution:", StringComparison.Ordinal): o.Substitutions.Add(Path.GetFullPath(a["--substitution:".Length..])); break;
                case "--export-unmanaged-entrypoints": o.ExportUnmanagedEntryPoints = true; break;
                case "--generateunmanagedentrypoints": o.UnmanagedEntryPointAssemblies.Add(Next()); break;
                case var _ when a.StartsWith("--generateunmanagedentrypoints:", StringComparison.Ordinal):
                    o.UnmanagedEntryPointAssemblies.Add(a["--generateunmanagedentrypoints:".Length..]);
                    break;
                case "--native-library": o.NativeLibraries.Add(Path.GetFullPath(Next())); break;
                case "--native-system-library": o.NativeSystemLibraries.Add(Next()); break;
                case "--linker-arg": o.LinkerArgs.Add(Next()); break;
                case "--framework-native-path": o.FrameworkNativePath = Path.GetFullPath(Next()); break;
                case "--openssl-path":
                {
                    var openSsl = Next();
                    if (string.IsNullOrWhiteSpace(openSsl)) throw new ArgumentException("missing value for '--openssl-path'");
                    o.OpenSslPath = Path.GetFullPath(openSsl);
                    break;
                }
                case var _ when a.StartsWith("--openssl-path=", StringComparison.Ordinal):
                {
                    var openSsl = a["--openssl-path=".Length..];
                    if (string.IsNullOrWhiteSpace(openSsl)) throw new ArgumentException("missing value for '--openssl-path'");
                    o.OpenSslPath = Path.GetFullPath(openSsl);
                    break;
                }
                case var _ when a.StartsWith("--openssl-path:", StringComparison.Ordinal):
                {
                    var openSsl = a["--openssl-path:".Length..];
                    if (string.IsNullOrWhiteSpace(openSsl)) throw new ArgumentException("missing value for '--openssl-path'");
                    o.OpenSslPath = Path.GetFullPath(openSsl);
                    break;
                }
                case "--framework-il":
                    foreach (var name in Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        if (name.Equals("none", StringComparison.OrdinalIgnoreCase)) o.FrameworkIlAutomatic = false;
                        else o.FrameworkIl.Add(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);
                    break;
                case "--il-first":
                    o.IlFirst.AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--framework":
                    o.SharedFrameworks.Add(Next());
                    break;
                case var _ when a.StartsWith("-r:", StringComparison.Ordinal) || a.StartsWith("/r:", StringComparison.Ordinal):
                    o.References.Add(Path.GetFullPath(a[3..]));
                    break;
                case "--corelib":
                    o.CoreLibIl = Next() switch
                    {
                        "il" => true,
                        "source" => false,
                        var other => throw new ArgumentException($"--corelib: expected 'il' or 'source', got '{other}'"),
                    };
                    break;
                case "--no-implicit-usings": o.ImplicitUsings = false; break;
                case "--no-runtime-lto": o.RuntimeLto = false; break;
                case "--no-stack-allocation": o.StackAllocation = false; break;
                case "--gc-nursery": o.GcNursery = true; break;
                case "--gc-concurrent": o.GcConcurrent = true; break;
                case "--stack-traces": o.StackTraces = true; break;
                case "--allow-unsupported": o.AllowUnsupported = true; break;
                case "--shared-generics": o.SharedGenerics = true; break;
                case "--no-shared-generics": o.SharedGenerics = false; break;
                case "--hardening": o.Hardening = Driver.Hardening.Parse(Next()); break;
                case "--sanitize": o.Sanitize = ValidateSanitize(Next()); break;
                case var _ when a.StartsWith("--sanitize="): o.Sanitize = ValidateSanitize(a["--sanitize=".Length..]); break;
                case var _ when a.StartsWith("--hardening="): o.Hardening = Driver.Hardening.Parse(a["--hardening=".Length..]); break;
                case "--cc": o.CC = Next(); break;
                case "--no-cache":
                    o.NoCache = true;
                    o.CacheDir = null;
                    break;
                case "--cache-dir":
                {
                    var dir = Next();
                    if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("missing value for '--cache-dir'");
                    o.NoCache = false;
                    o.CacheDir = Path.GetFullPath(dir);
                    break;
                }
                case var _ when a.StartsWith("--cache-dir=", StringComparison.Ordinal):
                {
                    var dir = a["--cache-dir=".Length..];
                    if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("missing value for '--cache-dir'");
                    o.NoCache = false;
                    o.CacheDir = Path.GetFullPath(dir);
                    break;
                }
                case "--dump-cfg": o.DumpCfg = true; break;
                case "--dump-il": o.DumpIl = true; break;
                case "--il-survey": o.IlSurvey = true; break;
                case var _ when a.StartsWith("--il-survey=", StringComparison.Ordinal):
                    o.IlSurvey = true;
                    foreach (var name in a["--il-survey=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        o.IlSurveyAssemblies.Add(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);
                    break;
                case "--il-survey-shard":
                {
                    var shard = Next().Split('/');
                    if (shard.Length != 2 || !int.TryParse(shard[0], out var index) || !int.TryParse(shard[1], out var count) || count < 1 || index < 0 || index >= count)
                        throw new ArgumentException($"'{a}' expects <index>/<count> with 0 <= index < count");
                    o.IlSurveyShard = (index, count);
                    break;
                }
                case "-g" or "--debug": o.Debug = true; break;
                case "-g0": o.Debug = false; break;
                case "-W": o.ShowWarnings = true; break;
                case "-j" or "--jobs":
                    Parallelism.Threads = int.TryParse(Next(), out var jobs) && jobs > 0 ? jobs : throw new ArgumentException($"'{a}' expects a positive number of threads");
                    break;
                case var _ when a.StartsWith("-j", StringComparison.Ordinal) && int.TryParse(a[2..], out var inlineJobs) && inlineJobs > 0:
                    Parallelism.Threads = inlineJobs;
                    break;
                case "-v" or "--verbose": o.Verbose = true; break;
                case var _ when a.StartsWith('-'): throw new ArgumentException($"unknown option '{a}'");
                default: o.Inputs.Add(a); break;
            }
        }

        // A program built by csc: its main assembly, compiled from IL like a -r assembly.
        var assemblies = o.Inputs.Where(IsAssemblyInput).ToList();
        if (assemblies.Count > 0)
        {
            if (assemblies.Count > 1 || o.Inputs.Count > 1)
                throw new ArgumentException("pass either one program assembly (.dll/.exe) or a list of .cs files, not both (other assemblies are -r references)");
            o.MainAssembly = Path.GetFullPath(assemblies[0]);
            return o;
        }

        // Drop-in mode: a .csproj, a directory, or nothing (the project in the current directory).
        var projects = o.Inputs.Where(i => i.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || Directory.Exists(i)).ToList();
        if (projects.Count > 1 || (projects.Count == 1 && o.Inputs.Count > 1))
            throw new ArgumentException("pass either one project (or directory) or a list of .cs files, not both");
        if (projects.Count == 1)
        {
            var target = projects[0];
            o.Project = Directory.Exists(target)
                ? ProjectLoader.FindProject(target) ?? throw new ArgumentException($"no .csproj found in '{target}'")
                : target;
            o.Inputs.Clear();
        }
        else if (o.Inputs.Count == 0)
        {
            o.Project = ProjectLoader.FindProject(Directory.GetCurrentDirectory())
                ?? throw new ArgumentException("no input files (and no .csproj in the current directory)");
        }
        return o;
    }

    private static bool IsAssemblyInput(string input) =>
        (input.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || input.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) && !Directory.Exists(input);

    public string OutputPath
    {
        get
        {
            var name = DefaultOutputName ?? Path.GetFileNameWithoutExtension(Inputs.Count > 0 ? Inputs[0] : Project ?? "program");
            var file = Emit == EmitKind.Exe && NativeLib != NativeLibKind.None ? NativeLibFile(name) : name + Extension; // not ChangeExtension: "My.App" must stay "My.App"
            if (Output is null)
                // Projects build into <projectdir>/bin/csharpc/<AssemblyName> by default.
                return Project is not null ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Project))!, "bin", "csharpc", file) : file;
            if (Output.EndsWith('/') || Output.EndsWith(Path.DirectorySeparatorChar) || Directory.Exists(Output))
                return Path.Combine(Output, file);
            return Output;
        }
    }

    private bool TargetsWindows => Target is { } t ? Csharpc.Llvm.TargetMachine.IsWindowsTriple(t) : OperatingSystem.IsWindows();
    private bool TargetsDarwin => Target is { } t ? Csharpc.Llvm.TargetMachine.IsDarwinTriple(t) : OperatingSystem.IsMacOS();
    private bool TargetsWasm => Target is { } t && Csharpc.Llvm.TargetMachine.IsWasmTriple(t);

    /// <summary>A NativeLib's file name, as NativeAOT's targets choose it: lib&lt;name&gt;.so / .dylib / .a, &lt;name&gt;.dll / .lib on Windows, &lt;name&gt;.wasm on WebAssembly.</summary>
    private string NativeLibFile(string name) => NativeLib == NativeLibKind.Static
        ? (TargetsWindows ? name + ".lib" : "lib" + name + ".a")
        : TargetsWasm ? name + ".wasm"
        : TargetsWindows ? name + ".dll" : "lib" + name + (TargetsDarwin ? ".dylib" : ".so");

    private string? Extension => Emit switch
    {
        EmitKind.Exe when Target is { } t && Csharpc.Llvm.TargetMachine.IsWasmTriple(t) => ".wasm",
        EmitKind.Exe => (Target is { } t ? Csharpc.Llvm.TargetMachine.IsWindowsTriple(t) : OperatingSystem.IsWindows()) ? ".exe" : null,
        EmitKind.Obj => ".o",
        EmitKind.Asm => ".s",
        EmitKind.LlvmIr => ".ll",
        EmitKind.LlvmBc => ".bc",
        _ => null,
    };
}
