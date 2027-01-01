// System.Runtime.InteropServices.PosixSignalRegistration and PosixSignalContext (ASP.NET Core's
// ConsoleLifetime stops the host on SIGINT/SIGTERM/SIGQUIT), after .NET's PosixSignalRegistration.Unix.cs:
// src/runtime/signals.c routes registered signals to a pipe; a background thread reads it and runs the
// signal's handlers, newest first, with one context (on a thread of their own for SIGINT/SIGQUIT/SIGTERM); unless a handler sets
// Cancel, the signal then gets its default action. Windows uses SetConsoleCtrlHandler; WASI has no
// signals (PlatformNotSupportedException, as in .NET).
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.InteropServices.PosixSignalContext")]
    public sealed class PosixSignalContextImpl
    {
        public PosixSignalContextImpl(PosixSignal signal) { Signal = signal; }
        public PosixSignal Signal { get; internal set; }
        public bool Cancel { get; set; }
    }

    [Shadows("System.Runtime.InteropServices.PosixSignalRegistration")]
    public sealed unsafe class PosixSignalRegistrationImpl : IDisposable
    {
        private readonly int _signo;
        private readonly PosixSignal _signal;
        private Action<PosixSignalContext> _handler;

        private PosixSignalRegistrationImpl(int signo, PosixSignal signal, Action<PosixSignalContext> handler)
        {
            _signo = signo;
            _signal = signal;
            _handler = handler;
        }

        public static PosixSignalRegistrationImpl Create(PosixSignal signal, Action<PosixSignalContext> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
#if CSHARPC_TARGET_WASI
            throw new PlatformNotSupportedException();
#elif CSHARPC_TARGET_WINDOWS
            int signo = signal switch
            {
                PosixSignal.SIGINT => CTRL_C_EVENT,
                PosixSignal.SIGQUIT => CTRL_BREAK_EVENT,
                PosixSignal.SIGTERM => CTRL_SHUTDOWN_EVENT,
                PosixSignal.SIGHUP => CTRL_CLOSE_EVENT,
                _ => throw new PlatformNotSupportedException(),
            };
            var registration = new PosixSignalRegistrationImpl(signo, signal, handler);
            lock (s_registerLock)
            {
                bool registerCtrlHandler;
                lock (s_registrations) registerCtrlHandler = s_registrations.Count == 0;
                if (registerCtrlHandler)
                {
                    if (SetConsoleCtrlHandler(s_handlerRoutineAddr, 0) == 0)
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error != ERROR_INVALID_PARAMETER)
                            throw new System.ComponentModel.Win32Exception(error);
                    }
                    if (SetConsoleCtrlHandler(s_handlerRoutineAddr, 1) == 0)
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                }
                lock (s_registrations)
                {
                    if (!s_registrations.TryGetValue(signo, out var list))
                        s_registrations[signo] = list = new List<PosixSignalRegistrationImpl>();
                    list.Add(registration);
                }
            }
            return registration;
#else
            int signo = SignalNumber(signal);
            if (signo <= 0) throw new PlatformNotSupportedException();
            var registration = new PosixSignalRegistrationImpl(signo, signal, handler);
            lock (s_lock)
            {
                int error = EnsureSignalReader();
                if (error != 0) throw new System.ComponentModel.Win32Exception(error);
                if (!s_registrations.TryGetValue(signo, out var list))
                {
                    error = signo == SigChld && s_sigChldCallback != null ? 0 : Enable(signo);
                    if (error == 22 /* EINVAL */) throw new PlatformNotSupportedException();
                    if (error != 0) throw new System.ComponentModel.Win32Exception(error);
                    s_registrations[signo] = list = new List<PosixSignalRegistrationImpl>();
                }
                list.Add(registration);
            }
            return registration;
