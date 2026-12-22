// The runtime's own events (Microsoft-Windows-DotNETRuntime) for in-process listeners (#455; ADR 0024, "Addendum: runtime events").
//
// .NET delivers them through EventPipe: an EventListener that enables NativeRuntimeEventSource makes CoreLib's EventPipeEventDispatcher
// open an EventPipe session for the runtime provider, and a dispatch thread reads the session's events (EventPipeInternal.GetNextEvent)
// and hands each to NativeRuntimeEventSource.ProcessEvent, which decodes the payload by the event's manifest and calls the listeners.
// csharpc keeps that managed half (the framework's IL) and this is the native half: sessions with a keyword mask, a level and a byte
// budget, each holding a queue of events the collector, the monitors and the thread pool write. The QCalls are csharpc's C# contract
// (corelib/UpstreamTracing.cs, UpstreamEventPipe), which calls the functions below.
//
// Compiled only when the program turns event sources on (EventSourceSupport=true: the driver adds -DCSRT_RUNTIME_EVENTS, so the runtime is
// cached separately); otherwise this file is empty and the event points in gc.c, threads.c and async.c are compiled out, so a default
// build (NativeAOT's default, EventSourceSupport=false) carries none of it. WASI has no threads for the dispatcher: there, too, nothing.
//
// Safety: events are written only by running threads, never while the world is stopped (a stopped thread may hold the queue's lock or
// malloc's): the collector records its events in a fixed buffer during the pause and writes them after resume_world. Payloads are copied
// into the session's own memory; the pointer GetNextEvent hands out stays valid until the next GetNextEvent or Disable of that session.
#define _GNU_SOURCE  // clock_gettime, syscall (as threads.c)
#include "csrt.h"
#include "events.h"

#if defined(CSRT_RUNTIME_EVENTS) && !defined(__wasi__)
#include "csrt_pthread.h"
#include <errno.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#if defined(__linux__)
#include <sys/syscall.h>
#include <unistd.h>
#endif
#ifdef _WIN32
__declspec(dllimport) unsigned long __stdcall GetCurrentThreadId(void);
#endif

/// EventPipeEventInstanceData (CoreLib's EventPipe.cs), sequential layout.
typedef struct {
    intptr_t provider_id;
    uint32_t event_id;
    uint32_t thread_id;
    int64_t time_stamp;
    uint8_t activity_id[16];
    uint8_t child_activity_id[16];
    intptr_t payload;
    uint32_t payload_length;
} EventInstance;

/// EventPipeSessionInfo.
typedef struct {
    int64_t start_time_utc_filetime;
    int64_t start_time_stamp;
    int64_t time_stamp_frequency;
} SessionInfo;

typedef struct Record {
    struct Record* next;
    uint32_t id, thread_id, length;
    int64_t time_stamp;
    uint8_t payload[];
} Record;

enum { MAX_SESSIONS = 8 };

typedef struct {
    uint64_t id;                // 0: free slot
    uint64_t keywords;
    uint32_t level;             // 0 (LogAlways): every level
    uint32_t waiters;           // threads currently inside csrt_ev_wait on this slot (slot cannot be reused while > 0)
    size_t budget, used;        // bytes queued at most / now (events past the budget are dropped, as a full EventPipe buffer drops them)
    Record *head, *tail;
    bool signaled;
    pthread_cond_t ready;       // initialized once via s_sessions_once; never value-overwritten
    SessionInfo info;
} Session;

static pthread_mutex_t s_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_once_t s_sessions_once = PTHREAD_ONCE_INIT;
static Session s_sessions[MAX_SESSIONS];
static uint64_t s_next_id;
// The event csrt_ev_next last handed out on the calling dispatcher thread; kept alive across concurrent
// csrt_ev_session_disable until the dispatcher asks for the next event or waits again.
static _Thread_local Record* tl_current;
uint64_t csrt_ev_keywords[CSRT_EV_LEVELS];  // per level 1..5: the keywords some session wants at that level (read without the lock)

static void init_sessions(void) {
#if defined(__APPLE__) || defined(_WIN32)
    for (int i = 0; i < MAX_SESSIONS; i++) pthread_cond_init(&s_sessions[i].ready, NULL);
#else
    pthread_condattr_t attr;
    pthread_condattr_init(&attr);
    pthread_condattr_setclock(&attr, CLOCK_MONOTONIC);
    for (int i = 0; i < MAX_SESSIONS; i++) pthread_cond_init(&s_sessions[i].ready, &attr);
    pthread_condattr_destroy(&attr);
#endif
}

static int64_t monotonic_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000 + ts.tv_nsec;
}

