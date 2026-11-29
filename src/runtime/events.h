// The runtime's events for in-process listeners (events.c; ADR 0024, "Addendum: runtime events"). Every use is behind
// CSRT_EVENTS_ON(...), which is the constant false unless the runtime is compiled with -DCSRT_RUNTIME_EVENTS (EventSourceSupport=true).
#ifndef CSRT_EVENTS_H
#define CSRT_EVENTS_H

#include <stdbool.h>
#include <stdint.h>

// Microsoft-Windows-DotNETRuntime keywords (ClrEtwAll.man) and levels (EventLevel).
#define CSRT_EV_KW_GC 0x1ull
#define CSRT_EV_KW_CONTENTION 0x4000ull
#define CSRT_EV_KW_THREADING 0x10000ull
#define CSRT_EV_LEVEL_INFORMATIONAL 4u
#define CSRT_EV_LEVELS 5
// The provider handle EventPipeInternal.GetProvider answers for Microsoft-Windows-DotNETRuntime, and each runtime event carries.
#define CSRT_EV_RUNTIME_PROVIDER 2

// Event ids (ClrEtwAll.man; the version each payload follows is the one NativeAOT writes).
enum {
    CSRT_EV_GC_START = 1,                 // GCStart_V2
    CSRT_EV_GC_END = 2,                   // GCEnd_V1
    CSRT_EV_GC_RESTART_EE_END = 3,        // GCRestartEEEnd_V1
    CSRT_EV_GC_HEAP_STATS = 4,            // GCHeapStats_V2
    CSRT_EV_GC_RESTART_EE_BEGIN = 7,      // GCRestartEEBegin_V1
    CSRT_EV_GC_SUSPEND_EE_END = 8,        // GCSuspendEEEnd_V1
    CSRT_EV_GC_SUSPEND_EE_BEGIN = 9,      // GCSuspendEEBegin_V1
    CSRT_EV_GC_FINALIZERS_END = 13,       // GCFinalizersEnd_V1
    CSRT_EV_GC_FINALIZERS_BEGIN = 14,     // GCFinalizersBegin_V1
    CSRT_EV_GC_TRIGGERED = 35,            // GCTriggered
    CSRT_EV_TP_WORKER_START = 50,         // ThreadPoolWorkerThreadStart
    CSRT_EV_TP_WORKER_WAIT = 57,          // ThreadPoolWorkerThreadWait
    CSRT_EV_TP_MIN_MAX = 59,              // ThreadPoolMinMaxThreads
    CSRT_EV_CONTENTION_START = 81,        // ContentionStart (version 2)
    CSRT_EV_CONTENTION_LOCK_CREATED = 90, // ContentionLockCreated
    CSRT_EV_CONTENTION_STOP = 91,         // ContentionStop (version 1)
};

#if defined(CSRT_RUNTIME_EVENTS) && !defined(__wasi__)
#define CSRT_HAS_RUNTIME_EVENTS 1
extern uint64_t csrt_ev_keywords[CSRT_EV_LEVELS];
/// Whether some session wants events of these keywords at this level: one relaxed load, so the event points cost a branch when no
/// listener asked for them.
#define CSRT_EVENTS_ON(keywords, level) ((__atomic_load_n(&csrt_ev_keywords[(level) - 1], __ATOMIC_RELAXED) & (keywords)) != 0)

typedef struct { uint8_t bytes[128]; uint32_t length; } CsrtEvPayload;
void csrt_ev_put(CsrtEvPayload* p, const void* v, uint32_t n);
static inline void csrt_ev_u8(CsrtEvPayload* p, uint8_t v) { csrt_ev_put(p, &v, 1); }
static inline void csrt_ev_u16(CsrtEvPayload* p, uint16_t v) { csrt_ev_put(p, &v, 2); }
static inline void csrt_ev_u32(CsrtEvPayload* p, uint32_t v) { csrt_ev_put(p, &v, 4); }
static inline void csrt_ev_u64(CsrtEvPayload* p, uint64_t v) { csrt_ev_put(p, &v, 8); }
static inline void csrt_ev_ptr(CsrtEvPayload* p, uintptr_t v) { csrt_ev_put(p, &v, sizeof v); }
static inline void csrt_ev_f64(CsrtEvPayload* p, double v) { csrt_ev_put(p, &v, 8); }

void csrt_ev_write(uint32_t id, uint64_t keywords, uint32_t level, const void* payload, uint32_t length);
void csrt_ev_write_at(uint32_t id, uint64_t keywords, uint32_t level, const void* payload, uint32_t length, int64_t time_stamp, uint32_t thread_id);
int64_t csrt_ev_timestamp(void);
uint32_t csrt_ev_thread_id(void);
#else
#define CSRT_HAS_RUNTIME_EVENTS 0
#define CSRT_EVENTS_ON(keywords, level) 0
#endif

#endif
