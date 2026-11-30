#if CSHARPC_TARGET_WINDOWS || CSHARPC_TARGET_WASI
// System.Diagnostics.Process on Windows and WASI. Linux and macOS compile the framework's own System.Diagnostics.Process from IL
// over the libSystem.Native contract (corelib/IO/SystemNative.Process.cs; docs/il-first/System.Diagnostics.Process.md). Here the
// current process (GetCurrentProcess, GetProcessById of its own id: Id, ProcessName, CPU times) works; starting processes and
// looking up others are explicit NotSupportedExceptions (WASI has no processes; Windows waits for the framework's Windows IL).
// ProcessStartInfo is a property bag, as in .NET.
#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CsharpcCoreLib
{
    [Shadows("System.Diagnostics.ProcessStartInfo")]
    public sealed class ProcessStartInfoImpl
    {
        private string _fileName, _arguments, _workingDirectory;
        private Collection<string> _argumentList;

        public ProcessStartInfoImpl() { }
        public ProcessStartInfoImpl(string fileName) { _fileName = fileName; }
        public ProcessStartInfoImpl(string fileName, string arguments) { _fileName = fileName; _arguments = arguments; }
        public ProcessStartInfoImpl(string fileName, IEnumerable<string> arguments)
        {
            ArgumentNullException.ThrowIfNull(fileName);
            ArgumentNullException.ThrowIfNull(arguments);
            _fileName = fileName;
            _argumentList = new Collection<string>(new List<string>(arguments));
        }

        public string FileName { get => _fileName ?? string.Empty; set => _fileName = value; }
        public string Arguments { get => _arguments ?? string.Empty; set => _arguments = value; }
        public Collection<string> ArgumentList => _argumentList ??= new Collection<string>();
        public string WorkingDirectory { get => _workingDirectory ?? string.Empty; set => _workingDirectory = value; }
        public bool UseShellExecute { get; set; }
        public bool RedirectStandardInput { get; set; }
        public bool RedirectStandardOutput { get; set; }
        public bool RedirectStandardError { get; set; }
        public bool CreateNoWindow { get; set; }
        // Windows' shell-execute error dialog (#102): kept as set; nothing reads it on Unix, as in .NET.
        public bool ErrorDialog { get; set; }
        public IntPtr ErrorDialogParentHandle { get; set; }
        public Encoding StandardOutputEncoding { get; set; }
        public Encoding StandardErrorEncoding { get; set; }
        public Encoding StandardInputEncoding { get; set; }
        public string Verb { get; set; }
        public ProcessWindowStyle WindowStyle { get; set; }
        public Microsoft.Win32.SafeHandles.SafeFileHandle StandardInputHandle { get; set; }
        public Microsoft.Win32.SafeHandles.SafeFileHandle StandardOutputHandle { get; set; }
        public Microsoft.Win32.SafeHandles.SafeFileHandle StandardErrorHandle { get; set; }

        private Dictionary<string, string> _environment;

        /// <summary>A copy of this process's environment on first use (variable names ignore case on Windows only).</summary>
        public IDictionary<string, string> Environment
        {
            get
            {
                if (_environment is null)
                {
                    var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
                        environment[(string)entry.Key] = (string)entry.Value;
                    _environment = environment;
                }
                return _environment;
            }
        }
    }

    [Shadows("System.Diagnostics.ProcessExitStatus")]
    public sealed class ProcessExitStatusImpl
    {
        private ProcessExitStatusImpl() { }
        public int ExitCode => throw new NotSupportedException("Starting processes (System.Diagnostics.Process) is not supported by csharpc yet.");
        public bool Canceled => false;
        public PosixSignal? Signal => null;
    }

    [Shadows("System.Diagnostics.Process")]
    public unsafe class ProcessImpl : IDisposable
    {
        private static NotSupportedException NotSupported() => new NotSupportedException("Starting processes (System.Diagnostics.Process) is not supported by csharpc yet on this platform.");

        public ProcessImpl() { } // no process associated until Start

        // ---- the current process (Process.GetCurrentProcess): its id, CPU times and memory high-water mark ----
        private readonly bool _current;
        private ProcessImpl(bool current) { _current = current; }

        /// <summary>A new Process object for this process on every call, as in .NET.</summary>
        public static Process GetCurrentProcess() => (Process)(object)new ProcessImpl(current: true);

        private void RequireCurrent()
        {
            if (_current) return;
            RequireStarted();
            throw new NotSupportedException("The CPU times and memory of a started process are not supported by csharpc yet.");
        }

        public TimeSpan TotalProcessorTime { get { RequireCurrent(); return Environment.CpuUsage.TotalTime; } }
        public TimeSpan UserProcessorTime { get { RequireCurrent(); return Environment.CpuUsage.UserTime; } }
        public TimeSpan PrivilegedProcessorTime { get { RequireCurrent(); return Environment.CpuUsage.PrivilegedTime; } }
        public long PeakWorkingSet64 { get { RequireCurrent(); return ProcStatusBytes("VmHWM:"); } }
        public long WorkingSet64 { get { RequireCurrent(); return ProcStatusBytes("VmRSS:"); } }

        private static long ProcStatusBytes(string field) =>
            throw new NotSupportedException("Process." + (field == "VmHWM:" ? "PeakWorkingSet64" : "WorkingSet64") + " is not supported by csharpc yet on this platform.");

        // ---- other processes (#102): only this one can be looked up here ----
        private readonly bool _lookedUp;
        private ProcessImpl(int pid, bool lookedUp) { _pid = pid; _lookedUp = lookedUp; }

        public static Process GetProcessById(int processId)
        {
            if (!IsRunning(processId)) throw new ArgumentException("Process with an Id of " + processId.ToString() + " is not running.");
            return (Process)(object)new ProcessImpl(processId, lookedUp: true);
        }

        public static Process GetProcessById(int processId, string machineName)
        {
            RequireLocalMachine(machineName);
            return GetProcessById(processId);
        }

        public static Process[] GetProcesses()
        {
            var ids = ProcessIds();
            var processes = new Process[ids.Count];
            for (int i = 0; i < ids.Count; i++) processes[i] = (Process)(object)new ProcessImpl(ids[i], lookedUp: true);
            return processes;
        }

        public static Process[] GetProcesses(string machineName)
        {
            RequireLocalMachine(machineName);
            return GetProcesses();
        }

        private static void RequireLocalMachine(string machineName)
        {
            ArgumentNullException.ThrowIfNull(machineName);
            if (machineName != "." && !string.Equals(machineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                throw new PlatformNotSupportedException("Remote machines are not supported on this platform.");
        }

        /// <summary>
        /// The id ProcessName and Modules read (EnsureState(HaveNonExitedId) in .NET). On Unix .NET throws for an exit only once it
        /// has observed one without refreshing (Process.Unix's ThrowIfExited(refresh: false)): a started child that was waited for or
        /// found exited, or a looked-up process whose HasExited returned true. Otherwise a name read before stays cached, and a new
        /// read of an exited process fails in the reader.
        /// </summary>
        private int AssociatedPid()
        {
            if (_current) return Environment.ProcessId;
            if (!_lookedUp && !_started) throw new InvalidOperationException("No process is associated with this object.");
            if (_lookedUp ? _exitObserved : _exited)
                throw new InvalidOperationException("Cannot process request because the process (" + _pid.ToString() + ") has exited.");
            return _pid;
        }

        private bool _exitObserved;

        private string _processName;

        public string ProcessName
        {
            get
            {
                int pid = AssociatedPid(); // (checked even when the name is cached, as .NET's EnsureState comes first)
                return _processName ??= ProcessNameOf(pid);
            }
        }

        private ProcessModuleCollection _modules;

        public ProcessModuleCollection Modules => _modules ??= (ProcessModuleCollection)(object)ModulesOf(AssociatedPid());

        public ProcessModule MainModule
        {
            get
            {
                var modules = Modules;
                return modules.Count > 0 ? modules[0] : null;
            }
        }

        private static bool IsRunning(int pid) => pid == Environment.ProcessId;
        private static List<int> ProcessIds() => throw new NotSupportedException("Process.GetProcesses is not supported by csharpc yet on this platform.");

        private static string ProcessNameOf(int pid) => pid == Environment.ProcessId && Environment.ProcessPath is { } path
            ? Path.GetFileNameWithoutExtension(path)
            : throw new NotSupportedException("Process.ProcessName of another process is not supported by csharpc yet on this platform.");

        private static ProcessModuleCollectionImpl ModulesOf(int pid) =>
            throw new NotSupportedException("Process.Modules is not supported by csharpc yet on this platform.");

        // ---- started processes: none on these targets ----
        private int _pid;
        private bool _started, _exited;
        private int _exitCode;
        private StreamReader _stdout, _stderr;
        private StreamWriter _stdin;

        public static Process Start(ProcessStartInfo startInfo)
        {
            ArgumentNullException.ThrowIfNull(startInfo);
            return (Process)(object)StartCore((ProcessStartInfoImpl)(object)startInfo);
        }

        public static Process Start(string fileName) => Start(new ProcessStartInfo(fileName));
        public static Process Start(string fileName, string arguments) => Start(new ProcessStartInfo(fileName, arguments));
        public static Process Start(string fileName, IEnumerable<string> arguments) => Start(new ProcessStartInfo(fileName, arguments));
        public static ProcessExitStatus Run(ProcessStartInfo startInfo, TimeSpan? timeout = null) => throw NotSupported();
        public static ProcessExitStatus Run(string fileName, IList<string> arguments = null, TimeSpan? timeout = null) => throw NotSupported();
        public static ProcessTextOutput RunAndCaptureText(ProcessStartInfo startInfo, TimeSpan? timeout = null) => throw NotSupported();
        public static ProcessTextOutput RunAndCaptureText(string fileName, IList<string> arguments = null, TimeSpan? timeout = null) => throw NotSupported();

        public StreamReader StandardOutput => _stdout ?? throw new InvalidOperationException("StandardOut has not been redirected or the process hasn't started yet.");
        public StreamReader StandardError => _stderr ?? throw new InvalidOperationException("StandardError has not been redirected or the process hasn't started yet.");
        public StreamWriter StandardInput => _stdin ?? throw new InvalidOperationException("StandardIn has not been redirected.");

        public int Id { get { if (_current) return Environment.ProcessId; if (_lookedUp) return _pid; RequireStarted(); return _pid; } }

        public bool HasExited
        {
            get
            {
                if (_current) return false;
                if (_lookedUp) return _exitObserved || (_exitObserved = !IsRunning(_pid));
                RequireStarted();
                return _exited || Reap(wait: false);
            }
        }

        public int ExitCode
        {
            get
            {
                RequireStarted();
                if (!_exited && !Reap(wait: false)) throw new InvalidOperationException("Process must exit before requested information can be determined.");
                return _exitCode;
            }
        }

        public void WaitForExit()
        {
            RequireStarted();
            if (!_exited) Reap(wait: true);
        }

        public bool WaitForExit(int milliseconds)
        {
            if (milliseconds == -1) { WaitForExit(); return true; }
            ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, -1);
            RequireStarted();
            var deadline = Environment.TickCount64 + milliseconds;
            while (!_exited && !Reap(wait: false))
            {
                if (Environment.TickCount64 >= deadline) return false;
                System.Threading.Thread.Sleep(1);
            }
            return true;
        }

        public bool WaitForExit(TimeSpan timeout) => WaitForExit((int)timeout.TotalMilliseconds);

        /// <summary>
        /// Completes when the process has exited (at once if it already did, even with a cancelled token, as in .NET);
        /// a token cancelled while waiting cancels the task. No SIGCHLD handler to wake it, so it polls waitpid with a
        /// delay that grows to 10 ms.
        /// </summary>
        public async System.Threading.Tasks.Task WaitForExitAsync(System.Threading.CancellationToken cancellationToken = default)
        {
            RequireStarted();
            // The current process never "exits" while it waits (its _pid is 0, which waitpid would take for any child).
            if (!_current && (_exited || Reap(wait: false))) return;
            cancellationToken.ThrowIfCancellationRequested();
            for (int delay = 1; ; delay = Math.Min(delay * 2, 10))
            {
                await System.Threading.Tasks.Task.Delay(delay, cancellationToken);
                if (!_current && Reap(wait: false)) return;
            }
        }

        public void Kill()
        {
            RequireStarted();
            if (_exited || Reap(wait: false)) return;
        }

        public void Dispose()
        {
            _stdin?.Dispose();
            _stdout?.Dispose();
            _stderr?.Dispose();
        }

        private void RequireStarted()
        {
            if (_lookedUp) throw new NotSupportedException("Waiting for, or reading the exit code of, a process csharpc did not start (Process.GetProcessById, GetProcesses) is not supported by csharpc yet.");
            if (!_started) throw new InvalidOperationException("No process is associated with this object.");
        }

        private static ProcessImpl StartCore(ProcessStartInfoImpl startInfo) => throw NotSupported();
        private bool Reap(bool wait) => throw NotSupported();
    }

    /// <summary>System.Diagnostics.ProcessModule: a file mapped into a process (ProcessModule.cs).</summary>
    [Shadows("System.Diagnostics.ProcessModule")]
    public class ProcessModuleImpl : IDisposable
    {
        private readonly string _fileName, _moduleName;
        private FileVersionInfo _versionInfo;

        internal ProcessModuleImpl(string fileName, string moduleName) { _fileName = fileName; _moduleName = moduleName; }

        public string ModuleName => _moduleName;
        public string FileName => _fileName;
        public IntPtr BaseAddress { get; internal set; }
        public int ModuleMemorySize { get; internal set; }
        public IntPtr EntryPointAddress { get; internal set; }
        public FileVersionInfo FileVersionInfo => _versionInfo ??= FileVersionInfo.GetVersionInfo(_fileName);

        // Component.ToString() is the type's full name without a site; ProcessModule appends the module name.
        public override string ToString() => "System.Diagnostics.ProcessModule (" + ModuleName + ")";

        public void Dispose() { }
    }

    /// <summary>System.Diagnostics.ProcessModuleCollection: a read-only list of ProcessModule (ProcessModuleCollection.cs).</summary>
    [Shadows("System.Diagnostics.ProcessModuleCollection")]
    public class ProcessModuleCollectionImpl : System.Collections.ReadOnlyCollectionBase
    {
        protected internal ProcessModuleCollectionImpl() { }

        public ProcessModuleCollectionImpl(ProcessModule[] processModules)
        {
            ArgumentNullException.ThrowIfNull(processModules);
            InnerList.AddRange(processModules);
        }

        public ProcessModule this[int index] => (ProcessModule)InnerList[index];

        public int IndexOf(ProcessModule module) => InnerList.IndexOf(module);

        public bool Contains(ProcessModule module) => InnerList.Contains(module);

        public void CopyTo(ProcessModule[] array, int index) => InnerList.CopyTo(array, index);
    }
}
#endif