#endif
        }

        public void Dispose()
        {
#if CSHARPC_TARGET_WINDOWS
            lock (s_registrations)
            {
                if (_handler == null) return;
                _handler = null;
                if (s_registrations.TryGetValue(_signo, out var list))
                {
                    list.Remove(this);
                    if (list.Count == 0) s_registrations.Remove(_signo);
                }
            }
#elif !CSHARPC_TARGET_WASI
            lock (s_lock)
            {
                if (_handler == null) return;
                _handler = null;
                if (s_registrations.TryGetValue(_signo, out var list))
                {
                    list.Remove(this);
                    if (list.Count == 0)
                    {
                        s_registrations.Remove(_signo);
                        // The framework's Process keeps SIGCHLD for itself once it has registered (RegisterForSigChld).
                        if (_signo != SigChld || s_sigChldCallback == null) SignalDisable(_signo);
                    }
                }
            }
#endif
        }

#if CSHARPC_TARGET_WINDOWS
        private const int CTRL_C_EVENT = 0;
        private const int CTRL_BREAK_EVENT = 1;
        private const int CTRL_CLOSE_EVENT = 2;
        private const int CTRL_SHUTDOWN_EVENT = 6;
        private const int ERROR_INVALID_PARAMETER = 87;

        [DllImport("kernel32", SetLastError = true)]
        private static extern int SetConsoleCtrlHandler(delegate* unmanaged<int, int> handlerRoutine, int add);

        private static readonly object s_registerLock = new object();
        private static readonly Dictionary<int, List<PosixSignalRegistrationImpl>> s_registrations = new Dictionary<int, List<PosixSignalRegistrationImpl>>();
        private static readonly delegate* unmanaged<int, int> s_handlerRoutineAddr = &HandlerRoutine;

        [UnmanagedCallersOnly]
        private static int HandlerRoutine(int dwCtrlType)
        {
            PosixSignalRegistrationImpl[] handlers = null;
            lock (s_registrations)
            {
                if (s_registrations.TryGetValue(dwCtrlType, out var list) && list.Count > 0)
                    handlers = list.ToArray();
            }
            if (handlers == null) return 0;
            var context = new PosixSignalContextImpl(0);
            for (int i = handlers.Length - 1; i >= 0; i--)
            {
                var registration = handlers[i];
                Action<PosixSignalContext> handler = registration._handler;
                if (handler == null) continue;
                context.Signal = registration._signal;
                handler((PosixSignalContext)(object)context);
            }
            return context.Cancel ? 1 : 0;
        }
#endif

#if !CSHARPC_TARGET_WASI && !CSHARPC_TARGET_WINDOWS
        [DllImport("__Internal", EntryPoint = "csrt_signal_pipe")] private static extern int SignalPipe();
        [DllImport("__Internal", EntryPoint = "csrt_signal_enable")] private static extern int SignalEnable(int signo);
        [DllImport("__Internal", EntryPoint = "csrt_signal_disable")] private static extern void SignalDisable(int signo);
        [DllImport("__Internal", EntryPoint = "csrt_signal_default")] private static extern void SignalDefault(int signo);
        [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, int* status, int options);

#if CSHARPC_TARGET_MACOS
        private const int SigChld = 20;
#else
        private const int SigChld = 17;