static uint32_t os_thread_id(void) {
#if defined(__linux__)
    return (uint32_t)syscall(SYS_gettid);
#elif defined(__APPLE__)
    uint64_t id = 0;
    pthread_threadid_np(NULL, &id);
    return (uint32_t)id;
#elif defined(_WIN32)
    return (uint32_t)GetCurrentThreadId();
#else
    return 0;
#endif
}

/// EventPipe's test: a session level of 0 (LogAlways) takes every level, else levels up to it; the keywords must overlap.
static bool session_wants(const Session* s, uint64_t keywords, uint32_t level) {
    return s->id != 0 && (s->keywords & keywords) != 0 && (s->level == 0 || level <= s->level);
}

static void recompute_locked(void) {
    for (uint32_t level = 1; level <= CSRT_EV_LEVELS; level++) {
        uint64_t k = 0;
        for (int i = 0; i < MAX_SESSIONS; i++)
            if (s_sessions[i].id && (s_sessions[i].level == 0 || level <= s_sessions[i].level)) k |= s_sessions[i].keywords;
        __atomic_store_n(&csrt_ev_keywords[level - 1], k, __ATOMIC_RELEASE);
    }
}

static Session* find_locked(uint64_t id) {
    if (id == 0) return NULL;
    for (int i = 0; i < MAX_SESSIONS; i++)
        if (s_sessions[i].id == id) return &s_sessions[i];
    return NULL;
}

uint64_t csrt_ev_session_enable(uint64_t keywords, uint32_t level, uint32_t buffer_mb) {
    pthread_once(&s_sessions_once, init_sessions);
    pthread_mutex_lock(&s_lock);
    Session* s = NULL;
    for (int i = 0; i < MAX_SESSIONS && !s; i++)
        if (s_sessions[i].id == 0 && s_sessions[i].waiters == 0) s = &s_sessions[i];
    if (!s) { pthread_mutex_unlock(&s_lock); return 0; }  // as EventPipe answers past its session limit
    if (++s_next_id == 0) ++s_next_id;
    s->id = s_next_id;
    s->keywords = keywords;
    s->level = level;
    size_t mb = buffer_mb ? (size_t)buffer_mb : 1;
    size_t max_mb = SIZE_MAX >> 20;
    s->budget = (mb > max_mb ? max_mb : mb) << 20;
    s->used = 0;
    s->head = s->tail = NULL;
    s->signaled = false;
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    // FILETIME: 100-ns intervals since 1601-01-01 UTC.
    s->info.start_time_utc_filetime = ((int64_t)now.tv_sec + 11644473600LL) * 10000000 + now.tv_nsec / 100;
    s->info.start_time_stamp = monotonic_ns();
    s->info.time_stamp_frequency = 1000000000;
    recompute_locked();
    uint64_t id = s->id;
    pthread_mutex_unlock(&s_lock);
    return id;
}

void csrt_ev_session_disable(uint64_t id) {
    pthread_once(&s_sessions_once, init_sessions);
    pthread_mutex_lock(&s_lock);
    Session* s = find_locked(id);
    if (s) {
        for (Record* r = s->head; r;) { Record* next = r->next; free(r); r = next; }
        s->id = 0;
        s->head = s->tail = NULL;
        s->used = 0;
        s->signaled = false;
        pthread_cond_broadcast(&s->ready);
        recompute_locked();
    }
    pthread_mutex_unlock(&s_lock);
}

int32_t csrt_ev_session_info(uint64_t id, void* out) {
    pthread_mutex_lock(&s_lock);
    Session* s = find_locked(id);
    if (s && out) memcpy(out, &s->info, sizeof s->info);
    pthread_mutex_unlock(&s_lock);
    return s != NULL;  // (int32_t: a 0/1 the C# contract's [DllImport] reads as an int)
}

int32_t csrt_ev_next(uint64_t id, void* out) {
    free(tl_current);
    tl_current = NULL;
    pthread_mutex_lock(&s_lock);
    Session* s = find_locked(id);
    Record* r = s ? s->head : NULL;
    if (r) {
        s->head = r->next;
        if (!s->head) s->tail = NULL;
        s->used -= sizeof *r + r->length;
    }
    pthread_mutex_unlock(&s_lock);
    if (r) {
        tl_current = r;
        EventInstance* e = out;
        memset(e, 0, sizeof *e);
        e->provider_id = CSRT_EV_RUNTIME_PROVIDER;
        e->event_id = r->id;
        e->thread_id = r->thread_id;
        e->time_stamp = r->time_stamp;
        e->payload = (intptr_t)r->payload;
        e->payload_length = r->length;
    }
    return r != NULL;
}

