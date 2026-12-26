// Small runtime-environment members ASP.NET Core and Microsoft.Extensions reach: the debugger (never
// attached to a csharpc process), RuntimeInformation's OS checks, Assembly.IsCollectible, the
// ReflectionTypeLoadException shape, and GC.GetGCMemoryInfo.
#nullable disable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.InteropServices.OSPlatform")]
    public readonly struct OSPlatformImpl : IEquatable<OSPlatform>
    {
        private readonly string _osPlatform;

        private OSPlatformImpl(string osPlatform)
        {
            ArgumentException.ThrowIfNullOrEmpty(osPlatform);
            _osPlatform = osPlatform;
        }

        public static OSPlatform FreeBSD => Create("FREEBSD");
        public static OSPlatform Linux => Create("LINUX");
        public static OSPlatform OSX => Create("OSX");
        public static OSPlatform Windows => Create("WINDOWS");

        public static OSPlatform Create(string osPlatform) => (OSPlatform)(object)new OSPlatformImpl(osPlatform);

        internal string Name => _osPlatform;

        public bool Equals(OSPlatform other) => Equals((OSPlatformImpl)(object)other);
        internal bool Equals(OSPlatformImpl other) => string.Equals(_osPlatform, other._osPlatform, StringComparison.OrdinalIgnoreCase);
        public override bool Equals(object obj) => obj is OSPlatform other && Equals(other);
        public override int GetHashCode() => _osPlatform == null ? 0 : _osPlatform.GetHashCode(StringComparison.OrdinalIgnoreCase);
        public override string ToString() => _osPlatform ?? string.Empty;
        public static bool operator ==(OSPlatformImpl left, OSPlatformImpl right) => left.Equals(right);
        public static bool operator !=(OSPlatformImpl left, OSPlatformImpl right) => !left.Equals(right);
    }

    [ShadowMembers("System.Runtime.InteropServices.RuntimeInformation")]
    internal static class RuntimeInformationMembers
    {
        /// <summary>RuntimeInformation.IsOSPlatform: OperatingSystem.IsOSPlatform's answer (macOS also answers to "OSX").</summary>
        public static bool IsOSPlatform(OSPlatform osPlatform) => OperatingSystem.IsOSPlatform(((OSPlatformImpl)(object)osPlatform).Name ?? "");
    }

    /// <summary>
    /// GC.GetGCMemoryInfo: csharpc's collector (src/runtime/gc.c) is a different GC, so the figures are its
    /// own (heap size from GC.GetTotalMemory), as they are runtime-specific under .NET too; per-generation
    /// and pause details have no counterpart and throw NotSupportedException.
    /// </summary>
    [Shadows("System.GCMemoryInfo")]
    public readonly struct GCMemoryInfoImpl
    {
        private readonly long _heapSize;
        internal GCMemoryInfoImpl(long heapSize) { _heapSize = heapSize; }
        public long HighMemoryLoadThresholdBytes => 0;
        public long MemoryLoadBytes => 0;
        public long TotalAvailableMemoryBytes => 0;
        public long HeapSizeBytes => _heapSize;
        public long FragmentedBytes => 0;
        public long Index => 0;
        public int Generation => 0;
        public bool Compacted => false;
        public bool Concurrent => false;
        public long TotalCommittedBytes => _heapSize;
        public long PromotedBytes => 0;
        public long PinnedObjectsCount => 0;
        public long FinalizationPendingCount => 0;
        public double PauseTimePercentage => 0;

        // csharpc's collector has no generations: the five entries .NET reports, empty.
        private static GCGenerationInfo[] s_generations;
        public ReadOnlySpan<GCGenerationInfo> GenerationInfo => s_generations ??= new GCGenerationInfo[5];
    }

    [Shadows("System.GCGenerationInfo")]
    public readonly struct GCGenerationInfoImpl
    {
        public long SizeBeforeBytes => 0;
        public long FragmentationBeforeBytes => 0;
        public long SizeAfterBytes => 0;
        public long FragmentationAfterBytes => 0;
    }

    [ShadowMembers("System.Runtime.InteropServices.RuntimeInformation")]
    internal static class RuntimeInformationDescription
    {
        /// <summary>The target's architecture (x86-64, arm64 or wasm32), fixed at compile time as NativeAOT's is.</summary>
        public static Architecture ProcessArchitecture => (Architecture)CoreIntrinsics.TargetArchitecture();

        private static string s_osDescription;

        /// <summary>
        /// As RuntimeInformation.{Windows,OSX,Unix}.cs compute it: "Microsoft Windows 10.0.22631" (and the
        /// service pack); "macOS 15.1.0"; on Linux /etc/os-release's PRETTY_NAME (else NAME[ VERSION]), else
        /// uname's "sysname release version".
        /// </summary>
        public static string OSDescription
        {
            get
            {
                if (s_osDescription != null) return s_osDescription;
#if CSHARPC_TARGET_WINDOWS
                var (major, minor, build, _, csd) = OSVersionMembers.WindowsVersion();
                return s_osDescription = "Microsoft Windows " + major + "." + minor + "." + build + (csd.Length > 0 ? " " + csd : "");
#elif CSHARPC_TARGET_MACOS
                return s_osDescription = MacProductVersion();
#elif CSHARPC_TARGET_WASI
                return s_osDescription = "WASI";
#else
                return s_osDescription = PrettyName("/etc/os-release")
                    ?? OSVersionMembers.UnameField(0) + " " + OSVersionMembers.UnameField(2) + " " + OSVersionMembers.UnameField(3);
#endif
            }
        }

#if CSHARPC_TARGET_MACOS
        /// <summary>"macOS " + NSProcessInfo's major.minor.patch (kern.osproductversion).</summary>
        private static string MacProductVersion() =>
            OperatingSystemImpl.TryGetMacProductVersion(out int major, out int minor, out int patch)
                ? "macOS " + major + "." + minor + "." + patch
                : "macOS";
#endif

#if !CSHARPC_TARGET_WINDOWS && !CSHARPC_TARGET_MACOS && !CSHARPC_TARGET_WASI
        private static string PrettyName(string path)
        {
            if (!System.IO.File.Exists(path)) return null;
            string[] lines;
            try { lines = System.IO.File.ReadAllLines(path); }
            catch { return null; }
            string name = null, version = null;
            foreach (string line in lines)
            {
                if (Field(line, "PRETTY_NAME=") is { Length: > 0 } pretty) return pretty;
                if (Field(line, "NAME=") is { } n) name = n;
                else if (Field(line, "VERSION=") is { } v) version = v;
            }
            if (!string.IsNullOrEmpty(name)) return string.IsNullOrEmpty(version) ? name : name + " " + version;
            return null;
        }

        private static string Field(string line, string prefix)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;
            string value = line.Substring(prefix.Length);
            // Enclosing quotes are removed.
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[0] == value[value.Length - 1])
                value = value.Substring(1, value.Length - 2);
            return value;
        }
