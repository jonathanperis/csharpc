// POSIX signals for PosixSignalRegistration (corelib/RuntimeSignals.cs), as .NET's System.Native does it:
// the handler only writes the signal number to a pipe; a managed thread reads the pipe and runs the
// registered handlers on the thread pool. A signal no handler canceled gets its default disposition
// (terminating the process for SIGINT/SIGTERM/...), re-raised from csrt_signal_default.
#define _GNU_SOURCE
#include "csrt.h"

#if !defined(_WIN32) && !defined(__wasi__)
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <string.h>
#include <unistd.h>

static int s_pipe[2] = { -1, -1 };
static int s_pipe_err;
static pthread_once_t s_pipe_once = PTHREAD_ONCE_INIT;

static void init_signal_pipe(void) {
    int fds[2];
#if defined(__linux__)
    if (pipe2(fds, O_CLOEXEC | O_NONBLOCK) != 0) {
        s_pipe_err = errno;
        return;
    }
    // Keep the read end blocking for RuntimeSignals.ReadSignals (only the write end is non-blocking).
    int rflags = fcntl(fds[0], F_GETFL);
    if (rflags >= 0) fcntl(fds[0], F_SETFL, rflags & ~O_NONBLOCK);
#else
    if (pipe(fds) != 0) {
        s_pipe_err = errno;
        return;
    }
    fcntl(fds[0], F_SETFD, FD_CLOEXEC);
    fcntl(fds[1], F_SETFD, FD_CLOEXEC);
    int wflags = fcntl(fds[1], F_GETFL);
    if (wflags < 0 || fcntl(fds[1], F_SETFL, wflags | O_NONBLOCK) != 0) {
        s_pipe_err = errno;
        close(fds[0]);
        close(fds[1]);
        return;
    }
#endif
    __atomic_store_n(&s_pipe[1], fds[1], __ATOMIC_RELEASE);
    __atomic_store_n(&s_pipe[0], fds[0], __ATOMIC_RELEASE);
}

// Keep in sync with SIG_SUSPEND / SIG_RESUME in gc.c so PosixSignalRegistration cannot overwrite
// the GC's stop-the-world handlers.
#if defined(__APPLE__)
#define CSRT_GC_SIG_SUSPEND SIGUSR1
#define CSRT_GC_SIG_RESUME  SIGXCPU
#else
#define CSRT_GC_SIG_SUSPEND SIGPWR
#define CSRT_GC_SIG_RESUME  SIGXCPU
#endif

static bool is_gc_reserved_signal(int32_t signo) {
    return signo == CSRT_GC_SIG_SUSPEND || signo == CSRT_GC_SIG_RESUME;
}

static void on_signal(int signo) {
    int saved = errno;
    int fd = __atomic_load_n(&s_pipe[1], __ATOMIC_ACQUIRE);
    if (fd >= 0) {
        uint8_t b = (uint8_t)signo;
        ssize_t ignored = write(fd, &b, 1);
        (void)ignored;
    }
    errno = saved;
}

/// The read end of the signal pipe (created once), or -errno.
int32_t csrt_signal_pipe(void) {
    pthread_once(&s_pipe_once, init_signal_pipe);
    int fd = __atomic_load_n(&s_pipe[0], __ATOMIC_ACQUIRE);
    return fd >= 0 ? fd : -s_pipe_err;
}

static pthread_mutex_t s_sig_lock = PTHREAD_MUTEX_INITIALIZER;
static bool s_sig_enabled[NSIG];

static int install_handler(int signo, void (*handler)(int), int flags) {
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_handler = handler;
    sa.sa_flags = flags;
    sigemptyset(&sa.sa_mask);
    return sigaction(signo, &sa, NULL) == 0 ? 0 : errno;
}

/// Routes `signo` to the pipe; 0 or an errno.
int32_t csrt_signal_enable(int32_t signo) {
    if (signo <= 0 || signo >= NSIG || is_gc_reserved_signal(signo)) return EINVAL;
    pthread_mutex_lock(&s_sig_lock);
    int err = install_handler(signo, on_signal, SA_RESTART);
    if (err == 0) s_sig_enabled[signo] = true;
    pthread_mutex_unlock(&s_sig_lock);
    return err;
}

/// The last registration for `signo` went away: its default disposition again.
void csrt_signal_disable(int32_t signo) {
    if (signo <= 0 || signo >= NSIG || is_gc_reserved_signal(signo)) return;
    pthread_mutex_lock(&s_sig_lock);
    s_sig_enabled[signo] = false;
    install_handler(signo, SIG_DFL, 0);
    pthread_mutex_unlock(&s_sig_lock);
}

/// No handler canceled the signal: the default action (termination for SIGINT, SIGTERM, SIGQUIT, SIGHUP; stopping
/// for SIGTSTP, SIGTTIN, SIGTTOU), then back to the handler if still registered and the process goes on.
/// Signals whose default action is to be ignored or to continue (SIGCHLD, SIGCONT, SIGWINCH, SIGURG) have nothing
/// to re-raise, as in .NET's SystemNative_HandleNonCanceledPosixSignal: their disposition is never dropped to
/// SIG_DFL, so no arrival on another thread can be lost in that window. For the others s_sig_lock is held from
/// SIG_DFL through raise() to the reinstall, so a concurrent csrt_signal_enable/disable can neither reroute the
/// re-raised signal back into on_signal nor have its disposition overwritten afterwards; raise() runs no handler
/// under SIG_DFL, so holding the lock cannot deadlock.
void csrt_signal_default(int32_t signo) {
    if (signo <= 0 || signo >= NSIG || is_gc_reserved_signal(signo)) return;
    switch (signo) {
        case SIGCHLD:
        case SIGCONT:
        case SIGWINCH:
        case SIGURG:
            return;
        default:
            break;
    }
    pthread_mutex_lock(&s_sig_lock);
    install_handler(signo, SIG_DFL, 0);
    raise(signo);
    if (s_sig_enabled[signo]) install_handler(signo, on_signal, SA_RESTART);
    pthread_mutex_unlock(&s_sig_lock);
}
#endif