#endif
        // libSystem.Native's SIGCHLD contract (corelib/IO/SystemNative.Process.cs), as pal_signal.c keeps it: the framework's Process
        // callback, whether SIGCHLD was ignored before csharpc installed its handler (children then never became zombies, so every one
        // is reaped), and whether a callback asked for the delayed console configuration.
        private static nint s_sigChldCallback;
        private static nint s_sigChldConsoleConfiguration;
        private static bool s_sigChldOrigCaptured;
        private static volatile bool s_sigChldWasIgnored;
        private static int s_sigChldConsoleConfigurationDelayed;

        /// <summary>The signal pipe and the thread that reads it, created once (under s_lock or not); 0 or an errno.</summary>
        internal static int EnsureSignalReader()
        {
            lock (s_lock)
            {
                if (s_reader != null) return 0;
                int fd = SignalPipe();
                if (fd < 0) return -fd;
                var reader = new Thread(() => ReadSignals(fd));
                reader.IsBackground = true;
                reader.Name = ".NET Signal Handler";
                reader.Start();
                s_reader = reader;
                return 0;
            }
        }

        /// <summary>Routes <paramref name="signo"/> to the pipe, first noting whether SIGCHLD was ignored (pal_signal.c's OrigActionFor).</summary>
        private static int Enable(int signo)
        {
            if (signo == SigChld && !s_sigChldOrigCaptured)
            {
                byte* old = stackalloc byte[256]; // struct sigaction: the handler comes first
                if (SystemNative.sigaction(signo, null, old) == 0)
                {
                    s_sigChldWasIgnored = *(nint*)old == 1; // SIG_IGN
                    s_sigChldOrigCaptured = true;
                }
            }
            return SignalEnable(signo);
        }

        /// <summary>SystemNative_RegisterForSigChld: from now on each SIGCHLD calls <paramref name="callback"/> on the reading thread.</summary>
        internal static void RegisterForSigChld(delegate* unmanaged<int, int, int> callback)
        {
            lock (s_lock)
            {
                if (EnsureSignalReader() != 0) return;
                bool installed = s_registrations.ContainsKey(SigChld);
                Volatile.Write(ref s_sigChldCallback, (nint)callback);
                if (!installed) Enable(SigChld);
            }
        }

        internal static void SetDelayedSigChildConsoleConfigurationHandler(delegate* unmanaged<void> callback) =>
            Volatile.Write(ref s_sigChldConsoleConfiguration, (nint)callback);

        /// <summary>
        /// pal_signal.c's SignalHandlerLoop for SIGCHLD: with no Process callback yet, reap every child where that is csharpc's job (SIGCHLD
        /// was ignored, or this is pid 1); else let the callback reap the framework's children. True when PosixSignalRegistration
        /// handlers for SIGCHLD are to run too.
        /// </summary>
        private static bool OnSigChld()
        {
            bool reapAll = s_sigChldWasIgnored || Posix.getpid() == 1;
            bool registered;
            lock (s_lock) registered = s_registrations.TryGetValue(SigChld, out var list) && list.Count > 0;
            var callback = (delegate* unmanaged<int, int, int>)Volatile.Read(ref s_sigChldCallback);
            if (callback == null && reapAll)
            {
                lock (s_lock)
                {
                    callback = (delegate* unmanaged<int, int, int>)Volatile.Read(ref s_sigChldCallback);
                    if (callback == null)
                    {
                        int status, pid;
                        do { while ((pid = waitpid(-1, &status, 1 /* WNOHANG */)) < 0 && Marshal.GetLastPInvokeError() == 4 /* EINTR */) { } }
                        while (pid > 0);
                    }
                }
            }
            if (callback != null && callback(reapAll ? 1 : 0, registered ? 0 : 1 /* configureConsole */) != 0)
                Volatile.Write(ref s_sigChldConsoleConfigurationDelayed, 1);
            return registered;
        }

        /// <summary>A signal no handler canceled. SIGCHLD's default is to ignore it (pal_signal.c: then the delayed console configuration).</summary>
        private static void DefaultAction(int signo)
        {
            if (signo != SigChld) { SignalDefault(signo); return; }
            if (Interlocked.Exchange(ref s_sigChldConsoleConfigurationDelayed, 0) != 0)
            {
                var configure = (delegate* unmanaged<void>)Volatile.Read(ref s_sigChldConsoleConfiguration);
                if (configure != null) configure();
            }
        }

        private static readonly object s_lock = new object();
        private static readonly Dictionary<int, List<PosixSignalRegistrationImpl>> s_registrations = new Dictionary<int, List<PosixSignalRegistrationImpl>>();
        private static Thread s_reader;

        // PosixSignal's portable values (SIGHUP = -1 ... SIGTSTP = -10) as this OS numbers them; raw numbers pass through.
        private static int SignalNumber(PosixSignal signal)
        {
            int value = (int)signal;
            if (value > 0) return value;
            switch (value)
            {
                case -1: return 1;   // SIGHUP
                case -2: return 2;   // SIGINT
                case -3: return 3;   // SIGQUIT
                case -4: return 15;  // SIGTERM
#if CSHARPC_TARGET_MACOS
                case -5: return 20;  // SIGCHLD
                case -6: return 19;  // SIGCONT
                case -7: return 28;  // SIGWINCH
                case -8: return 21;  // SIGTTIN
                case -9: return 22;  // SIGTTOU
                case -10: return 18; // SIGTSTP
#else
                case -5: return 17;
                case -6: return 18;
                case -7: return 28;
                case -8: return 21;
                case -9: return 22;
                case -10: return 20;
#endif
            }
            return 0;
        }

        private const int MaxShutdownWorkers = 4;
        private const int MaxPendingShutdownSignals = 64;
        private static readonly object s_shutdownLock = new object();
        private static readonly Queue<int> s_pendingShutdownSignals = new Queue<int>();
        private static int s_shutdownWorkers;

        private static void EnqueueShutdownSignal(int signo)
        {
            bool startWorker = false;
            lock (s_shutdownLock)
            {
                if (s_pendingShutdownSignals.Count >= MaxPendingShutdownSignals) return;
                s_pendingShutdownSignals.Enqueue(signo);
                if (s_shutdownWorkers < MaxShutdownWorkers)
                {
                    s_shutdownWorkers++;
                    startWorker = true;
                }
            }
            if (startWorker)
            {
                var thread = new Thread(DrainShutdownSignals);
                thread.IsBackground = true;
                thread.Name = ".NET Signal Handler";
                thread.Start();
            }
        }

        private static void DrainShutdownSignals()
        {
            while (true)
            {
                int signo;
                lock (s_shutdownLock)
                {
                    if (s_pendingShutdownSignals.Count == 0)
                    {
                        s_shutdownWorkers--;
                        return;
                    }
                    signo = s_pendingShutdownSignals.Dequeue();
                }
                Dispatch(signo);
            }
        }

        private static void ReadSignals(int fd)
        {
            byte signo;
            while (true)
            {
                nint n = Posix.read(fd, &signo, 1);
                if (n != 1) { if (n == 0 || Marshal.GetLastPInvokeError() != 4 /* EINTR */) return; continue; }
                int number = signo;
                // The framework's Process callback runs here, on the reading thread, as on .NET's signal handling thread.
                if (number == SigChld && !OnSigChld()) { DefaultAction(number); continue; }
                // As .NET: SIGINT, SIGQUIT and SIGTERM bypass the pool (bounded so a signal storm cannot exhaust OS threads).
                if (number is 2 or 3 or 15)
                    EnqueueShutdownSignal(number);
                else ThreadPool.UnsafeQueueUserWorkItem(static s => Dispatch(s), number, false);
            }
        }

        private static void Dispatch(int signo)
        {
            PosixSignalRegistrationImpl[] handlers;
            lock (s_lock)
            {
                if (!s_registrations.TryGetValue(signo, out var list) || list.Count == 0) { DefaultAction(signo); return; }
                handlers = list.ToArray();
            }
            // The newest registration first, all with one context, as .NET runs them.
            var context = new PosixSignalContextImpl(0);
            for (int i = handlers.Length - 1; i >= 0; i--)
            {
                var registration = handlers[i];
                Action<PosixSignalContext> handler = registration._handler;
                if (handler == null) continue;
                context.Signal = registration._signal;
                handler((PosixSignalContext)(object)context);
            }
            if (!context.Cancel) DefaultAction(signo);
        }
#endif
    }
}