#endif
        public static Architecture OSArchitecture => (Architecture)CoreIntrinsics.TargetArchitecture();

        /// <summary>".NET 11.0.0-rc.2.26504.105": the framework the program was compiled against.</summary>
        public static string FrameworkDescription => ".NET " + CoreIntrinsics.FrameworkVersion();

        // What the host (or NativeAOT's compiled-in configuration) passes as RUNTIME_IDENTIFIER.
#if CSHARPC_TARGET_WASM32
        private const string Arch = "wasm";
#elif CSHARPC_TARGET_ARM64
        private const string Arch = "arm64";
#else
        private const string Arch = "x64";
#endif
#if CSHARPC_TARGET_WINDOWS
        public static string RuntimeIdentifier => "win-" + Arch;
#elif CSHARPC_TARGET_MACOS
        public static string RuntimeIdentifier => "osx-" + Arch;
#elif CSHARPC_TARGET_WASI
        public static string RuntimeIdentifier => "wasi-wasm";
#elif CSHARPC_TARGET_ANDROID
        public static string RuntimeIdentifier => "android-" + Arch;
#else
        public static string RuntimeIdentifier => "linux-" + Arch;
#endif
    }

    [ShadowMembers("System.Environment")]
    internal static class EnvironmentVersionMembers
    {
        /// <summary>Environment.IsSingleProcessor (internal upstream; ReaderWriterLockSlim and the spin waits read it).</summary>
        public static bool IsSingleProcessor => Environment.ProcessorCount == 1;

        /// <summary>Environment.HasShutdownStarted: always false in .NET Core (finalizers don't run on shutdown); SocketAsyncEventArgs' finalizer asks it.</summary>
        public static bool HasShutdownStarted => false;

        private static Version s_version;

        /// <summary>The runtime's major.minor.build ("11.0.0" for 11.0.0-rc.2.*), as .NET reports Environment.Version.</summary>
        public static Version Version
        {
            get
            {
                if (s_version != null) return s_version;
                string version = CoreIntrinsics.FrameworkVersion();
                int dash = version.IndexOf('-');
                string[] parts = (dash < 0 ? version : version.Substring(0, dash)).Split('.');
                return s_version = new Version(int.Parse(parts[0]), parts.Length > 1 ? int.Parse(parts[1]) : 0, parts.Length > 2 ? int.Parse(parts[2]) : 0);
            }
        }

        public static string StackTrace
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get
            {
                int count = StackFrameImpl.CaptureStack(0, 1, 0, 0, out nint raw);
                if (count < 0) throw new NotSupportedException("Environment.StackTrace is not supported by csharpc yet on this platform.");
                return StackTraceImpl.FormatEnvironmentStackTrace(raw, count);
            }
        }
    }

    /// <summary>
    /// Runtime counters RuntimeMetrics (System.Diagnostics.DiagnosticSource) reports. csharpc has no JIT
    /// (zero, as under NativeAOT), one generation (GC.MaxGeneration still reports .NET's 2), and doesn't count
    /// lock contention yet (zero).
    /// </summary>
    [ShadowMembers("System.Runtime.JitInfo")]
    internal static class JitInfoMembers
    {
        public static long GetCompiledILBytes(bool currentThread = false) => 0;
        public static long GetCompiledMethodCount(bool currentThread = false) => 0;
        public static TimeSpan GetCompilationTime(bool currentThread = false) => TimeSpan.Zero;
    }

    [ShadowMembers("System.Threading.Monitor")]
    internal static class MonitorCounters
    {
        public static long LockContentionCount => 0;
    }

    [ShadowMembers("System.Threading.ThreadPool")]
    internal static class ThreadPoolCounters
    {
        [DllImport("__Internal", EntryPoint = "csrt_pool_thread_count")] private static extern int PoolThreads();
        [DllImport("__Internal", EntryPoint = "csrt_pool_pending_count")] private static extern long PoolPending();
        [DllImport("__Internal", EntryPoint = "csrt_pool_completed_count")] private static extern long PoolCompleted();

        public static int ThreadCount => PoolThreads();
        public static long PendingWorkItemCount => PoolPending();
        public static long CompletedWorkItemCount => PoolCompleted();

        // An I/O completion of the Windows CoreLib's overlapped file I/O (ThreadPoolBoundHandle.OnNativeIOCompleted) runs as one csharpc
        // thread-pool work item (corelib/UpstreamThreadPoolIo.cs), which the pool's completed count already includes.
        public static void IncrementCompletedWorkItemCount() { }
    }

    [ShadowMembers("System.Environment")]
    internal static unsafe class WorkingSetMembers
    {
#if CSHARPC_TARGET_MACOS
        [DllImport("libc")] private static extern int proc_pidinfo(int pid, int flavor, ulong arg, void* buffer, int size);
        private const int PROC_PIDTASKINFO = 4, ProcTaskInfoSize = 96; // struct proc_taskinfo; pti_resident_size at 8
#elif CSHARPC_TARGET_WINDOWS
        [DllImport("kernel32")] private static extern int K32GetProcessMemoryInfo(nint process, void* counters, int size);
        private const int ProcessMemoryCountersSize = 72; // PROCESS_MEMORY_COUNTERS (64-bit); WorkingSetSize at 16
#elif CSHARPC_TARGET_WASI
        [DllImport("__Internal", EntryPoint = "csrt_wasi_memory_bytes")] private static extern long WasmMemoryBytes();
#endif

        /// <summary>The resident set: /proc/self/statm (Linux), proc_pidinfo (macOS), GetProcessMemoryInfo (Windows), as .NET reads it.</summary>
        public static long WorkingSet
        {
            get
            {
#if CSHARPC_TARGET_LINUX
                try
                {
                    ReadOnlySpan<char> text = System.IO.File.ReadAllText("/proc/self/statm").AsSpan();
                    int first = text.IndexOf(' ');
                    if (first < 0) return 0;
                    ReadOnlySpan<char> rest = text.Slice(first + 1);
                    int second = rest.IndexOf(' ');
                    ReadOnlySpan<char> rss = second < 0 ? rest : rest.Slice(0, second);
                    return long.Parse(rss) * Environment.SystemPageSize;
                }
                catch (Exception) { return 0; }
#elif CSHARPC_TARGET_MACOS
                byte* info = stackalloc byte[ProcTaskInfoSize];
                return proc_pidinfo(Posix.getpid(), PROC_PIDTASKINFO, 0, info, ProcTaskInfoSize) == ProcTaskInfoSize ? (long)*(ulong*)(info + 8) : 0;
#elif CSHARPC_TARGET_WINDOWS
                byte* counters = stackalloc byte[ProcessMemoryCountersSize];
                *(int*)counters = ProcessMemoryCountersSize;
                return K32GetProcessMemoryInfo(-1, counters, ProcessMemoryCountersSize) != 0 ? (long)*(ulong*)(counters + 16) : 0;
#elif CSHARPC_TARGET_WASI
                return WasmMemoryBytes(); // the linear memory: all of it is resident
#else
                throw new NotSupportedException("Environment.WorkingSet on this platform is not supported by csharpc yet.");
#endif
            }
        }
    }

    [Shadows("System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs")]
    public class FirstChanceExceptionEventArgsImpl : EventArgs
    {
        public FirstChanceExceptionEventArgsImpl(Exception exception) { Exception = exception; }
        public Exception Exception { get; }
    }

    [Shadows("System.Environment+ProcessCpuUsage")]
    public readonly struct ProcessCpuUsageImpl
    {
        internal ProcessCpuUsageImpl(TimeSpan user, TimeSpan privileged)
        {
            UserTime = user;
            PrivilegedTime = privileged;
        }
        public TimeSpan UserTime { get; }
        public TimeSpan PrivilegedTime { get; }
        public TimeSpan TotalTime => UserTime + PrivilegedTime;
    }

    [ShadowMembers("System.Environment")]
    internal static unsafe class CpuUsageMembers
    {
#if CSHARPC_TARGET_WINDOWS
        [DllImport("kernel32")] private static extern int GetProcessTimes(nint process, long* creation, long* exit, long* kernel, long* user);
#elif CSHARPC_TARGET_WASI
        [DllImport("__Internal", EntryPoint = "csrt_wasi_cpu_ticks")] private static extern long WasiCpuTicks();
#endif

        /// <summary>getrusage(RUSAGE_SELF): ru_utime and ru_stime (struct timeval each).</summary>
        public static Environment.ProcessCpuUsage CpuUsage
        {
            get
            {
#if CSHARPC_TARGET_WINDOWS
                // GetProcessTimes: FILETIMEs in 100-ns units, as TimeSpan ticks.
                long creation, exit, kernel, user;
                if (GetProcessTimes(-1, &creation, &exit, &kernel, &user) == 0) return default;
                return (Environment.ProcessCpuUsage)(object)new ProcessCpuUsageImpl(new TimeSpan(user), new TimeSpan(kernel));
#elif CSHARPC_TARGET_WASI
                // WASI's process CPU clock doesn't split user from kernel time: all of it is user time.
                return (Environment.ProcessCpuUsage)(object)new ProcessCpuUsageImpl(new TimeSpan(WasiCpuTicks()), TimeSpan.Zero);
#else
                long* usage = stackalloc long[18];
                if (SystemNative.getrusage(0, (byte*)usage) != 0) return default;
#if CSHARPC_TARGET_MACOS
                // Darwin struct timeval is { int64_t tv_sec; int32_t tv_usec; /* 4B padding */ }.
                var user = new TimeSpan(usage[0] * TimeSpan.TicksPerSecond + *(int*)(usage + 1) * 10L);
                var system = new TimeSpan(usage[2] * TimeSpan.TicksPerSecond + *(int*)(usage + 3) * 10L);
#else
                var user = new TimeSpan(usage[0] * TimeSpan.TicksPerSecond + usage[1] * 10);
                var system = new TimeSpan(usage[2] * TimeSpan.TicksPerSecond + usage[3] * 10);
#endif
                return (Environment.ProcessCpuUsage)(object)new ProcessCpuUsageImpl(user, system);
#endif
            }
        }
    }

    /// <summary>The arguments of AppDomain.AssemblyResolve (never raised: nothing is loaded at run time).</summary>
    [Shadows("System.ResolveEventArgs")]
    public class ResolveEventArgsImpl : EventArgs
    {
        public ResolveEventArgsImpl(string name) { Name = name; }
        public ResolveEventArgsImpl(string name, Assembly requestingAssembly) { Name = name; RequestingAssembly = requestingAssembly; }
        public string Name { get; }
        public Assembly RequestingAssembly { get; }
    }

    [Shadows("System.AppDomain")]
    public sealed class AppDomainImpl
    {
        private static AppDomainImpl s_current;
        private AppDomainImpl() { }

        public static AppDomainImpl CurrentDomain => s_current ??= new AppDomainImpl();

        public string FriendlyName => System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        public string BaseDirectory => AppContext.BaseDirectory;
        public int Id => 1;
        public bool IsDefaultAppDomain() => true;
        public object GetData(string name) => AppContext.GetData(name);

        private System.Security.Principal.PrincipalPolicy _principalPolicy = System.Security.Principal.PrincipalPolicy.NoPrincipal;

        public void SetPrincipalPolicy(System.Security.Principal.PrincipalPolicy policy) => _principalPolicy = policy;

        internal System.Security.Principal.IPrincipal GetThreadPrincipal() => _principalPolicy switch
        {
            System.Security.Principal.PrincipalPolicy.UnauthenticatedPrincipal =>
                new System.Security.Principal.GenericPrincipal(new System.Security.Principal.GenericIdentity("", ""), new string[] { "" }),
            _ => null,
        };

        private static readonly object s_firstChanceLock = new object();
        private static EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> s_firstChance;
        private static bool s_firstChanceRegistered;

        [DllImport("__Internal", EntryPoint = "csrt_first_chance_exception_register")]
        private static extern void FirstChanceExceptionRegister();

        public event EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> FirstChanceException
        {
            add
            {
                lock (s_firstChanceLock)
                {
                    s_firstChance = (EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs>)Delegate.Combine(s_firstChance, value);
                    if (!s_firstChanceRegistered) { s_firstChanceRegistered = true; FirstChanceExceptionRegister(); }
                }
            }
            remove
            {
                lock (s_firstChanceLock)
                    s_firstChance = (EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs>)Delegate.Remove(s_firstChance, value);
            }
        }

        [RuntimeExport("csrt_first_chance_exception_raise", "csrt_first_chance_exception_register")]
        internal static void RaiseFirstChanceException(object exception)
        {
            EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> handlers;
            lock (s_firstChanceLock) handlers = s_firstChance;
            if (handlers == null) return;
            var args = new System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs((Exception)exception);
            // Exceptions escaping a FirstChanceException handler are ignored and must not skip later subscribers.
            foreach (Delegate del in handlers.GetInvocationList())
            {
                try { ((EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs>)del)(CurrentDomain, args); }
                catch (Exception) { }
            }
        }

        // Assemblies are compiled in, so nothing is ever resolved at run time (as under NativeAOT): the handlers are kept and
        // never raised, and Load finds only what Assembly.Load does.
        public event ResolveEventHandler AssemblyResolve { add { } remove { } }

        // .NET Core has one app domain that is never unloaded: DomainUnload can be subscribed to and is never raised.
        public event EventHandler DomainUnload { add { } remove { } }

        // ProcessExit is raised when Main has returned and the foreground threads are done, or from Environment.Exit, before
        // the output is flushed (runtime/csrt.c); not after a crash. The first handler registers the raiser with the runtime.
        private static readonly object s_processExitLock = new object();
        private static EventHandler s_processExit;
        private static bool s_processExitRegistered;

        public event EventHandler ProcessExit
        {
            add
            {
                lock (s_processExitLock)
                {
                    s_processExit = (EventHandler)Delegate.Combine(s_processExit, value);
                    if (!s_processExitRegistered) { s_processExitRegistered = true; CoreIntrinsics.csrt_process_exit_register(); }
                }
            }
            remove
            {
                lock (s_processExitLock) s_processExit = (EventHandler)Delegate.Remove(s_processExit, value);
            }
        }

        [RuntimeExport("csrt_process_exit_raise", "csrt_process_exit_register")]
        internal static void RaiseProcessExit()
        {
            EventHandler handlers;
            lock (s_processExitLock) handlers = s_processExit;
            if (handlers == null) return;
            try { handlers(CurrentDomain, EventArgs.Empty); }
            catch (Exception e) { CoreIntrinsics.UnhandledException(e); }
        }

        // UnhandledException (#97) is raised once, with a null sender and IsTerminating true, when an exception reaches the top of a thread with no
        // handler, before the runtime prints it and terminates the process (runtime/eh.c); the first handler registers the raiser.
        private static readonly object s_unhandledLock = new object();
        private static UnhandledExceptionEventHandler s_unhandled;
        private static bool s_unhandledRegistered;

        public event UnhandledExceptionEventHandler UnhandledException
        {
            add
            {
                lock (s_unhandledLock)
                {
                    s_unhandled = (UnhandledExceptionEventHandler)Delegate.Combine(s_unhandled, value);
                    if (!s_unhandledRegistered) { s_unhandledRegistered = true; CoreIntrinsics.csrt_unhandled_exception_register(); }
                }
            }
            remove
            {
                lock (s_unhandledLock) s_unhandled = (UnhandledExceptionEventHandler)Delegate.Remove(s_unhandled, value);
            }
        }

        [RuntimeExport("csrt_unhandled_exception_raise", "csrt_unhandled_exception_register")]
        internal static void RaiseUnhandledException(object exception)
        {
            UnhandledExceptionEventHandler handlers;
            lock (s_unhandledLock) handlers = s_unhandled;
            if (handlers == null) return;
            // An exception a handler throws is not reported again: the process is terminating with the first one.
            // .NET Core raises it with a null sender (AppContext.OnUnhandledException) and isolates each handler.
            var args = new UnhandledExceptionEventArgs(exception, true);
            foreach (var d in handlers.GetInvocationList())
            {
                try { ((UnhandledExceptionEventHandler)d)(null, args); }
                catch (Exception) { }
            }
        }

        // The one app domain is never unloaded.
        public bool IsFinalizingForUnload() => false;

        public Assembly Load(AssemblyName assemblyRef) => Assembly.Load(assemblyRef);
        public Assembly Load(string assemblyString) => Assembly.Load(assemblyString);

        /// <summary>
        /// The loaded assemblies of a closed world: every assembly compiled in is loaded from the start, as NativeAOT's binder lists the ones
        /// with metadata. CoreLib first, then the program's own and its IL assemblies (Assembly.Load's set); which assemblies a runtime lists,
        /// and in what order, is its own (the JIT lists them as they load, NativeAOT adds its System.Private.* parts). RuntimeMetrics'
        /// dotnet.assembly.count gauge reads its length (#455), as System.Runtime's assembly-count counter reads Assembly.GetAssemblyCount.
        /// </summary>
        public Assembly[] GetAssemblies() => AssemblyImpl.LoadedAssemblies();
    }

    /// <summary>
    /// System.Runtime.ExceptionServices.ExceptionHandling (.NET 9+): global unhandled exception hook
    /// and AppDomain.UnhandledException raiser used by Microsoft.Android.Runtime.UncaughtExceptionMarshaler.
    /// </summary>
    [ShadowMembers("System.Runtime.ExceptionServices.ExceptionHandling")]
    internal static class ExceptionHandlingMembers
    {
        private static Func<Exception, bool> s_handler;

        public static void SetUnhandledExceptionHandler(Func<Exception, bool> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            if (Interlocked.CompareExchange(ref s_handler, handler, null) != null)
                throw new InvalidOperationException("A handler for unhandled exceptions is already set.");
        }

        public static void RaiseAppDomainUnhandledExceptionEvent(object exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            AppDomainImpl.RaiseUnhandledException(exception);
        }
    }

    /// <summary>
    /// RuntimeEnvironment.GetRuntimeDirectory: .NET's formula — the directory of CoreLib's file, or the app's base
    /// directory when that has no rooted path, which is NativeAOT's case and csharpc's (assemblies are compiled in).
    /// </summary>
    [ShadowMembers("System.Runtime.InteropServices.RuntimeEnvironment")]
    internal static class RuntimeEnvironmentMembers
    {
        public static string GetRuntimeDirectory()
        {
            string runtimeDirectory = typeof(object).Assembly.Location;
            if (!System.IO.Path.IsPathRooted(runtimeDirectory)) runtimeDirectory = AppContext.BaseDirectory;
            return System.IO.Path.GetDirectoryName(runtimeDirectory) + System.IO.Path.DirectorySeparatorChar;
        }
    }

    /// <summary>
    /// Environment.FailFast: "Process terminated." and the message on stderr, then the process ends without
    /// running finally blocks or finalizers — SIGABRT off Windows (exit status 134), as .NET's does.
    /// </summary>
    [ShadowMembers("System.Environment")]
    internal static class FailFastMembers
    {
#if CSHARPC_TARGET_WINDOWS
        private static void Terminate() => DebugImpl.ExitProcess(0x80131623); // COR_E_FAILFAST, the exit status .NET reports on Windows
#else
        private static void Terminate() => DebugImpl.abort();
#endif

        public static void FailFast(string message) => FailFast(message, null);

        public static void FailFast(string message, Exception exception)
        {
            Console.Out.Flush();
            var text = new System.Text.StringBuilder("Process terminated. ").Append(message).Append(Environment.NewLine);
            if (exception != null) text.Append(exception.ToString()).Append(Environment.NewLine);
            Console.Error.Write(text.ToString());
            Console.Error.Flush();
            Terminate();
        }
    }

    [ShadowMembers("System.GC")]
    internal static class GCMembers
    {
        public static GCMemoryInfo GetGCMemoryInfo() => (GCMemoryInfo)(object)new GCMemoryInfoImpl(GC.GetTotalMemory(false));
        public static GCMemoryInfo GetGCMemoryInfo(GCKind kind) => GetGCMemoryInfo();

        [DllImport("__Internal", EntryPoint = "csrt_gc_total_allocated")] private static extern long TotalAllocated();
        [DllImport("__Internal", EntryPoint = "csrt_gc_total_pause_ticks")] private static extern long TotalPauseTicks();

        public static long GetTotalAllocatedBytes(bool precise = false) => TotalAllocated();
        public static TimeSpan GetTotalPauseDuration() => new TimeSpan(TotalPauseTicks());
        public static int MaxGeneration => 2;

        // CoreLib-internal members the System.Runtime event counters read (RuntimeEventSource, #455; NativeAOT's GC.NativeAot.cs asks its GC
        // the same). csharpc's collector has one generation (GetGeneration answers 0): generation 0 is the whole heap and has the budget.
        [DllImport("__Internal", EntryPoint = "csrt_gc_budget")] private static extern long Budget();
        [DllImport("__Internal", EntryPoint = "csrt_gc_last_percent_time_in_gc")] private static extern int LastPercentTimeInGC();

        /// <summary>gen-0-size ... poh-size: the bytes in the generation (0 to 2, then the large and pinned object heaps).</summary>
        public static ulong GetGenerationSize(int gen) => gen == 0 ? (ulong)GC.GetTotalMemory(false) : 0;

        /// <summary>gen-0-gc-budget: what may be allocated before the next collection.</summary>
        public static long GetGenerationBudget(int generation) => generation == 0 ? Budget() : 0;

        /// <summary>time-in-gc: the last collection's pause as a percentage of the time since the one before it ended.</summary>
        public static int GetLastGCPercentTimeInGC() => LastPercentTimeInGC();

        /// <summary>csharpc's collector has one generation (see JitInfoMembers).</summary>
        public static int GetGeneration(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            return 0;
        }

        [DllImport("__Internal", EntryPoint = "csrt_gc_collect_gen")] private static extern void CollectGeneration(int generation);

        // Runs a minor collection for generation 0 when the nursery is active, and a major collection for higher generations.
        public static void Collect(int generation) => Collect(generation, GCCollectionMode.Default, true, false);
        public static void Collect(int generation, GCCollectionMode mode) => Collect(generation, mode, true, false);
        public static void Collect(int generation, GCCollectionMode mode, bool blocking) => Collect(generation, mode, blocking, false);

        public static void Collect(int generation, GCCollectionMode mode, bool blocking, bool compacting)
        {
            ThrowHelper.IfNegative(generation, "generation");
            if (mode < GCCollectionMode.Default || mode > GCCollectionMode.Aggressive) throw new ArgumentOutOfRangeException("mode", "Enum value was out of legal range.");
            if (mode == GCCollectionMode.Aggressive && (generation != MaxGeneration || !blocking || !compacting))
                throw new NotSupportedException("GC.Collect with GCCollectionMode.Aggressive and a generation below MaxGeneration, or not blocking and compacting, is not supported by csharpc yet.");
            CollectGeneration(generation);
        }

        [DllImport("__Internal", EntryPoint = "csrt_gc_collection_count")] private static extern long Collections(int generation);

        /// <summary>Gen 0 counts minor and major collections; higher gens count majors only.</summary>
        public static int CollectionCount(int generation)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(generation);
            return (int)Collections(generation);
        }

        // csharpc's collector never moves objects: every array is pinned; skip zeroing only for reference-free primitive arrays.
        public static T[] AllocateUninitializedArray<T>(int length, bool pinned = false) => CoreIntrinsics.NewPrimitiveArrayNoClear<T>(length);
        public static T[] AllocateArray<T>(int length, bool pinned = false) => new T[length];

        private static long s_memoryPressure;

        public static void AddMemoryPressure(long bytesAllocated)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesAllocated, "bytesAllocated");
            if (IntPtr.Size == 4 && bytesAllocated > int.MaxValue)
                throw new ArgumentOutOfRangeException("bytesAllocated", bytesAllocated, "Value must be less than or equal to Int32.MaxValue on 32-bit platforms.");
            System.Threading.Interlocked.Add(ref s_memoryPressure, bytesAllocated);
        }

        public static void RemoveMemoryPressure(long bytesAllocated)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesAllocated, "bytesAllocated");
            if (IntPtr.Size == 4 && bytesAllocated > int.MaxValue)
                throw new ArgumentOutOfRangeException("bytesAllocated", bytesAllocated, "Value must be less than or equal to Int32.MaxValue on 32-bit platforms.");
            while (true)
            {
                long current = System.Threading.Volatile.Read(ref s_memoryPressure);
                long next = current > bytesAllocated ? current - bytesAllocated : 0;
                if (System.Threading.Interlocked.CompareExchange(ref s_memoryPressure, next, current) == current) return;
            }
        }

        [DllImport("__Internal", EntryPoint = "csrt_gc_start_no_gc_region")] private static extern int StartNoGCRegion(long totalSize, int disallowFullBlocking);
        [DllImport("__Internal", EntryPoint = "csrt_gc_end_no_gc_region")] private static extern int EndNoGCRegionNative();
        [DllImport("__Internal", EntryPoint = "csrt_gc_no_gc_region_state")] private static extern int NoGCRegionState();

        internal static bool IsNoGCRegionActive() => NoGCRegionState() == 1;

        public static bool TryStartNoGCRegion(long totalSize) => TryStartNoGCRegion(totalSize, 0, false);
        public static bool TryStartNoGCRegion(long totalSize, long lohSize) => TryStartNoGCRegion(totalSize, lohSize, false);
        public static bool TryStartNoGCRegion(long totalSize, bool disallowFullBlockingGC) => TryStartNoGCRegion(totalSize, 0, disallowFullBlockingGC);

        public static bool TryStartNoGCRegion(long totalSize, long lohSize, bool disallowFullBlockingGC)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSize, "totalSize");
            // .NET 11's GC.TryStartNoGCRegion reports the non-negative and non-zero message for negative lohSize.
            if (lohSize < 0) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lohSize, "lohSize");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(lohSize, totalSize, "lohSize");
            int status = StartNoGCRegion(totalSize, disallowFullBlockingGC ? 1 : 0);
            if (status == -1) throw new InvalidOperationException("The NoGCRegion mode was already in progress.");
            return status == 1;
        }

        public static void EndNoGCRegion()
        {
            int status = EndNoGCRegionNative();
            if (status == 0) throw new InvalidOperationException("NoGCRegion mode must be set.");
            if (status == 2) throw new InvalidOperationException("Garbage collector could not guarantee that no GC occurred during the no GC region");
        }
    }

    /// <summary>Exception.GetExceptionCount, the System.Runtime counter exception-count (#455): the exceptions thrown so far, counted by the runtime's throw.</summary>
    [ShadowMembers("System.Exception")]
    internal static class ExceptionCountMembers
    {
        [DllImport("__Internal", EntryPoint = "csrt_exception_count")] private static extern uint Count();
        public static uint GetExceptionCount() => Count();
    }

    [Shadows("System.Reflection.ReflectionTypeLoadException")]
    public sealed class ReflectionTypeLoadExceptionImpl : SystemException
    {
        public ReflectionTypeLoadExceptionImpl(Type[] classes, Exception[] exceptions)
            : this(classes, exceptions, null) { }

        public ReflectionTypeLoadExceptionImpl(Type[] classes, Exception[] exceptions, string message)
            : base(message)
        {
            Types = classes ?? new Type[0];
            LoaderExceptions = exceptions ?? new Exception[0];
        }

        public Type[] Types { get; }
        public Exception[] LoaderExceptions { get; }

        public override string Message => CreateString(isMessage: true);
        public override string ToString() => CreateString(isMessage: false);

        private string CreateString(bool isMessage)
        {
            string baseValue = isMessage ? base.Message : base.ToString();
            Exception[] exceptions = LoaderExceptions;
            if (exceptions.Length == 0) return baseValue;
            var text = new System.Text.StringBuilder(baseValue);
            foreach (Exception e in exceptions)
                if (e != null) text.AppendLine().Append(isMessage ? e.Message : e.ToString());
            return text.ToString();
        }
    }
}