int32_t csrt_ev_wait(uint64_t id, int32_t timeout_ms) {
    free(tl_current);
    tl_current = NULL;
    pthread_once(&s_sessions_once, init_sessions);
    pthread_mutex_lock(&s_lock);
    Session* s = find_locked(id);
    bool woke = false;
    if (s) {
        s->waiters++;
        int64_t deadline_ns = timeout_ms >= 0 ? monotonic_ns() + (int64_t)timeout_ms * 1000000LL : 0;
        while (s->id == id && !s->head && !s->signaled) {
            if (timeout_ms < 0) {
                pthread_cond_wait(&s->ready, &s_lock);
            } else {
                int64_t rem_ns = deadline_ns - monotonic_ns();
                if (rem_ns <= 0) break;
#if defined(__APPLE__) || defined(_WIN32)
                struct timespec rel = { (time_t)(rem_ns / 1000000000LL), (long)(rem_ns % 1000000000LL) };
                int rc = pthread_cond_timedwait_relative_np(&s->ready, &s_lock, &rel);
#else
                struct timespec abs_ts = { (time_t)(deadline_ns / 1000000000LL), (long)(deadline_ns % 1000000000LL) };
                int rc = pthread_cond_timedwait(&s->ready, &s_lock, &abs_ts);
#endif
                if (rc == ETIMEDOUT) break;
            }
        }
        s->waiters--;
        if (s->id == id) {
            woke = s->head != NULL || s->signaled;
            s->signaled = false;
        }
    }
    pthread_mutex_unlock(&s_lock);
    return woke;
}

void csrt_ev_signal(uint64_t id) {
    pthread_mutex_lock(&s_lock);
    Session* s = find_locked(id);
    if (s) { s->signaled = true; pthread_cond_broadcast(&s->ready); }
    pthread_mutex_unlock(&s_lock);
}

int64_t csrt_ev_timestamp(void) { return monotonic_ns(); }

void csrt_ev_write_at(uint32_t id, uint64_t keywords, uint32_t level, const void* payload, uint32_t length, int64_t time_stamp, uint32_t thread_id) {
    pthread_mutex_lock(&s_lock);
    for (int i = 0; i < MAX_SESSIONS; i++) {
        Session* s = &s_sessions[i];
        if (!session_wants(s, keywords, level)
            || length > s->budget
            || sizeof(Record) > s->budget - length
            || s->used > s->budget - sizeof(Record) - length) continue;
        Record* r = malloc(sizeof *r + length);
        if (!r) continue;
        r->next = NULL;
        r->id = id;
        r->thread_id = thread_id;
        r->length = length;
        r->time_stamp = time_stamp;
        if (length) memcpy(r->payload, payload, length);
        if (s->tail) s->tail->next = r; else s->head = r;
        s->tail = r;
        s->used += sizeof *r + length;
        pthread_cond_broadcast(&s->ready);
    }
    pthread_mutex_unlock(&s_lock);
}

void csrt_ev_write(uint32_t id, uint64_t keywords, uint32_t level, const void* payload, uint32_t length) {
    csrt_ev_write_at(id, keywords, level, payload, length, monotonic_ns(), os_thread_id());
}

uint32_t csrt_ev_thread_id(void) { return os_thread_id(); }

// ---- Payload building: little-endian fields packed without padding, as EventPipe serializes a template ----

void csrt_ev_put(CsrtEvPayload* p, const void* v, uint32_t n) {
    if (p->length + n > sizeof p->bytes) return;
    memcpy(p->bytes + p->length, v, n);
    p->length += n;
}

#endif

#if defined(__wasi__)
// WASI: no session ever exists (one thread cannot run EventPipe's dispatcher; corelib/UpstreamTracing.cs answers Enable with 0 there). These
// exist so the contract's P/Invokes link where csharpc does not fold them away (-O0): each answers "no session", and nothing waits.
#include <stdint.h>
uint64_t csrt_ev_session_enable(uint64_t keywords, uint32_t level, uint32_t buffer_mb) { (void)keywords; (void)level; (void)buffer_mb; return 0; }
void csrt_ev_session_disable(uint64_t id) { (void)id; }
int32_t csrt_ev_session_info(uint64_t id, void* out) { (void)id; (void)out; return 0; }
int32_t csrt_ev_next(uint64_t id, void* out) { (void)id; (void)out; return 0; }
int32_t csrt_ev_wait(uint64_t id, int32_t timeout_ms) { (void)id; (void)timeout_ms; return 0; }
void csrt_ev_signal(uint64_t id) { (void)id; }
#endif
