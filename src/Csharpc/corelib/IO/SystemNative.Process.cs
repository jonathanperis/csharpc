// libSystem.Native's process, wait, signal and terminal entry points, the part the framework's System.Diagnostics.Process IL
// (Linux and macOS builds) P/Invokes, served by csharpc's C# contract like the rest of SystemNative.cs (ADR 0024: the OS boundary
// stays csharpc's). The semantics are pal_process.c's, pal_signal.c's, pal_console.c's, pal_uid.c's, pal_io.c's and pal_time.c's
// (dotnet/runtime src/native/libs/System.Native, v11.0.0), function by function.
//
// Starting a process (SystemNative_ForkAndExecProcess) uses posix_spawn on Linux and macOS: that is .NET's own macOS path, and on
// Linux glibc's posix_spawn is the same clone(CLONE_VM | CLONE_VFORK) + execve as .NET's vfork path, with the same child set-up:
// every signal with a handler installed (csharpc's GC and PosixSignalRegistration handlers among them) back to SIG_DFL, the
// parent's signal mask, the standard handles dup2'd into place (dup2 clears FD_CLOEXEC on the copies; every other descriptor the
// framework or csharpc opens carries FD_CLOEXEC, so nothing else leaks into the child), the working directory, a new session for
// StartDetached, the exec error reported back to the parent and the failed child reaped. ProcessStartInfo.InheritedHandles
// (inheritedFdCount >= 0) closes every other descriptor >= 3 in the child, as .NET's close_range(CLOEXEC) does (Linux: glibc 2.34's
// posix_spawn_file_actions_addclosefrom_np; macOS: POSIX_SPAWN_CLOEXEC_DEFAULT, as .NET). What posix_spawn cannot do, and .NET's
// fork path does, is an explicit PlatformNotSupportedException ("ProcessStartInfo.X is not supported by csharpc yet on <OS>"):
// switching to another user (UserName on Unix: setgroups/setgid/setuid in the child), and on Linux KillOnParentExit
// (PR_SET_PDEATHSIG in the child) and InheritedHandles without posix_spawn_file_actions_addclosefrom_np. StartSuspended on Linux is
// ENOTSUP, exactly as .NET's fork path answers it.
//
// SIGCHLD (SystemNative_RegisterForSigChld) goes through csharpc's signal pipe (src/runtime/signals.c) and its reading thread
// (corelib/RuntimeSignals.cs), which calls the framework's callback as pal_signal.c's SignalHandlerLoop does. The terminal entry
// points have nothing to do: csharpc's Console changes the terminal's settings only inside ReadKey and restores them before it
// returns (corelib/IO/ConsoleKeys.cs), and pal_console.c only reconfigures a terminal the process has configured.
#if !CSHARPC_TARGET_WINDOWS && !CSHARPC_TARGET_WASI
#nullable disable
using System;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    internal static unsafe partial class SystemNative
    {
        [DllImport("libc")] private static extern int posix_spawn(int* pid, byte* path, void* fileActions, void* attributes, byte** argv, byte** envp);
        [DllImport("libc")] private static extern int posix_spawnattr_init(void* attributes);
        [DllImport("libc")] private static extern int posix_spawnattr_destroy(void* attributes);
        [DllImport("libc")] private static extern int posix_spawnattr_setflags(void* attributes, short flags);
        [DllImport("libc")] private static extern int posix_spawnattr_setsigdefault(void* attributes, void* signals);
        [DllImport("libc")] private static extern int posix_spawnattr_setsigmask(void* attributes, void* signals);
        [DllImport("libc")] private static extern int posix_spawn_file_actions_init(void* fileActions);
        [DllImport("libc")] private static extern int posix_spawn_file_actions_destroy(void* fileActions);
        [DllImport("libc")] private static extern int posix_spawn_file_actions_adddup2(void* fileActions, int fd, int newFd);
        [DllImport("libc")] private static extern int posix_spawn_file_actions_addchdir_np(void* fileActions, byte* path);
        [DllImport("libc")] private static extern int sigemptyset(void* set);
        [DllImport("libc")] private static extern int sigaddset(void* set, int signo);
        [DllImport("libc")] internal static extern int sigaction(int signo, void* action, void* oldAction);
        [DllImport("libc")] private static extern int pthread_sigmask(int how, void* set, void* oldSet);
        [DllImport("libc")] private static extern int kill(int pid, int signal);
        [DllImport("libc")] private static extern int getsid(int pid);
        [DllImport("libc")] private static extern int waitpid(int pid, int* status, int options);
        [DllImport("libc")] private static extern int waitid(int idType, uint id, void* info, int options);
        [DllImport("libc")] private static extern int getpriority(int which, uint who);
        [DllImport("libc")] private static extern int setpriority(int which, uint who, int nice);
        [DllImport("libc")] internal static extern int access(byte* path, int mode);
        [DllImport("libc")] internal static extern int isatty(int fd);
        [DllImport("libc")] private static extern long sysconf(int name);
        [DllImport("libc")] private static extern int getgrouplist(byte* name, uint group, uint* groups, int* ngroups);
        [DllImport("libc")] private static extern int getpwnam_r(byte* name, void* pwd, byte* buf, nuint buflen, void** result);

#if CSHARPC_TARGET_MACOS
        private const int SignalCount = 32, SignalMax = 32;  // NSIG; the highest signal GetPlatformSignalNumber passes through
        private const int SigSetSize = 4;                    // sigset_t: a 32-bit mask
        private const int SpawnObjectSize = 8;               // posix_spawnattr_t, posix_spawn_file_actions_t: a pointer to libc's object
        private const int SIG_SETMASK = 3;
        private const short POSIX_SPAWN_SETSIGDEF = 0x0004, POSIX_SPAWN_SETSIGMASK = 0x0008, POSIX_SPAWN_START_SUSPENDED = 0x0080,
            POSIX_SPAWN_SETSID = 0x0400, POSIX_SPAWN_CLOEXEC_DEFAULT = 0x4000;
        private const int SIGCHLD = 20, SIGCONT = 19, SIGWINCH = 28, SIGTTIN = 21, SIGTTOU = 22, SIGTSTP = 18, SIGSTOP = 17;
        private const int WNOWAIT = 0x20;
        private const int SiPidOffset = 12;                  // siginfo_t: si_signo, si_errno, si_code, si_pid
        [DllImport("libc")] private static extern int posix_spawn_file_actions_addinherit_np(void* fileActions, int fd);
        [DllImport("libc")] private static extern int getrlimit(int resource, ulong* limits);
        [DllImport("libc")] private static extern int setrlimit(int resource, ulong* limits);
#else
        private const int SignalCount = 65, SignalMax = 64;  // _NSIG: signals 1..64, realtime ones included; SIGRTMAX
        private const int SigSetSize = 128;                  // glibc's sigset_t
        private const int SpawnObjectSize = 512;             // posix_spawnattr_t is 336 bytes, posix_spawn_file_actions_t 80 (glibc LP64)
        private const int SIG_SETMASK = 2;
        private const short POSIX_SPAWN_SETSIGDEF = 0x04, POSIX_SPAWN_SETSIGMASK = 0x08, POSIX_SPAWN_SETSID = 0x80;
        private const int SIGCHLD = 17, SIGCONT = 18, SIGWINCH = 28, SIGTTIN = 21, SIGTTOU = 22, SIGTSTP = 20, SIGSTOP = 19;
        private const int WNOWAIT = 0x01000000;
        private const int SiPidOffset = 16;                  // siginfo_t: si_signo, si_errno, si_code, padding, si_pid
        [DllImport("libc")] private static extern int sched_getaffinity(int pid, nuint size, byte* set);
        [DllImport("libc")] private static extern int sched_setaffinity(int pid, nuint size, byte* set);
        [DllImport("libc")] private static extern int clock_gettime(int clock, long* time);
#endif
        private const int ECHILD = 10; // EINTR, EINVAL, EPERM and ENOTSUP are SystemNative.cs's (per target)
        private const int WNOHANG = 1, WEXITED = 4, P_ALL = 0;

        // ---- Starting a process (pal_process.c) --------------------------------------------------------------------------------

        /// <summary>
        /// SystemNative_ForkAndExecProcess: starts <paramref name="filename"/> (already resolved by the framework) with argv/envp, the
        /// given standard handles (-1: inherit the parent's), the working directory (null: the parent's), and returns 0 with the child's
        /// id, or -1 with errno (the child's exec error included).
        /// </summary>
        [RuntimeExport("SystemNative_ForkAndExecProcess", Trigger + "SystemNative_ForkAndExecProcess")]
        public static int ForkAndExecProcess(byte* filename, byte** argv, byte** envp, byte* cwd,
            int setCredentials, uint userId, uint groupId, uint* groups, int groupsLength,
            int* childPid, int stdinFd, int stdoutFd, int stderrFd, int* inheritedFds, int inheritedFdCount,
            int startDetached, int killOnParentExit, int startSuspended)
        {
            *childPid = -1;
            // .NET's fork path: credentials (both systems), PR_SET_PDEATHSIG (Linux) and a suspended start (Linux) need code in the
            // child between fork and exec, which posix_spawn has no place for. An explicit csharpc diagnostic, not an errno that would
            // read as the OS refusing (the exception goes through the framework's P/Invoke stub to Process.Start's caller).
            if (setCredentials != 0) throw NotSupportedOption("UserName");
#if !CSHARPC_TARGET_MACOS
            if (killOnParentExit != 0) throw NotSupportedOption("KillOnParentExit");
            if (startSuspended != 0) return Fail(ENOTSUP); // what .NET's own fork path answers on Linux: not a csharpc gap
#endif
            byte* attributes = stackalloc byte[SpawnObjectSize];
            byte* actions = stackalloc byte[SpawnObjectSize];
            byte* defaults = stackalloc byte[SigSetSize];
            byte* mask = stackalloc byte[SigSetSize];
            new Span<byte>(attributes, SpawnObjectSize).Clear();
            new Span<byte>(actions, SpawnObjectSize).Clear();
            int result = posix_spawnattr_init(attributes);
            if (result != 0) return Fail(result);

            // Only the signals with a handler of their own go back to the default; SIG_IGN and SIG_DFL are inherited as they are.
            sigemptyset(defaults);
            byte* old = stackalloc byte[256];  // struct sigaction: the handler (or sa_sigaction, the same slot) comes first
            for (int signo = 1; signo < SignalCount; signo++)
            {
                if (signo == 9 || signo == SIGSTOP) continue; // SIGKILL, SIGSTOP
                if (sigaction(signo, null, old) != 0) continue;
                nint handler = *(nint*)old;
                if (handler != 0 && handler != 1) sigaddset(defaults, signo); // neither SIG_DFL nor SIG_IGN
            }
            result = pthread_sigmask(SIG_SETMASK, null, mask);
            if (result != 0)
            {
                posix_spawnattr_destroy(attributes);
                return Fail(result);
            }

            short flags = POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK;
#if CSHARPC_TARGET_MACOS
            if (inheritedFdCount >= 0) flags |= POSIX_SPAWN_CLOEXEC_DEFAULT;
            if (startSuspended != 0) flags |= POSIX_SPAWN_START_SUSPENDED;
#endif
            if (startDetached != 0) flags |= POSIX_SPAWN_SETSID;
            if ((result = posix_spawnattr_setflags(attributes, flags)) != 0
                || (result = posix_spawnattr_setsigdefault(attributes, defaults)) != 0
                || (result = posix_spawnattr_setsigmask(attributes, mask)) != 0
                || (result = posix_spawn_file_actions_init(actions)) != 0)
            {
                posix_spawnattr_destroy(attributes);
                return Fail(result);
            }

            if ((stdinFd != -1 && (result = posix_spawn_file_actions_adddup2(actions, stdinFd, 0)) != 0)
                || (stdoutFd != -1 && (result = posix_spawn_file_actions_adddup2(actions, stdoutFd, 1)) != 0)
                || (stderrFd != -1 && (result = posix_spawn_file_actions_adddup2(actions, stderrFd, 2)) != 0)
                || (cwd != null && (result = posix_spawn_file_actions_addchdir_np(actions, cwd)) != 0)
                || (inheritedFdCount >= 0 && (result = RestrictInheritance(actions, inheritedFds, inheritedFdCount)) != 0))
            {
                posix_spawn_file_actions_destroy(actions);
                posix_spawnattr_destroy(attributes);
                return Fail(result);
            }

            int pid;
            result = posix_spawn(&pid, filename, actions, attributes, argv, envp);
            posix_spawn_file_actions_destroy(actions);
            posix_spawnattr_destroy(attributes);
            if (result != 0) return Fail(result);
            *childPid = pid;
            return 0;
        }

        private static PlatformNotSupportedException NotSupportedOption(string property) =>
#if CSHARPC_TARGET_MACOS
            new PlatformNotSupportedException("ProcessStartInfo." + property + " is not supported by csharpc yet on macOS.");
#else
            new PlatformNotSupportedException("ProcessStartInfo." + property + " is not supported by csharpc yet on Linux.");
#endif

#if CSHARPC_TARGET_MACOS
        /// <summary>POSIX_SPAWN_CLOEXEC_DEFAULT closes everything the actions don't name; the inherited descriptors are named (pal_process.c).</summary>
        private static int RestrictInheritance(void* actions, int* inheritedFds, int inheritedFdCount)
        {
            for (int i = 0; i < inheritedFdCount; i++)
            {
                int fd = inheritedFds[i];
                if (fd is 0 or 1 or 2) continue;
                int result = posix_spawn_file_actions_addinherit_np(actions, fd);
                if (result != 0) return result;
            }
            return 0;
        }
#else
        [DllImport("libc")] private static extern int posix_spawn_file_actions_addclose(void* fileActions, int fd);
        [DllImport("libc")] private static extern int dirfd(void* dir);

        private static nint s_addCloseFrom;
        private static volatile bool s_addCloseFromResolved;

        /// <summary>
        /// .NET closes (CLOEXEC) every descriptor >= 3 in the child but the inherited ones, with close_range. Here: each inherited one is
        /// dup2'd onto itself (which clears its FD_CLOEXEC in the child, glibc 2.29+), every descriptor above the highest of them is closed
        /// with posix_spawn_file_actions_addclosefrom_np (glibc 2.34+, looked up so older glibcs still load the program: an explicit
        /// PlatformNotSupportedException there), and those between 3 and it that are not inherited are closed one by one (a close action on a
        /// descriptor that is not open is not an error for glibc).
        /// </summary>
        private static int RestrictInheritance(void* actions, int* inheritedFds, int inheritedFdCount)
        {
            if (inheritedFdCount > 0 && inheritedFds == null) return EINVAL;
            if (!s_addCloseFromResolved)
            {
                nint handle;
                if (NativeLibrary.TryLoad("libc.so.6", out handle) && NativeLibrary.TryGetExport(handle, "posix_spawn_file_actions_addclosefrom_np", out nint address))
                    System.Threading.Volatile.Write(ref s_addCloseFrom, address);
                s_addCloseFromResolved = true;
            }
            nint addCloseFrom = System.Threading.Volatile.Read(ref s_addCloseFrom);
            if (addCloseFrom == 0)
                throw new PlatformNotSupportedException("ProcessStartInfo.InheritedHandles is not supported by csharpc yet on a glibc older than 2.34 (no posix_spawn_file_actions_addclosefrom_np).");
            int highest = 2;
            int validCount = 0;
            for (int i = 0; i < inheritedFdCount; i++)
            {
                int fd = inheritedFds[i];
                if (fd < 0) return EINVAL;
                if (fd >= 3)
                {
                    validCount++;
                    if (fd > highest) highest = fd;
                }
            }
            if (highest == int.MaxValue) return EINVAL;
            int[] sorted = validCount == 0 ? Array.Empty<int>() : new int[validCount];
            if (validCount > 0)
            {
                int k = 0;
                for (int i = 0; i < inheritedFdCount; i++)
                    if (inheritedFds[i] >= 3) sorted[k++] = inheritedFds[i];
                Array.Sort(sorted);
            }
            if (highest > 1024)
            {
                int procResult = TryCloseUninheritedFromProc(actions, sorted, highest);
                if (procResult >= 0)
                    return procResult != 0 ? procResult : ((delegate* unmanaged<void*, int, int>)addCloseFrom)(actions, highest + 1);
            }
            int cursor = 0;
            for (int fd = 3; fd <= highest; fd++)
            {
                bool inherited = false;
                while (cursor < sorted.Length && sorted[cursor] < fd) cursor++;
                if (cursor < sorted.Length && sorted[cursor] == fd)
                {
                    inherited = true;
                    while (cursor < sorted.Length && sorted[cursor] == fd) cursor++;
                }
                int result = inherited ? posix_spawn_file_actions_adddup2(actions, fd, fd) : posix_spawn_file_actions_addclose(actions, fd);
                if (result != 0) return result;
            }
            return ((delegate* unmanaged<void*, int, int>)addCloseFrom)(actions, highest + 1);
        }

        private static int TryCloseUninheritedFromProc(void* actions, int[] sorted, int highest)
        {
            byte* path = stackalloc byte[14]; // "/proc/self/fd\0"
            path[0] = (byte)'/'; path[1] = (byte)'p'; path[2] = (byte)'r'; path[3] = (byte)'o'; path[4] = (byte)'c';
            path[5] = (byte)'/'; path[6] = (byte)'s'; path[7] = (byte)'e'; path[8] = (byte)'l'; path[9] = (byte)'f';
            path[10] = (byte)'/'; path[11] = (byte)'f'; path[12] = (byte)'d'; path[13] = 0;
            void* dir = SystemNative.opendir(path);
            if (dir == null) return -1;
            try
            {
                int selfDirFd = dirfd(dir);
                byte* d;
                while ((d = SystemNative.readdir(dir)) != null)
                {
                    byte* name = d + 19; // struct dirent (glibc): d_name @ 19
                    if (name[0] < (byte)'0' || name[0] > (byte)'9') continue;
                    long parsed = 0;
                    bool valid = true;
                    for (int i = 0; name[i] != 0; i++)
                    {
                        byte ch = name[i];
                        if (ch < (byte)'0' || ch > (byte)'9') { valid = false; break; }
                        parsed = parsed * 10 + (ch - (byte)'0');
                        if (parsed > int.MaxValue) { valid = false; break; }
                    }
                    if (!valid) continue;
                    int fd = (int)parsed;
                    if (fd < 3 || fd > highest || fd == selfDirFd) continue;
                    if (Array.BinarySearch(sorted, fd) >= 0) continue;
                    int res = posix_spawn_file_actions_addclose(actions, fd);
                    if (res != 0) return res;
                }
                for (int i = 0; i < sorted.Length; i++)
                {
                    if (i > 0 && sorted[i] == sorted[i - 1]) continue;
                    int res = posix_spawn_file_actions_adddup2(actions, sorted[i], sorted[i]);
                    if (res != 0) return res;
                }
                return 0;
            }
            finally
            {
                SystemNative.closedir(dir);
            }
        }
#endif

        // ---- Waiting and signalling (pal_process.c, pal_signal.c) ---------------------------------------------------------------

        /// <summary>SystemNative_WaitIdAnyExitedNoHangNoWait: the id of a child that has exited, without reaping it; 0 if none, -1 on error.</summary>
        [RuntimeExport("SystemNative_WaitIdAnyExitedNoHangNoWait", Trigger + "SystemNative_WaitIdAnyExitedNoHangNoWait")]
        public static int WaitIdAnyExitedNoHangNoWait()
        {
            byte* info = stackalloc byte[128];
            new Span<byte>(info, 128).Clear();
            int result;
            while ((result = waitid(P_ALL, 0, info, WEXITED | WNOHANG | WNOWAIT)) < 0 && Errno == EINTR) { }
            if (result == 0) result = *(int*)(info + SiPidOffset);
            else if (Errno == ECHILD) result = 0;
            return result;
        }

        /// <summary>SystemNative_WaitPidExitedNoHang: reaps <paramref name="pid"/> if it has exited (its exit code, or 128 + the signal and the signal as a PosixSignal).</summary>
        [RuntimeExport("SystemNative_WaitPidExitedNoHang", Trigger + "SystemNative_WaitPidExitedNoHang")]
        public static int WaitPidExitedNoHang(int pid, int* exitCode, int* terminatingSignal)
        {
            *exitCode = 0;
            *terminatingSignal = 0;
            int status, result;
            while ((result = waitpid(pid, &status, WNOHANG)) < 0 && Errno == EINTR) { }
            if (result > 0)
            {
                int signal = status & 0x7F;
                if (signal == 0) *exitCode = (status >> 8) & 0xFF;          // WIFEXITED: WEXITSTATUS
                else if (signal != 0x7F)                                    // WIFSIGNALED: WTERMSIG
                {
                    *exitCode = 128 + signal;
                    *terminatingSignal = ToPosixSignal(signal);
                }
            }
            return result;
        }

        /// <summary>
        /// SystemNative_Kill: kill(2), except that csharpc does not send a signal to a non-positive id. kill(2) takes 0 as the caller's
        /// process group and a negative id as a group (-1: every process the user may signal), and .NET's Process passes such an id
        /// through (GetProcessById(0) and (-1) succeed, as kill(id, 0) does, so their Kill would end this program's group or the user's
        /// session). That stays refused, as csharpc's own Process did (#102): EPERM, which Process.Kill reports as a Win32Exception.
        /// Probing with signal 0 (whether a process exists) is passed through.
        /// </summary>
        [RuntimeExport("SystemNative_Kill", Trigger + "SystemNative_Kill")]
        public static int Kill(int pid, int signal) => pid <= 0 && signal != 0 ? Fail(EPERM) : kill(pid, signal);

        [RuntimeExport("SystemNative_GetSid", Trigger + "SystemNative_GetSid")]
        public static int GetSid(int pid) => getsid(pid);

        [RuntimeExport("SystemNative_GetPlatformSIGSTOP", Trigger + "SystemNative_GetPlatformSIGSTOP")]
        public static int GetPlatformSIGSTOP() => SIGSTOP;

        /// <summary>SystemNative_GetPlatformSignalNumber: a PosixSignal (its negative portable values, or a raw number) as this OS numbers it; 0 if none.</summary>
        [RuntimeExport("SystemNative_GetPlatformSignalNumber", Trigger + "SystemNative_GetPlatformSignalNumber")]
        public static int GetPlatformSignalNumber(int signal) => signal switch
        {
            -1 => 1,          // SIGHUP
            -2 => 2,          // SIGINT
            -3 => 3,          // SIGQUIT
            -4 => 15,         // SIGTERM
            -5 => SIGCHLD,
            -6 => SIGCONT,
            -7 => SIGWINCH,
            -8 => SIGTTIN,
            -9 => SIGTTOU,
            -10 => SIGTSTP,
            -11 => 9,         // SIGKILL
            > 0 when signal <= SignalMax => signal,
            _ => 0,
        };

        /// <summary>pal_signal.c's TryConvertSignalCodeToPosixSignal: the portable value of the signals PosixSignal names, else the number itself.</summary>
        private static int ToPosixSignal(int signo) => signo switch
        {
            1 => -1, 2 => -2, 3 => -3, 15 => -4, SIGCHLD => -5, SIGCONT => -6, SIGWINCH => -7, SIGTTIN => -8, SIGTTOU => -9, SIGTSTP => -10, 9 => -11,
            _ => signo,
        };

        /// <summary>SystemNative_RegisterForSigChld: SIGCHLD from now on runs <paramref name="callback"/>(reapAll, configureConsole) (RuntimeSignals.cs).</summary>
        [RuntimeExport("SystemNative_RegisterForSigChld", Trigger + "SystemNative_RegisterForSigChld")]
        public static void RegisterForSigChld(delegate* unmanaged<int, int, int> callback) => PosixSignalRegistrationImpl.RegisterForSigChld(callback);

        /// <summary>SystemNative_SetDelayedSigChildConsoleConfigurationHandler: run after a SIGCHLD whose callback asked for it (RuntimeSignals.cs).</summary>
        [RuntimeExport("SystemNative_SetDelayedSigChildConsoleConfigurationHandler", Trigger + "SystemNative_SetDelayedSigChildConsoleConfigurationHandler")]
        public static void SetDelayedSigChildConsoleConfigurationHandler(delegate* unmanaged<void> callback) => PosixSignalRegistrationImpl.SetDelayedSigChildConsoleConfigurationHandler(callback);

        /// <summary>SystemNative_InitializeTerminalAndSignalHandling: 1 once the signal pipe and its reading thread exist, else 0 with errno.</summary>
        [RuntimeExport("SystemNative_InitializeTerminalAndSignalHandling", Trigger + "SystemNative_InitializeTerminalAndSignalHandling")]
        public static int InitializeTerminalAndSignalHandling()
        {
            int error = PosixSignalRegistrationImpl.EnsureSignalReader();
            if (error == 0) return 1;
            Marshal.SetLastSystemError(error);
            return 0;
        }

        /// <summary>SystemNative_ConfigureTerminalForChildProcess: nothing to do, csharpc's Console leaves the terminal as it found it (see the top of the file).</summary>
        [RuntimeExport("SystemNative_ConfigureTerminalForChildProcess", Trigger + "SystemNative_ConfigureTerminalForChildProcess")]
        public static void ConfigureTerminalForChildProcess(int childUsesTerminal) { }

        // ---- Process attributes (pal_process.c, pal_uid.c, pal_io.c, pal_time.c) -------------------------------------------------

        /// <summary>SystemNative_GetPriority: errno is cleared first, since -1 is also a valid nice value.</summary>
        [RuntimeExport("SystemNative_GetPriority", Trigger + "SystemNative_GetPriority")]
        public static int GetPriority(int which, int who)
        {
            Marshal.SetLastSystemError(0);
            return getpriority(which, (uint)who); // PAL_PRIO_PROCESS/PGRP/USER are the native values (0, 1, 2)
        }

        [RuntimeExport("SystemNative_SetPriority", Trigger + "SystemNative_SetPriority")]
        public static int SetPriority(int which, int who, int nice) => setpriority(which, (uint)who, nice);

        /// <summary>SystemNative_Access: access(2); the PAL's F_OK/X_OK/W_OK/R_OK are the native values.</summary>
        [RuntimeExport("SystemNative_Access", Trigger + "SystemNative_Access")]
        public static int Access(byte* path, int mode) => access(path, mode);

        [RuntimeExport("SystemNative_IsATty", Trigger + "SystemNative_IsATty")]
        public static int IsATty(nint fd) => isatty((int)fd);

        /// <summary>SystemNative_IsAtomicNonInheritablePipeCreationSupported: pipe2 exists (Linux), so no lock is needed around pipe + FD_CLOEXEC.</summary>
        [RuntimeExport("SystemNative_IsAtomicNonInheritablePipeCreationSupported", Trigger + "SystemNative_IsAtomicNonInheritablePipeCreationSupported")]
#if CSHARPC_TARGET_MACOS
        public static int IsAtomicNonInheritablePipeCreationSupported() => 0;
#else
        public static int IsAtomicNonInheritablePipeCreationSupported() => 1;
#endif

        /// <summary>SystemNative_SysConf: PAL_SC_CLK_TCK (1) and PAL_SC_PAGESIZE (2); anything else is EINVAL.</summary>
        [RuntimeExport("SystemNative_SysConf", Trigger + "SystemNative_SysConf")]
        public static long SysConf(int name)
        {
#if CSHARPC_TARGET_MACOS
            const int ClockTicks = 3, PageSize = 29;
#else
            const int ClockTicks = 2, PageSize = 30;
#endif
            if (name == 1) return sysconf(ClockTicks);
            if (name == 2) return sysconf(PageSize);
            Marshal.SetLastSystemError(EINVAL);
            return -1;
        }

        /// <summary>SystemNative_GetGroupList: getgrouplist, telling a too-small buffer apart (a larger *ngroups, returned with -1) from an error (-1 with *ngroups -1).</summary>
        [RuntimeExport("SystemNative_GetGroupList", Trigger + "SystemNative_GetGroupList")]
        public static int GetGroupList(byte* name, uint group, uint* groups, int* ngroups)
        {
            int rv, available;
            do
            {
                Marshal.SetLastSystemError(0);
                available = *ngroups;
                lock (s_groupListLock) rv = getgrouplist(name, group, groups, &available);
                // A larger count means the buffer was too small; macOS (and musl) leave it unchanged then, with errno 0.
                if (rv == -1 && (available > *ngroups || (available == *ngroups && Errno == 0)))
                {
                    if (available <= *ngroups && *ngroups >= int.MaxValue)
                    {
                        *ngroups = -1;
                        return -1;
                    }
                    *ngroups = available > *ngroups ? available : (*ngroups <= 0 ? 16 : (*ngroups > int.MaxValue / 2 ? int.MaxValue : *ngroups * 2));
                    return rv;
                }
            } while (rv == -1 && Errno == EINTR);
            *ngroups = rv >= 0 ? available : -1;
            return rv;
        }

        // getgrouplist is not thread-safe on macOS (pal_uid.c's USE_GROUPLIST_LOCK); one lock everywhere costs nothing measurable.
        private static readonly object s_groupListLock = new object();

#if CSHARPC_TARGET_MACOS
        /// <summary>SystemNative_GetPwNamR: getpwnam_r, converted to the framework's Passwd as GetPwUidR does.</summary>
        [RuntimeExport("SystemNative_GetPwNamR", Trigger + "SystemNative_GetPwNamR")]
        public static int GetPwNamR(byte* name, void* pwd, byte* buf, int buflen)
        {
            if (buflen < 0) return EINVAL;
            byte* native = stackalloc byte[80]; // sizeof(struct passwd) on Darwin LP64
            void* result;
            int error;
            while ((error = getpwnam_r(name, native, buf, (nuint)buflen, &result)) == EINTR) { }
            return CopyPasswd(native, pwd, error, result);
        }

        /// <summary>SystemNative_GetRLimit (macOS IL only): getrlimit with the PAL's resource numbers, RLIM_INFINITY as ulong.MaxValue.</summary>
        [RuntimeExport("SystemNative_GetRLimit", Trigger + "SystemNative_GetRLimit")]
        public static int GetRLimit(int resource, ulong* limits)
        {
            ulong* native = stackalloc ulong[2];
            int result = getrlimit(RLimitResource(resource), native);
            if (result == 0)
            {
                limits[0] = native[0] == RLimInfinity ? ulong.MaxValue : native[0];
                limits[1] = native[1] == RLimInfinity ? ulong.MaxValue : native[1];
            }
            else limits[0] = limits[1] = 0;
            return result;
        }

        [RuntimeExport("SystemNative_SetRLimit", Trigger + "SystemNative_SetRLimit")]
        public static int SetRLimit(int resource, ulong* limits)
        {
            ulong* native = stackalloc ulong[2];
            native[0] = limits[0] == ulong.MaxValue || limits[0] > long.MaxValue ? RLimInfinity : limits[0];
            native[1] = limits[1] == ulong.MaxValue || limits[1] > long.MaxValue ? RLimInfinity : limits[1];
            return setrlimit(RLimitResource(resource), native);
        }

        private const ulong RLimInfinity = long.MaxValue; // Darwin: (1 << 63) - 1

        // PAL_RLIMIT_CPU, FSIZE, DATA, STACK, CORE, AS, RSS, MEMLOCK, NPROC, NOFILE (0..9) as Darwin numbers them (RLIMIT_RSS is RLIMIT_AS).
        private static int RLimitResource(int value) => value switch { 0 => 0, 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 5, 6 => 5, 7 => 6, 8 => 7, 9 => 8, _ => -1 };
#else
        /// <summary>SystemNative_GetPwNamR: getpwnam_r; glibc's struct passwd is the framework's Passwd (see GetPwUidR).</summary>
        [RuntimeExport("SystemNative_GetPwNamR", Trigger + "SystemNative_GetPwNamR")]
        public static int GetPwNamR(byte* name, void* pwd, byte* buf, int buflen)
        {
            if (buflen < 0) return EINVAL;
            byte* native = stackalloc byte[48];
            void* result;
            int error;
            while ((error = getpwnam_r(name, native, buf, (nuint)buflen, &result)) == EINTR) { }
            return CopyPasswd(native, pwd, error, result);
        }

        /// <summary>SystemNative_SchedGetAffinity (Linux IL only): the first 64 (32) processors of the affinity mask, one bit each.</summary>
        [RuntimeExport("SystemNative_SchedGetAffinity", Trigger + "SystemNative_SchedGetAffinity")]
        public static int SchedGetAffinity(int pid, nint* mask)
        {
            byte* set = stackalloc byte[128]; // cpu_set_t
            new Span<byte>(set, 128).Clear();
            int result = sched_getaffinity(pid, 128, set);
            if (result == 0)
            {
                nint bits = 0;
                for (int cpu = 0; cpu < IntPtr.Size * 8; cpu++)
                    if ((set[cpu / 8] & (1 << (cpu % 8))) != 0) bits |= (nint)1 << cpu;
                *mask = bits;
            }
            return result;
        }

        [RuntimeExport("SystemNative_SchedSetAffinity", Trigger + "SystemNative_SchedSetAffinity")]
        public static int SchedSetAffinity(int pid, nint* mask)
        {
            byte* set = stackalloc byte[128];
            new Span<byte>(set, 128).Clear();
            nint bits = *mask;
            for (int cpu = 0; cpu < IntPtr.Size * 8; cpu++)
                if ((bits & ((nint)1 << cpu)) != 0) set[cpu / 8] |= (byte)(1 << (cpu % 8));
            return sched_setaffinity(pid, 128, set);
        }

        /// <summary>SystemNative_GetBootTimeTicks (Linux IL only): the boot time in DateTime ticks, from CLOCK_BOOTTIME and CLOCK_REALTIME_COARSE.</summary>
        [RuntimeExport("SystemNative_GetBootTimeTicks", Trigger + "SystemNative_GetBootTimeTicks")]
        public static long GetBootTimeTicks()
        {
            long* time = stackalloc long[2];
            if (clock_gettime(7 /* CLOCK_BOOTTIME */, time) != 0) return 0;
            long sinceBoot = time[0] * 10_000_000 + time[1] / 100;
            if (clock_gettime(5 /* CLOCK_REALTIME_COARSE */, time) != 0) return 0;
            long sinceEpoch = time[0] * 10_000_000 + time[1] / 100;
            return 621355968000000000 + sinceEpoch - sinceBoot;
        }
#endif
    }
}
#endif
