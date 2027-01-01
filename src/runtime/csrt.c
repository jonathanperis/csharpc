// csrt — the csharpc bootstrap runtime. See csrt.h for the ABI contract.
#define _POSIX_C_SOURCE 200809L
#include "csrt.h"
#include "gc.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static csrt_String* string_to_string(void* self) { return self; }

const csrt_BuiltinMethodTable csrt_Object_MT = {
    { NULL, "System.Object", sizeof(csrt_Object), 0 },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};
const csrt_BuiltinMethodTable csrt_String_MT = {
    { &csrt_Object_MT.header, "System.String", 0, CSRT_MT_NO_REFERENCES },
    // GetHashCode through object (Dictionary<object, ...>, HashSet<object>) must hash the contents, like Equals.
    { (void*)string_to_string, (void*)csrt_string_equals, (void*)csrt_string_get_hash_code },
};
// Untagged arrays (made by the runtime): references of unknown element type, or no references.
const csrt_ArrayMethodTable csrt_Array_MT = {
    { &csrt_Object_MT.header, "System.Array", 0, CSRT_MT_REFERENCE_ELEMENTS },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
    NULL,
};
const csrt_ArrayMethodTable csrt_PrimitiveArray_MT = {
    { &csrt_Object_MT.header, "System.Array", 0, CSRT_MT_NO_REFERENCES },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
    NULL,
};
const csrt_BuiltinMethodTable csrt_ValueType_MT = {
    { &csrt_Object_MT.header, "System.ValueType", 0, CSRT_MT_ABSTRACT },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};
const csrt_BuiltinMethodTable csrt_Enum_MT = {
    { &csrt_ValueType_MT.header, "System.Enum", 0, CSRT_MT_ABSTRACT },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};
// Delegate instances carry their own type's table (base System.Object, ModuleCodeGen.DelegateMethodTable),
// flagged CSRT_MT_DELEGATE, which generated code tests for `is Delegate`; these two only name the target
// type when such a cast fails (FunctionCodeGen.IsInst / CastClass).
const csrt_BuiltinMethodTable csrt_Delegate_MT = {
    { &csrt_Object_MT.header, "System.Delegate", 0, CSRT_MT_ABSTRACT },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};
const csrt_BuiltinMethodTable csrt_MulticastDelegate_MT = {
    { &csrt_Delegate_MT.header, "System.MulticastDelegate", 0, CSRT_MT_ABSTRACT },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};

#ifdef CSRT_PAGE_ALIGNED_SEGMENTS
// Separate code without 64 KiB of file padding (Linux AArch64, --hardening default; see
// Hardening.LinkFlags). Two empty, page-aligned sections that the linker places first in .text
// and first in the writable segment (the TLS initialization image leads it): code then starts and
// ends on 4 KiB file pages of its own, while the segments stay congruent modulo 64 KiB.
__attribute__((section(".text.csrt_code_start"), aligned(4096), used, retain, visibility("hidden")))
const char csrt_code_start[0];
__attribute__((section(".tdata.csrt_data_start"), aligned(4096), used, retain, visibility("hidden")))
_Thread_local char csrt_data_start[0];
#endif

static int s_argc;
static char** s_argv;
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#include <windows.h>
// The UCRT's wmain-style parsing of the UTF-16 command line (what .NET's host sees as argv).
int __cdecl _configure_wide_argv(int mode);
static wchar_t** s_wargv;
static bool s_hosted_args_set;
csrt_String* csrt_string_new_from_utf16(const uint16_t* chars, int32_t length);
#endif
#ifdef __wasi__
#include <unistd.h>
#endif
#if !defined(_WIN32) && !defined(__wasi__)
#include <errno.h>
#include <signal.h>
#include <unistd.h>
#endif

// ---------------------------------------------------------------------------------------------
// Output buffering. .NET's Console.Out autoflushes: every Write/WriteLine call reaches the file
// descriptor before it returns (a reader of the pipe sees it at once, a killed process loses
// nothing). One call is assembled in this buffer and flushed at its end (csrt_console_newline,
// csrt_console_flush after a Write), so it costs one write(2) as in .NET, not one per character.
// ---------------------------------------------------------------------------------------------
static char s_stdout_buffer[1 << 16];

#if !defined(__wasi__)
bool csrt_runtime_hosted;
#endif

static void init_runtime(int argc, char** argv, bool hosted) {
#if !defined(__wasi__)
    csrt_runtime_hosted = hosted;
#endif
#ifdef _WIN32
    s_hosted_args_set = hosted && argc >= 0;
#endif
    if (argc < 0) {
        argc = 0;
        argv = NULL;
    }
    s_argc = argc;
    s_argv = argv;
#ifdef _WIN32
    if (!hosted) {
        // Raw bytes on the standard streams: .NET writes "\r\n" itself where it means a line break
        // (Environment.NewLine) and a bare "\n" where the program wrote one, and reads input unchanged.
        // Hosted code leaves the host CRT's streams untouched and uses WriteFile/ReadFile directly.
        _setmode(0, _O_BINARY);
        _setmode(1, _O_BINARY);
        _setmode(2, _O_BINARY);
        if (_configure_wide_argv(1 /* _crt_argv_unexpanded_arguments */) == 0) {
            s_argc = *__p___argc();
            s_wargv = *__p___wargv();
        }
    }
#endif
#ifdef __wasi__
    // WASI has no current directory of its own (wasi-libc starts at "/"). Follow the caller's when the
    // runtime passes $PWD and preopens it (tests/wasm-run.sh), so relative paths mean what they do natively.
    const char* pwd = getenv("PWD");
    if (pwd && pwd[0] == '/') (void)chdir(pwd);
#endif
    csrt_gc_init();
    csrt_string_hash_init();
    // A host's stdout is the host's (NativeLib, --splitinit): it may have written to it already, and setvbuf is only valid
    // before the first operation on a stream. Console writes flush at the end of each call either way.
    if (!hosted) setvbuf(stdout, s_stdout_buffer, _IOFBF, sizeof s_stdout_buffer);
#if !defined(_WIN32) && !defined(__wasi__)
    // .NET ignores SIGPIPE (CoreCLR's PAL and NativeAOT both do): writing to a closed pipe or socket fails
    // with EPIPE, which the console drops, instead of killing the process (`app | head -1`). Children
    // inherit the ignored disposition, as from .NET, whose Process.Start resets only handlers it installed.
    signal(SIGPIPE, SIG_IGN);
#endif
}

void csrt_init(int argc, char** argv) { init_runtime(argc, argv, false); }

// ---------------------------------------------------------------------------------------------
// Hosted runtime (docs/04-runtime.md, "Native hosting"): a library (NativeLib) or a program whose `main` is the host's
// (--splitinit) initializes on the first call that needs it, as NativeAOT's reverse P/Invoke prolog does: every
// [UnmanagedCallersOnly(EntryPoint)] export, and __managed__Main, call csharpc.runtime.init (generated), which checks `state`
// and calls this only until the initialization (`body`: csrt_init_hosted, the type registrations, static and module
// initializers) has run. Thread-safe: a second thread waits for the first; the initializing thread itself goes on if an
// initializer calls back into an export (the runtime is already usable then, as in .NET).
// argc < 0: an export came first, so a hosted library has no argv of its own yet (Unix: empty; Windows: GetCommandLineW).
// On --splitinit, __managed__Main supplies its own (argc, argv) via csrt_set_args.
// ---------------------------------------------------------------------------------------------

void csrt_init_hosted(int argc, char** argv) { init_runtime(argc, argv, true); }

#if !defined(__wasi__)
typedef struct InitNode { int32_t* state; pthread_t thread; struct InitNode* next; } InitNode;
static pthread_mutex_t s_init_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_init_cond = PTHREAD_COND_INITIALIZER;
static InitNode* s_init_active;

static void init_node_cleanup(InitNode** slot) {
    InitNode* node = *slot;
    pthread_mutex_lock(&s_init_lock);
    for (InitNode** pp = &s_init_active; *pp; pp = &(*pp)->next) {
        if (*pp == node) { *pp = node->next; break; }
    }
    // Always transition to 2 (even on unwind) so partially-initialized runtime/module state never re-runs.
    __atomic_store_n(node->state, 2, __ATOMIC_RELEASE);
    pthread_cond_broadcast(&s_init_cond);
    pthread_mutex_unlock(&s_init_lock);
}

void csrt_init_once(int32_t* state, void (*body)(int, char**), int argc, char** argv) {
    if (__atomic_load_n(state, __ATOMIC_ACQUIRE) == 2) return;
    pthread_mutex_lock(&s_init_lock);
    for (;;) {
        int32_t s = __atomic_load_n(state, __ATOMIC_ACQUIRE);
        if (s == 2) { pthread_mutex_unlock(&s_init_lock); return; }
        if (s == 1) {
            pthread_t self = pthread_self();
            for (InitNode* n = s_init_active; n; n = n->next) {
                if (n->state == state && pthread_equal(n->thread, self)) {
                    pthread_mutex_unlock(&s_init_lock);
                    return;  // re-entered by an initializer
                }
            }
            pthread_cond_wait(&s_init_cond, &s_init_lock);
            continue;
        }
        break;
    }
    InitNode node = { state, pthread_self(), s_init_active };
    s_init_active = &node;
    __atomic_store_n(state, 1, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&s_init_lock);
    {
        __attribute__((cleanup(init_node_cleanup))) InitNode* active_node = &node;
        (void)active_node;
        body(argc, argv);
    }
}
#else
void csrt_init_once(int32_t* state, void (*body)(int, char**), int argc, char** argv) {
    if (*state != 0) return;
    *state = 1;
    body(argc, argv);
    *state = 2;
}
#endif

void csrt_threads_wait_foreground(void);

// AppDomain.ProcessExit: the corelib's AppDomain registers its first handler here and exports csrt_process_exit_raise
// (RuntimeExport, triggered by the register call); programs that never subscribe link the empty fallback. Raised once, at
// the end of Main (after the foreground threads) or in Environment.Exit, before the output is flushed; not on a crash.
__attribute__((weak)) void csrt_process_exit_raise(void) {}
static int s_process_exit_registered, s_process_exit_raised;
void csrt_process_exit_register(void) { __atomic_store_n(&s_process_exit_registered, 1, __ATOMIC_RELEASE); }
static void process_exit_raise_once(void) {
    if (!__atomic_load_n(&s_process_exit_registered, __ATOMIC_ACQUIRE)) return;
    if (__atomic_exchange_n(&s_process_exit_raised, 1, __ATOMIC_ACQ_REL)) return;
    csrt_process_exit_raise();
}

void csrt_shutdown(void) {
    csrt_threads_wait_foreground();  // like .NET: the process outlives Main while foreground threads run
    process_exit_raise_once();
    fflush(stdout);
    csrt_gc_shutdown();
}

// __managed__Main (--splitinit) returns to the host's main, which may call exports afterwards (NativeAOT runs them too):
// the end of Main without stopping the collector.
void csrt_shutdown_hosted(void) {
    csrt_threads_wait_foreground();
    process_exit_raise_once();
}

// __managed__Main's arguments are the program's even when an export initialized the runtime first (NativeAOT's too).
void csrt_set_args(int argc, char** argv) {
    s_argc = argc;
    s_argv = argv;
#ifdef _WIN32
    s_wargv = NULL;
    s_hosted_args_set = true;
#endif
}

// ---------------------------------------------------------------------------------------------
// Allocation
// ---------------------------------------------------------------------------------------------
// Allocation failure is a catchable OutOfMemoryException, as in .NET (eh.c).
CSRT_THROWS static void out_of_memory(void) { csrt_throw_out_of_memory(NULL); }

void* csrt_alloc(const csrt_MethodTable* mt, int64_t size) {
    if (size < 0 || (uint64_t)size > SIZE_MAX) { out_of_memory(); return NULL; }
    csrt_Object* obj = csrt_gc_alloc((size_t)size);
    if (!obj) { out_of_memory(); return NULL; }
    obj->mt = mt;
    return obj;
}

/// Fills the vtable / interface slots the compiler pruned because no emitted code dispatches through
/// them (ModuleCodeGen.VTables.cs): reaching one is a compiler bug, so fail loudly.
_Noreturn void csrt_pruned_virtual(void) {
    fputs("csharpc internal error: call through a pruned virtual slot\n", stderr);
    fflush(stderr);
    abort();
}

/// Environment.FailFast: "Process terminated. <message>" on stderr (UTF-8), then abort (SIGABRT).
/// `message` is NUL-terminated UTF-16 (the corelib passes a string with CharSet.Unicode).
_Noreturn void csrt_fail_fast(const uint16_t* message) {
    fputs("Process terminated. ", stderr);
    for (const uint16_t* p = message; p && *p; p++) {
        uint32_t c = *p;
        if (c >= 0xD800 && c <= 0xDBFF && p[1] >= 0xDC00 && p[1] <= 0xDFFF) { c = 0x10000 + ((c - 0xD800) << 10) + (p[1] - 0xDC00); p++; }
        if (c < 0x80) fputc((int)c, stderr);
        else if (c < 0x800) { fputc((int)(0xC0 | (c >> 6)), stderr); fputc((int)(0x80 | (c & 0x3F)), stderr); }
        else if (c < 0x10000) { fputc((int)(0xE0 | (c >> 12)), stderr); fputc((int)(0x80 | ((c >> 6) & 0x3F)), stderr); fputc((int)(0x80 | (c & 0x3F)), stderr); }
        else { fputc((int)(0xF0 | (c >> 18)), stderr); fputc((int)(0x80 | ((c >> 12) & 0x3F)), stderr); fputc((int)(0x80 | ((c >> 6) & 0x3F)), stderr); fputc((int)(0x80 | (c & 0x3F)), stderr); }
    }
    fputc('\n', stderr);
    fflush(stderr);
    abort();
}

/// Optional runtime hook invoked after object.MemberwiseClone() copies fields, before re-registering
/// finalizers (threads.c installs it on first WaitHandle/event creation so clones refcount native state).
void (*csrt_on_memberwise_clone)(const void* src, void* copy);

/// object.MemberwiseClone(): a new instance of the same type with the fields copied.
void* csrt_object_memberwise_clone(void* obj) {
    if (!obj) { csrt_throw_null_reference(); return NULL; }
    const csrt_MethodTable* mt = ((csrt_Object*)obj)->mt;
    if (mt == &csrt_String_MT.header) {
        // Deliberately not CoreCLR's result. It allocates the clone by the string type's base size (the header and
        // one char) yet keeps the source's length, so the clone of "hello" reads back as 'h' followed by whatever lies
        // past its allocation (.NET 11: "h\0\0\0\0", Equals false): an out-of-bounds access, not a behavior a program
        // can rely on. csharpc copies every char: the same length and contents, a distinct object, nothing accessed
        // out of bounds. Security outranks parity here (AGENTS.md: security, speed, size).
        const csrt_String* s = (const csrt_String*)obj;
        csrt_String* copy = csrt_string_alloc_checked(s->length);
        if (!copy) return NULL;
        if (s->length > 0) memcpy(copy->chars, s->chars, (size_t)s->length * sizeof(uint16_t));
        return copy;
    }
    if (mt->flags & CSRT_MT_MDARRAY) {
        const csrt_MdArray* a = (const csrt_MdArray*)obj;
        size_t header = CSRT_MDARRAY_HEADER(mt);
        size_t elem_bytes = 0, total = 0;
        if (a->length < 0
            || __builtin_mul_overflow((size_t)a->length, (size_t)mt->instance_size, &elem_bytes)
            || __builtin_add_overflow(header, elem_bytes, &total)
            || total > (size_t)INT64_MAX) {
            out_of_memory();
            return NULL;
        }
        csrt_Object* copy = csrt_alloc(mt, (int64_t)total);
        if (!copy) return NULL;
        bool has_refs = !(mt->flags & CSRT_MT_NO_REFERENCES);
        if (has_refs) CSRT_DIRTY_BEFORE(copy, total);
        memcpy((char*)copy + sizeof(csrt_Object), (const char*)obj + sizeof(csrt_Object), total - sizeof(csrt_Object));
        if (has_refs) CSRT_DIRTY_AFTER(copy, total);
        return copy;
    }
    if (mt->instance_size < sizeof(csrt_Object)) {
        if ((mt->base == &csrt_Array_MT.header || mt == &csrt_Array_MT.header || mt == &csrt_PrimitiveArray_MT.header)
            && mt->reserved > 0) {
            const csrt_Array* a = (const csrt_Array*)obj;
            size_t elem_bytes = 0, total = 0;
            if (a->length < 0
                || __builtin_mul_overflow((size_t)a->length, (size_t)mt->reserved, &elem_bytes)
                || __builtin_add_overflow(sizeof(csrt_Array), elem_bytes, &total)
                || total > (size_t)INT64_MAX) {
                out_of_memory();
                return NULL;
            }
            csrt_Object* copy = csrt_alloc(mt, (int64_t)total);
            if (!copy) return NULL;
            bool has_refs = !(mt->flags & CSRT_MT_NO_REFERENCES);
            if (has_refs) CSRT_DIRTY_BEFORE(copy, total);
            memcpy((char*)copy + sizeof(csrt_Object), (const char*)obj + sizeof(csrt_Object), total - sizeof(csrt_Object));
            if (has_refs) CSRT_DIRTY_AFTER(copy, total);
            return copy;
        }
        return csrt_alloc(mt, sizeof(csrt_Object));
    }
    csrt_Object* copy = csrt_alloc(mt, mt->instance_size);
    if (!copy) return NULL;
    if (mt->instance_size > sizeof(csrt_Object)) {
        size_t payload = mt->instance_size - sizeof(csrt_Object);
        bool has_refs = !(mt->flags & CSRT_MT_NO_REFERENCES);
        if (has_refs) CSRT_DIRTY_BEFORE((char*)copy + sizeof(csrt_Object), payload);
        memcpy((char*)copy + sizeof(csrt_Object), (const char*)obj + sizeof(csrt_Object), payload);
        if (has_refs) CSRT_DIRTY_AFTER((char*)copy + sizeof(csrt_Object), payload);
    }
    void (*hook)(const void*, void*) = __atomic_load_n(&csrt_on_memberwise_clone, __ATOMIC_ACQUIRE);
    if (hook) hook(obj, copy);
    csrt_gc_reregister_finalizer(copy);  // a clone of an object with a finalizer has one too (gc.c)
    return copy;
}

void* csrt_alloc_noclear(const csrt_MethodTable* mt, int64_t size) {
    if (size < 0 || (uint64_t)size > SIZE_MAX) { out_of_memory(); return NULL; }
    csrt_Object* obj = (mt->flags & CSRT_MT_NO_REFERENCES)
        ? csrt_gc_alloc_noclear((size_t)size)
        : csrt_gc_alloc((size_t)size);
    if (!obj) { out_of_memory(); return NULL; }
    obj->mt = mt;
    return obj;
}

static inline csrt_Array* new_array(const csrt_MethodTable* mt, int64_t element_size, int64_t length, bool clear) {
    // .NET: negative or > int.MaxValue lengths overflow; > Array.MaxLength is OutOfMemoryException.
    if (length < 0 || length > INT32_MAX) { csrt_throw_overflow(); return NULL; }
    if (length > CSRT_MAX_ARRAY_LENGTH) { csrt_throw_out_of_memory("Array dimensions exceeded supported range."); return NULL; }
    // Guard against 32-bit size_t truncation/wrap (wasm32) and signed element_size * length overflow.
    if (element_size < 0) { out_of_memory(); return NULL; }
    size_t elem_size = (size_t)element_size;
    if ((int64_t)elem_size != element_size
        || (elem_size > 0 && (size_t)length > (SIZE_MAX - sizeof(csrt_Array)) / elem_size)) {
        out_of_memory();
        return NULL;
    }
    size_t size = sizeof(csrt_Array) + elem_size * (size_t)length;
    csrt_Array* arr = clear ? csrt_gc_alloc(size) : csrt_gc_alloc_noclear(size);
    if (!arr) { out_of_memory(); return NULL; }
    arr->length = length;
    // Publish length before mt so concurrent GC scanning sees a valid bound once mt is non-null.
    __atomic_store_n(&arr->mt, mt, __ATOMIC_RELEASE);
    return arr;
}

csrt_Array* csrt_new_array(int64_t element_size, int64_t length) {
    return new_array(&csrt_Array_MT.header, element_size, length, true);
}

csrt_Array* csrt_new_array_primitive(int64_t element_size, int64_t length) {
    return new_array(&csrt_PrimitiveArray_MT.header, element_size, length, true);
}

__attribute__((noinline)) csrt_Array* csrt_new_array_primitive_noclear(int64_t element_size, int64_t length) {
    return new_array(&csrt_PrimitiveArray_MT.header, element_size, length, false);
}

/// string.Empty: the one empty string (#492). .NET's string constructors, Concat and span ToString return it for no characters
/// (other operations, Replace for one, make a new empty string), and compiled code's "" literal and string.Empty are this object
/// (ModuleCodeGen.StringLiteral). Outside the GC heap, like the literals.
const struct __attribute__((aligned(8))) { const csrt_MethodTable* mt; int32_t length; uint16_t chars[1]; } csrt_string_empty = { &csrt_String_MT.header, 0, { 0 } };
#define EMPTY_STRING ((csrt_String*)&csrt_string_empty)
csrt_String* csrt_string_empty_object(void) { return EMPTY_STRING; }

__attribute__((noinline, cold)) csrt_String* csrt_str_pool_materialize(const csrt_StringPool* pool, uint32_t id) {
    if (!pool || id >= pool->entry_count) abort();
    csrt_String* cached = __atomic_load_n(&pool->cache[id], __ATOMIC_ACQUIRE);
    if (cached) return cached;

    if (pool->override_count > 0 && pool->overrides) {
        uint32_t lo = 0, hi = pool->override_count;
        while (lo < hi) {
            uint32_t mid = lo + (hi - lo) / 2;
            uint32_t oid = pool->overrides[mid].id;
            if (oid == id) {
                csrt_String* str = pool->overrides[mid].str;
                csrt_String* expected = NULL;
                __atomic_compare_exchange_n(&pool->cache[id], &expected, str, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
                return str;
            }
            if (oid < id) lo = mid + 1;
            else hi = mid;
        }
    }

    csrt_StringPoolEntry entry = pool->entries[id];
    uint32_t chunk_idx = entry.packed >> 16;
    uint32_t offset = entry.packed & 0x7FFFu;
    bool is_utf16 = (entry.packed & 0x8000u) != 0;
    uint32_t len = entry.length;
    if (chunk_idx >= pool->chunk_count || len > (uint32_t)CSRT_MAX_STRING_LENGTH) abort();
    const csrt_StringPoolChunk* chunk = &pool->chunks[chunk_idx];
    size_t byte_len = is_utf16 ? (size_t)len * 2u : (size_t)len;
    if ((size_t)offset > (size_t)chunk->uncomp_size || byte_len > (size_t)chunk->uncomp_size - (size_t)offset) abort();

    const uint8_t* src;
    uint8_t* temp_buf = NULL;
    if (offset == 0 && byte_len == (size_t)chunk->uncomp_size) {
        // Dedicated single-string chunk (e.g. large resource blob): free the inflated raw bytes after building csrt_String.
        temp_buf = malloc(byte_len ? byte_len : 1);
        if (!temp_buf) abort();
        if (!csrt_inflate(pool->data + chunk->comp_offset, chunk->comp_size, temp_buf, chunk->uncomp_size)) abort();
        src = temp_buf;
    } else {
        uint8_t* chunk_buf = __atomic_load_n(&pool->chunk_cache[chunk_idx], __ATOMIC_ACQUIRE);
        if (!chunk_buf) {
            uint8_t* buf = malloc(chunk->uncomp_size ? chunk->uncomp_size : 1);
            if (!buf) abort();
            if (!csrt_inflate(pool->data + chunk->comp_offset, chunk->comp_size, buf, chunk->uncomp_size)) abort();
            uint8_t* expected_buf = NULL;
            if (!__atomic_compare_exchange_n(&pool->chunk_cache[chunk_idx], &expected_buf, buf, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
                free(buf);
                chunk_buf = expected_buf;
            } else {
                chunk_buf = buf;
            }
        }
        src = chunk_buf + offset;
    }

    csrt_String* s = malloc(csrt_string_bytes((size_t)len));
    if (!s) abort();
    s->mt = &csrt_String_MT.header;
    s->length = (int32_t)len;
    if (is_utf16) {
        if (byte_len > 0) memcpy(s->chars, src, byte_len);
    } else {
        for (uint32_t i = 0; i < len; i++) s->chars[i] = src[i];
    }
    s->chars[len] = 0;
    if (temp_buf) free(temp_buf);

    csrt_String* expected = NULL;
    if (!__atomic_compare_exchange_n(&pool->cache[id], &expected, s, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(s);
        return expected;
    }
    return s;
}

static inline bool ptr_in_string(const csrt_String* s, uintptr_t p) {
    if (!s || s->length < 0) return false;
    uintptr_t start = (uintptr_t)s->chars;
    uintptr_t end = start + (size_t)(uint32_t)s->length * sizeof(uint16_t);
    return p >= start && p <= end && ((p - start) & 1u) == 0;
}

/// Finds the non-GC constant or materialized-pool string containing `data` (including the trailing
/// NUL position for zero-length end slices). Returns NULL when `data` is not inside any known string.
void* csrt_find_constant_string(const csrt_ConstantStrings* desc, const void* data) {
    if (!data) return NULL;
    uintptr_t p = (uintptr_t)data;
    if (ptr_in_string(EMPTY_STRING, p)) return (void*)EMPTY_STRING;
    if (!desc) return NULL;
    for (uint32_t i = 0; i < desc->static_count; i++) {
        const csrt_String* s = desc->static_strings[i];
        if (ptr_in_string(s, p)) return (void*)s;
    }
    const csrt_StringPool* pool = desc->string_pool;
    if (pool && pool->cache) {
        for (uint32_t i = 0; i < pool->entry_count; i++) {
            const csrt_String* s = __atomic_load_n(&pool->cache[i], __ATOMIC_ACQUIRE);
            if (ptr_in_string(s, p)) return (void*)s;
        }
    }
    return NULL;
}

const char* (*csrt_mt_name_resolver)(uint32_t id) = NULL;
static const csrt_MtNamePool* s_mt_name_pool;

__attribute__((noinline, cold)) static const char* mt_name_resolve(uint32_t id) {
    const csrt_MtNamePool* pool = s_mt_name_pool;
    if (!pool || id >= pool->entry_count) abort();
    uint32_t packed = pool->entries[id];
    uint32_t chunk_idx = packed >> 15;
    uint32_t offset = packed & 0x7FFFu;
    if (chunk_idx >= pool->chunk_count) abort();
    const csrt_StringPoolChunk* chunk = &pool->chunks[chunk_idx];
    if (offset >= chunk->uncomp_size) abort();
    uint8_t* chunk_buf = __atomic_load_n(&pool->chunk_cache[chunk_idx], __ATOMIC_ACQUIRE);
    if (!chunk_buf) {
        uint8_t* buf = malloc(chunk->uncomp_size ? chunk->uncomp_size : 1);
        if (!buf) abort();
        if (!csrt_inflate(pool->data + chunk->comp_offset, chunk->comp_size, buf, chunk->uncomp_size)) abort();
        if (chunk->uncomp_size == 0 || buf[chunk->uncomp_size - 1] != '\0') abort();
        uint8_t* expected_buf = NULL;
        if (!__atomic_compare_exchange_n(&pool->chunk_cache[chunk_idx], &expected_buf, buf, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            free(buf);
            chunk_buf = expected_buf;
        } else {
            chunk_buf = buf;
        }
    }
    return (const char*)(chunk_buf + offset);
}

void csrt_mt_name_init(const csrt_MtNamePool* pool) {
    s_mt_name_pool = pool;
    csrt_mt_name_resolver = mt_name_resolve;
}

/// Every runtime string allocation goes through here. Lengths are 64-bit so callers can pass sums
/// (a + b, count * n) without wrapping; anything above the CLR limit is an OutOfMemoryException.
csrt_String* csrt_string_alloc_checked(int64_t length) {
    if (length < 0 || length > CSRT_MAX_STRING_LENGTH) out_of_memory();
    // Not zeroed: every caller writes all `length` chars, and the GC never scans strings. The char after the last one is
    // the terminator .NET guarantees (`fixed (char* p = s)` and native code reading wide strings rely on it).
    csrt_String* s = csrt_gc_alloc_noclear(csrt_string_bytes((size_t)length));
    if (!s) out_of_memory();
    s->mt = &csrt_String_MT.header;
    s->length = (int32_t)length;
    s->chars[length] = 0;
    return s;
}

/// Same limit check, zero-filled (for callers that may not write every char).
csrt_String* csrt_string_alloc_zeroed(int64_t length) {
    if (length < 0 || length > CSRT_MAX_STRING_LENGTH) out_of_memory();
    csrt_String* s = csrt_gc_alloc(csrt_string_bytes((size_t)length));
    if (!s) out_of_memory();
    s->mt = &csrt_String_MT.header;
    s->length = (int32_t)length;
    return s;
}

static csrt_String* string_alloc(int64_t length) { return csrt_string_alloc_checked(length); }

static csrt_String* string_from_ascii(const char* text) {
    int32_t n = (int32_t)strlen(text);
    csrt_String* s = string_alloc(n);
    for (int32_t i = 0; i < n; i++) s->chars[i] = (uint8_t)text[i];
    return s;
}

/// Decodes one UTF-8 sequence at p[0..n) (n >= 1) the way .NET's UTF8Encoding does: well-formed
/// sequences only (no overlongs, surrogates or > U+10FFFF); an ill-formed one becomes U+FFFD and
/// consumes just its maximal valid prefix (Unicode "substitution of maximal subparts"). Never reads
/// past p + n — input may come from stdin, files or argv.
static uint32_t utf8_decode_one(const unsigned char* p, size_t n, size_t* consumed) {
    unsigned char c = p[0];
    if (c < 0x80) { *consumed = 1; return c; }
    size_t need;
    uint32_t cp;
    unsigned char lo = 0x80, hi = 0xBF;  // allowed range of the *first* continuation byte
    if (c >= 0xC2 && c <= 0xDF) { need = 1; cp = c & 0x1Fu; }
    else if (c >= 0xE0 && c <= 0xEF) {
        need = 2; cp = c & 0x0Fu;
        if (c == 0xE0) lo = 0xA0;        // no overlongs
        else if (c == 0xED) hi = 0x9F;   // no surrogates
    } else if (c >= 0xF0 && c <= 0xF4) {
        need = 3; cp = c & 0x07u;
        if (c == 0xF0) lo = 0x90;        // no overlongs
        else if (c == 0xF4) hi = 0x8F;   // <= U+10FFFF
    } else { *consumed = 1; return 0xFFFD; }  // continuation byte or invalid lead (C0, C1, F5..FF)
    size_t i = 1;
    for (; i <= need; i++) {
        if (i >= n) break;
        unsigned char b = p[i];
        if (b < (i == 1 ? lo : 0x80) || b > (i == 1 ? hi : 0xBF)) break;
        cp = (cp << 6) | (b & 0x3Fu);
    }
    if (i <= need) { *consumed = i; return 0xFFFD; }  // truncated or bad continuation
    *consumed = need + 1;
    return cp;
}

/// UTF-8 bytes p[0..n) → string (two passes: count UTF-16 units, then fill).
csrt_String* csrt_string_from_utf8_n(const char* text, size_t n) {
    const unsigned char* p = (const unsigned char*)text;
    int64_t units = 0;
    for (size_t i = 0, k; i < n; i += k) units += utf8_decode_one(p + i, n - i, &k) >= 0x10000 ? 2 : 1;
    csrt_String* s = string_alloc(units);
    int32_t o = 0;
    for (size_t i = 0, k; i < n; i += k) {
        uint32_t cp = utf8_decode_one(p + i, n - i, &k);
        if (cp >= 0x10000) {
            cp -= 0x10000;
            s->chars[o++] = (uint16_t)(0xD800 + (cp >> 10));
            s->chars[o++] = (uint16_t)(0xDC00 + (cp & 0x3FF));
        } else {
            s->chars[o++] = (uint16_t)cp;
        }
    }
    return s;
}

static csrt_String* string_from_utf8(const char* text) { return csrt_string_from_utf8_n(text, strlen(text)); }

#ifdef _WIN32
static csrt_String* string_from_wide(const wchar_t* text) {
    return csrt_string_new_from_utf16((const uint16_t*)text, (int32_t)wcslen(text));
}

static csrt_String* string_from_acp(const char* text) {
    if (!text || !text[0]) return csrt_string_new_from_utf16(NULL, 0);
    int wlen = MultiByteToWideChar(CP_ACP, 0, text, -1, NULL, 0);
    if (wlen <= 1) return csrt_string_new_from_utf16(NULL, 0);
    uint16_t local[256];
    uint16_t* buf = (size_t)wlen <= (sizeof local / sizeof local[0]) ? local : malloc((size_t)wlen * sizeof(uint16_t));
    if (!buf) out_of_memory();
    int written = MultiByteToWideChar(CP_ACP, 0, text, -1, (wchar_t*)buf, wlen);
    csrt_String* s = csrt_string_new_from_utf16(buf, written > 1 ? written - 1 : 0);
    if (buf != local) free(buf);
    return s;
}

// Exact match for .NET System.Environment.SegmentCommandLine (win-x64 CoreLib).
static int64_t segment_cmdline(const wchar_t* cmd, csrt_Array* arr, uint16_t* scratch) {
    int64_t count = 0;
    const wchar_t* p = cmd;
    bool in_quote = false;
    size_t len = 0;
    uint16_t c;
    do {
        if (*p == L'"') {
            in_quote = !in_quote;
            c = (uint16_t)*p++;
        } else {
            c = (uint16_t)*p++;
            if (scratch) scratch[len] = c;
            len++;
        }
    } while (c != 0 && (in_quote || (c != L'\t' && c != L' ')));
    if (c == 0) p--;
    if (len > 0) len--;
    if (arr) {
        csrt_String* s = csrt_string_new_from_utf16(scratch, (int32_t)len);
        CSRT_STORE_REF(((csrt_String**)arr->data)[count], s);
    }
    count++;
    in_quote = false;
    for (;;) {
        while (*p == L'\t' || *p == L' ') p++;
        if (*p == 0) break;
        len = 0;
        for (;;) {
            bool copy_char = true;
            size_t slashes = 0;
            while (*p == L'\\') { p++; slashes++; }
            if (*p == L'"') {
                if ((slashes % 2) == 0) {
                    if (in_quote && p[1] == L'"') p++;
                    else { copy_char = false; in_quote = !in_quote; }
                }
                slashes /= 2;
            }
            while (slashes-- > 0) {
                if (scratch) scratch[len] = L'\\';
                len++;
            }
            if (*p == 0 || (!in_quote && (*p == L'\t' || *p == L' '))) break;
            if (copy_char) {
                if (scratch) scratch[len] = (uint16_t)*p;
                len++;
            }
            p++;
        }
        if (arr) {
            csrt_String* s = csrt_string_new_from_utf16(scratch, (int32_t)len);
            CSRT_STORE_REF(((csrt_String**)arr->data)[count], s);
        }
        count++;
    }
    return count;
}

/// Environment.GetCommandLineArgs(): the program path, then the arguments.
csrt_Array* csrt_environment_command_line_args(void) {
    if (csrt_runtime_hosted && !s_hosted_args_set) {
        const wchar_t* cmd = GetCommandLineW();
        if (!cmd) return csrt_new_array(sizeof(void*), 0);
        size_t cap = wcslen(cmd) + 1;
        uint16_t local[512];
        uint16_t* scratch = cap <= (sizeof local / sizeof local[0]) ? local : malloc(cap * sizeof(uint16_t));
        if (!scratch) out_of_memory();
        int64_t count = segment_cmdline(cmd, NULL, NULL);
        csrt_Array* arr = csrt_new_array(sizeof(void*), count);
        segment_cmdline(cmd, arr, scratch);
        if (scratch != local) free(scratch);
        return arr;
    }
    int64_t n = (s_argc > 0 && (s_wargv || s_argv)) ? s_argc : 0;
    csrt_Array* arr = csrt_new_array(sizeof(void*), n);
    for (int64_t i = 0; i < n; i++)
        CSRT_STORE_REF(((csrt_String**)arr->data)[i], s_wargv ? string_from_wide(s_wargv[i]) : string_from_acp(s_argv[i]));
    return arr;
}
#endif
#if !defined(_WIN32) && !defined(__wasi__)
/// A hosted runtime's Environment.GetCommandLineArgs() (bclmisc.c): the arguments it was given, not the host process's
/// (none for a library on Linux/macOS, __managed__Main's own; NativeAOT's).
csrt_Array* csrt_hosted_command_line_args(void) {
    int64_t n = s_argc > 0 ? s_argc : 0;
    csrt_Array* arr = csrt_new_array(sizeof(void*), n);
    for (int64_t i = 0; i < n; i++) CSRT_STORE_REF(((csrt_String**)arr->data)[i], string_from_utf8(s_argv[i]));
    return arr;
}
#endif
#ifdef __wasi__
/// Environment.GetCommandLineArgs(): argv as the WASI runtime passes it (the module, then the arguments).
csrt_Array* csrt_environment_command_line_args(void) {
    int64_t n = s_argc > 0 ? s_argc : 0;
    csrt_Array* arr = csrt_new_array(sizeof(void*), n);
    for (int64_t i = 0; i < n; i++) CSRT_STORE_REF(((csrt_String**)arr->data)[i], string_from_utf8(s_argv[i]));
    return arr;
}
#endif

csrt_Array* csrt_get_args(void) {
    // Like .NET, args excludes the program name.
#ifdef _WIN32
    int64_t n = (s_argc > 0 && (s_wargv || s_argv)) ? s_argc - 1 : 0;
    csrt_Array* arr = csrt_new_array(sizeof(void*), n);
    csrt_String** items = (csrt_String**)arr->data;
    if (s_wargv) {
        for (int64_t i = 0; i < n; i++) CSRT_STORE_REF(items[i], string_from_wide(s_wargv[i + 1]));
        return arr;
    }
    for (int64_t i = 0; i < n; i++) CSRT_STORE_REF(items[i], string_from_acp(s_argv[i + 1]));
    return arr;
#else
    int64_t n = (s_argc > 0 && s_argv) ? s_argc - 1 : 0;
    csrt_Array* arr = csrt_new_array(sizeof(void*), n);
    csrt_String** items = (csrt_String**)arr->data;
    for (int64_t i = 0; i < n; i++) CSRT_STORE_REF(items[i], string_from_utf8(s_argv[i + 1]));
    return arr;
#endif
}

// ---------------------------------------------------------------------------------------------
// Exceptions live in eh.c (exception classes, throw/catch, the unwinder personality routine).
// ---------------------------------------------------------------------------------------------
static void write_utf16(FILE* f, const uint16_t* chars, int32_t length);

csrt_String* csrt_string_from_utf8(const char* text) { return string_from_utf8(text); }
void csrt_stderr_write_string(csrt_String* s) { if (s) write_utf16(stderr, s->chars, s->length); }

// ---------------------------------------------------------------------------------------------
// Type system
// ---------------------------------------------------------------------------------------------
// Arrays and strings implement BCL generic interfaces (IList<T>, IEnumerable<char>...) through
// corelib helpers: an interface MT's otherwise-unused `interfaces` field holds the slot table used
// when the receiver is an array, and its `base` field the one used for strings (CodeGen/CoreLib*.cs).
static void noop_dispose(void* self) { (void)self; }
static void* const s_noop_dispose_slots[] = { (void*)noop_dispose };

// Builtin types (string, boxed primitives) implementing the program's interfaces: registered by
// the compiler at startup (presence; slots come from the tables below).
static struct { const csrt_MethodTable* type; const csrt_MethodTable* itf; void* const* slots; }* s_builtin_impls;
static int s_builtin_count, s_builtin_cap;

// Lookup by (type, interface): open addressing over registration index + 1 (0 = empty) in a .bss table that holds the
// first 4096 registrations at most half full (later ones are searched). A failed `is IFoo` test on any object asks here
// every time; the linear search was 900 instructions per test and 19 % of componentmodel_throughput (#349).
#define BUILTIN_INDEX_BITS 13
#define BUILTIN_INDEXED (1 << (BUILTIN_INDEX_BITS - 1))
static uint32_t s_builtin_index[1 << BUILTIN_INDEX_BITS];

static inline size_t builtin_hash(const csrt_MethodTable* type, const csrt_MethodTable* itf) {
    return (size_t)((((uintptr_t)type >> 3) ^ ((uintptr_t)itf * 0x9E3779B97F4A7C15ull)) * 0xC2B2AE3D27D4EB4Full >> (64 - BUILTIN_INDEX_BITS));
}

// Registration runs in main's prologue, before other threads exist.
void csrt_register_builtin_interface(const csrt_MethodTable* type, const csrt_MethodTable* itf, void* const* slots) {
    if (s_builtin_count == s_builtin_cap) {
        size_t next_cap = s_builtin_cap ? (size_t)s_builtin_cap * 2 : 64;
        if (next_cap > (size_t)INT32_MAX || next_cap > SIZE_MAX / sizeof *s_builtin_impls) abort();
        void* grown = realloc(s_builtin_impls, sizeof *s_builtin_impls * next_cap);
        if (!grown) abort();
        s_builtin_impls = grown;
        s_builtin_cap = (int)next_cap;
    }
    if (s_builtin_count < BUILTIN_INDEXED) {
        size_t h = builtin_hash(type, itf);
        while (s_builtin_index[h]) h = (h + 1) & ((1 << BUILTIN_INDEX_BITS) - 1);
        s_builtin_index[h] = (uint32_t)s_builtin_count + 1;
    }
    s_builtin_impls[s_builtin_count].type = type;
    s_builtin_impls[s_builtin_count].itf = itf;
    s_builtin_impls[s_builtin_count].slots = slots;
    s_builtin_count++;
}

/// The first registration of (type, itf), as the linear search found it: probing visits entries in registration order.
static bool builtin_registered(const csrt_MethodTable* type, const csrt_MethodTable* itf, void* const** slots) {
    for (size_t h = builtin_hash(type, itf); s_builtin_index[h]; h = (h + 1) & ((1 << BUILTIN_INDEX_BITS) - 1)) {
        int i = (int)s_builtin_index[h] - 1;
        if (s_builtin_impls[i].type == type && s_builtin_impls[i].itf == itf) { *slots = s_builtin_impls[i].slots; return true; }
    }
    for (int i = BUILTIN_INDEXED; i < s_builtin_count; i++)
        if (s_builtin_impls[i].type == type && s_builtin_impls[i].itf == itf) { *slots = s_builtin_impls[i].slots; return true; }
    return false;
}

static bool is_untyped_array_mt(const csrt_MethodTable* mt) {
    return mt == &csrt_Array_MT.header || mt == &csrt_PrimitiveArray_MT.header || (mt->flags & CSRT_MT_MDARRAY);
}

/// Array.CreateInstanceFromArrayType's checks on `type` (a System.Type): 0 when it is a one-dimensional
/// array type csharpc emitted a method table for (its element size is in `reserved`), 1 when it isn't
/// an array type, 2 for a multi-dimensional array type.
typedef struct { const csrt_MethodTable* mt; const csrt_MethodTable* target; } ArrayTypeObject;  // type.c's TypeObject

int32_t csrt_array_type_kind(void* type) {
    const csrt_MethodTable* mt = ((ArrayTypeObject*)type)->target;
    if (!mt || mt->base != &csrt_Array_MT.header) return 1;
    if (mt->flags & CSRT_MT_MDARRAY) return 2;
    return 0;
}

/// A new zeroed array of the (checked) one-dimensional array type `type`.
void* csrt_array_new_of_type(void* type, int32_t length) {
    const csrt_MethodTable* mt = ((ArrayTypeObject*)type)->target;
    return new_array(mt, mt->reserved, length, true);
}

int32_t csrt_array_rank(void* array) {
    const csrt_MethodTable* mt = ((csrt_Object*)array)->mt;
    return mt->flags & CSRT_MT_MDARRAY ? (int32_t)CSRT_MDARRAY_RANK(mt) : 1;
}

void* csrt_array_data(void* array) {
    const csrt_MethodTable* mt = ((csrt_Object*)array)->mt;
    return (uint8_t*)array + (mt->flags & CSRT_MT_MDARRAY ? CSRT_MDARRAY_HEADER(mt) : sizeof(csrt_Array));
}

int64_t csrt_array_dimension_length(void* array, int32_t dimension) {
    if (dimension < 0 || dimension >= csrt_array_rank(array)) { csrt_throw_rank_out_of_range(); return 0; }
    const csrt_MethodTable* mt = ((csrt_Object*)array)->mt;
    return mt->flags & CSRT_MT_MDARRAY ? ((csrt_MdArray*)array)->lengths[dimension] : ((csrt_Array*)array)->length;
}

// Used when a registered builtin type has no slot table for an interface (e.g. IComparable on a boxed int).
static const csrt_MethodTable s_not_supported_mt = { NULL, "System.NotSupportedException", 0, 0 };
CSRT_THROWS static void builtin_dispatch_unsupported(void) {
    csrt_throw(&s_not_supported_mt, string_from_ascii("csharpc: interface dispatch on this builtin type is not supported yet."));
}
// ModuleCodeGen enforces the <= 64 builtin interface slot limit at compile time (RT-29).
static void* const s_unsupported_slots[64] = {
#define U8 (void*)builtin_dispatch_unsupported, (void*)builtin_dispatch_unsupported, (void*)builtin_dispatch_unsupported, (void*)builtin_dispatch_unsupported, \
           (void*)builtin_dispatch_unsupported, (void*)builtin_dispatch_unsupported, (void*)builtin_dispatch_unsupported, (void*)builtin_dispatch_unsupported
    U8, U8, U8, U8, U8, U8, U8, U8
#undef U8
};

// Shared non-generic interface slot tables for compiler-emitted one-dimensional tagged T[] arrays
// (IEnumerable, ICollection, IStructuralComparable, IStructuralEquatable, ICloneable, and IList
// for reference-element arrays): registered once at startup instead of repeated in every T[] map.
typedef struct { const csrt_MethodTable* itf; void* const* slots; bool ref_only; } TaggedArrayInterface;
static TaggedArrayInterface s_tagged_array_itfs[8];
static int s_tagged_array_itf_count;

void csrt_register_tagged_array_interface(const csrt_MethodTable* itf, void* const* slots, int32_t ref_only) {
    bool only_ref = ref_only != 0;
    for (int i = 0; i < s_tagged_array_itf_count; i++)
        if (s_tagged_array_itfs[i].itf == itf && s_tagged_array_itfs[i].ref_only == only_ref) return;
    if (s_tagged_array_itf_count < 8)
        s_tagged_array_itfs[s_tagged_array_itf_count++] = (TaggedArrayInterface){ itf, slots, only_ref };
}

void* const* csrt_tagged_array_interface_slots(const csrt_MethodTable* objmt, const csrt_MethodTable* itf) {
    // One-dimensional arrays only (rectangular ones take the untyped-array path). Runtime-synthesized T[] included:
    // these tables are element-agnostic (their stores go through csrt_array_store_check, which checks a synthesized
    // array's element type), and .NET's T[] implements IList, ICollection, IEnumerable, ICloneable & co. whatever T is.
    if (objmt->base == &csrt_Array_MT.header && !(objmt->flags & CSRT_MT_MDARRAY)) {
        for (int i = 0; i < s_tagged_array_itf_count; i++)
            if (s_tagged_array_itfs[i].itf == itf
                && (!s_tagged_array_itfs[i].ref_only || (objmt->flags & CSRT_MT_REFERENCE_ELEMENTS)))
                return s_tagged_array_itfs[i].slots;
    }
    return NULL;
}

static void* const* builtin_interface_slots(const csrt_MethodTable* objmt, const csrt_MethodTable* itf) {
    // A Task<T> has its own table (derived from csrt_Task_MT); its interfaces are the plain task's.
    if (objmt->base == &csrt_Task_MT.header) objmt = &csrt_Task_MT.header;
    // Element-agnostic non-generic interfaces of one-dimensional tagged/synthesized T[] arrays.
    void* const* tagged_slots = csrt_tagged_array_interface_slots(objmt, itf);
    if (tagged_slots) return tagged_slots;
    // Arrays allocated by generated code have a per-element-type MT ("System.Int32[]") whose
    // interface map lists the element-dependent interfaces of that element type; the shared tables
    // on itf->interfaces only serve untagged arrays (made by the runtime), whose element type is unknown.
    // Rectangular arrays implement only System.Array's non-generic interfaces, never IEnumerable<T> & co.
    if ((objmt->flags & CSRT_MT_MDARRAY) && strchr(csrt_mt_name(itf), '`')) return NULL;
    if (is_untyped_array_mt(objmt)) return (void* const*)itf->interfaces;
    // Strings and boxed primitives implementing the program's interfaces, registered at startup.
    void* const* registered_slots = NULL;
    if (builtin_registered(objmt, itf, &registered_slots)) {
        if (registered_slots) return registered_slots;
        if (objmt == &csrt_String_MT.header && itf->base) return (void* const*)itf->base;
        // Implemented (so `is` holds) but no slot table yet: calls throw NotSupportedException.
        return s_unsupported_slots;
    }
    if (objmt == &csrt_String_MT.header) return (void* const*)itf->base;
    // Runtime-implemented disposables (`using var e = new CountdownEvent(n)`): IDisposable.Dispose
    // (its only slot) is a no-op — their native resources live as long as the object.
    if (objmt->flags & CSRT_MT_DISPOSABLE) {
        static const csrt_MethodTable* s_idisposable_mt;
        const csrt_MethodTable* disp = __atomic_load_n(&s_idisposable_mt, __ATOMIC_RELAXED);
        bool is_disp = disp ? (itf == disp) : (strcmp(csrt_mt_name(itf), "System.IDisposable") == 0);
        if (is_disp) {
            if (!disp) __atomic_store_n(&s_idisposable_mt, itf, __ATOMIC_RELAXED);
            return (objmt->flags & CSRT_MT_DISPOSE_SLOT) ? (void* const*)(objmt + 1) + 3 : s_noop_dispose_slots;
        }
    }
    return NULL;
}

// Generic variance (IEnumerable<string> usable as IEnumerable<object>, Action<object> as
// Action<string>). At startup the compiler registers a flat table of descriptors for every variant
// generic interface/delegate instantiation it emitted: generic definition id, type-argument method
// tables in a shared pool, and per argument 2 bits of variance (1 = out, 2 = in) plus bit 2 =
// "reference type". Variant interfaces over reference types share their slot layout, so a compatible
// instantiation's slot table can be used.
static const csrt_VariantInterfaceRecord* s_variant;
static const csrt_MethodTable* const* s_variant_args;
static const uint64_t* s_variant_masks64;
static uint32_t s_variant_count;
// Descriptor lookup by interface: open addressing over descriptor index + 1 (0 = empty) in a .bss table
// that holds the first 4096 descriptors at most half full (later ones are searched). A failed
// `is IFoo<T>` test asks for a descriptor every time, and an ASP.NET Core program registers hundreds:
// the linear search was most of csrt_isinst_class in the TechEmpower JSON profile.
#define VARIANT_INDEX_BITS 13
#define VARIANT_INDEXED (1u << (VARIANT_INDEX_BITS - 1))
static uint32_t s_variant_index[1 << VARIANT_INDEX_BITS];

static inline size_t variant_hash(const csrt_MethodTable* itf) {
    return (size_t)(((uintptr_t)itf >> 3) * 0x9E3779B97F4A7C15ull >> (64 - VARIANT_INDEX_BITS));
}

// Registration runs in main's prologue, before other threads exist.
void csrt_register_variant_interfaces_batch(const csrt_VariantInterfaceRecord* records, uint32_t count,
                                            const csrt_MethodTable* const* args_pool, const uint64_t* masks64) {
    if (s_variant || !records || count == 0) return;
    s_variant = records;
    s_variant_args = args_pool;
    s_variant_masks64 = masks64;
    s_variant_count = count;
    uint32_t limit = count < VARIANT_INDEXED ? count : VARIANT_INDEXED;
    for (uint32_t i = 0; i < limit; i++) {
        size_t h = variant_hash(records[i].itf);
        while (s_variant_index[h]) h = (h + 1) & ((1 << VARIANT_INDEX_BITS) - 1);
        s_variant_index[h] = i + 1;
    }
}

__attribute__((noinline)) static const csrt_VariantInterfaceRecord* variant_descriptor(const csrt_MethodTable* itf) {
    for (size_t h = variant_hash(itf); s_variant_index[h]; h = (h + 1) & ((1 << VARIANT_INDEX_BITS) - 1))
        if (s_variant[s_variant_index[h] - 1].itf == itf) return &s_variant[s_variant_index[h] - 1];
    for (uint32_t i = VARIANT_INDEXED; i < s_variant_count; i++)
        if (s_variant[i].itf == itf) return &s_variant[i];
    return NULL;
}

static void* const* exact_interface_slots(const csrt_MethodTable* mt, const csrt_MethodTable* itf) {
    for (uint32_t i = 0; i < mt->interface_count; i++)
        if (mt->interfaces[i].interface_type == itf) return mt->interfaces[i].slots;
    return builtin_interface_slots(mt, itf);
}

// Base interfaces of the interfaces that are type arguments of variant interfaces (IDerived : IBase, for
// IEnumerable<IDerived> as IEnumerable<IBase>), registered at startup (Interfaces.cs EmitVariantInterfaceTables)
// and indexed by the interface's method table like the variance descriptors.
static const csrt_InterfaceBasesRecord* s_bases;
static const csrt_MethodTable* const* s_bases_pool;
static uint32_t s_bases_count;
static uint32_t s_bases_index[1 << VARIANT_INDEX_BITS];

void csrt_register_interface_bases_batch(const csrt_InterfaceBasesRecord* records, uint32_t count,
                                         const csrt_MethodTable* const* bases_pool) {
    if (s_bases || !records || count == 0) return;
    s_bases = records;
    s_bases_pool = bases_pool;
    s_bases_count = count;
    uint32_t limit = count < VARIANT_INDEXED ? count : VARIANT_INDEXED;
    for (uint32_t i = 0; i < limit; i++) {
        size_t h = variant_hash(records[i].itf);
        while (s_bases_index[h]) h = (h + 1) & ((1 << VARIANT_INDEX_BITS) - 1);
        s_bases_index[h] = i + 1;
    }
}

static const csrt_InterfaceBasesRecord* interface_bases(const csrt_MethodTable* itf) {
    for (size_t h = variant_hash(itf); s_bases_index[h]; h = (h + 1) & ((1 << VARIANT_INDEX_BITS) - 1))
        if (s_bases[s_bases_index[h] - 1].itf == itf) return &s_bases[s_bases_index[h] - 1];
    for (uint32_t i = VARIANT_INDEXED; i < s_bases_count; i++)
        if (s_bases[i].itf == itf) return &s_bases[i];
    return NULL;
}

// How deep variance and array-covariance checks may nest: each level is a type argument (or an element type)
// inside the one before, so real types stay far below this; the bound only ends the walk on expansive generic
// interfaces (IA<T> : IB<IA<IA<T>>>), whose checks would otherwise recurse forever. (It was 4, which made
// IEnumerable<IEnumerable<...<string>...>> six levels deep not assignable to its object counterpart.)
#define CSRT_VARIANCE_MAX_DEPTH 64

static bool variant_compatible(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth);
static bool array_assignable(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth);
static bool mdarray_assignable(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth);

/// A one-dimensional array type's method table (generated, synthesized or untagged: all have `element`).
static inline bool is_szarray_mt(const csrt_MethodTable* mt) {
    return !(mt->flags & CSRT_MT_INTERFACE)
        && ((mt->base == &csrt_Array_MT.header && !(mt->flags & CSRT_MT_MDARRAY))
            || mt == &csrt_Array_MT.header || mt == &csrt_PrimitiveArray_MT.header);
}

static inline const csrt_MethodTable* array_element(const csrt_MethodTable* mt) { return ((const csrt_ArrayMethodTable*)mt)->element; }
static inline const csrt_MethodTable* ref_array_element(const csrt_MethodTable* mt) {
    return (mt->flags & CSRT_MT_REFERENCE_ELEMENTS) ? ((const csrt_ArrayMethodTable*)mt)->element : NULL;
}

/// Is a reference of runtime type `src` (a type-argument MT) assignable to type-argument `dst`?
static bool argument_assignable(const csrt_MethodTable* src, const csrt_MethodTable* dst, int depth) {
    if (src == dst || dst == &csrt_Object_MT.header) return true;
    if (dst == &csrt_Delegate_MT.header)
        return (src->flags & CSRT_MT_DELEGATE) != 0 || src == &csrt_MulticastDelegate_MT.header;
    if (dst == &csrt_MulticastDelegate_MT.header)
        return (src->flags & CSRT_MT_DELEGATE) != 0;
    if ((dst->flags & CSRT_MT_DELEGATE) && (src->flags & CSRT_MT_DELEGATE))
        return variant_compatible(src, dst, depth + 1);
    if (!(dst->flags & CSRT_MT_INTERFACE) && dst->base == &csrt_Array_MT.header)
        return (dst->flags & CSRT_MT_MDARRAY) ? mdarray_assignable(src, dst, depth) : array_assignable(src, dst, depth);
    if (dst->flags & CSRT_MT_INTERFACE) {
        if (src->flags & CSRT_MT_INTERFACE) {
            // An interface argument is assignable to its base interfaces (IDerived : IBase, registered by
            // csrt_register_interface_bases), directly or through variance.
            if (variant_compatible(src, dst, depth + 1)) return true;
            const csrt_InterfaceBasesRecord* bases = interface_bases(src);
            if (bases) {
                const csrt_MethodTable* const* list = s_bases_pool + bases->bases_offset;
                for (uint32_t i = 0; i < bases->count; i++)
                    if (list[i] == dst || variant_compatible(list[i], dst, depth + 1)) return true;
            }
            return false;
        }
        if (exact_interface_slots(src, dst)) return true;
        for (uint32_t i = 0; i < src->interface_count; i++)
            if (variant_compatible(src->interfaces[i].interface_type, dst, depth + 1)) return true;
        return false;
    }
    // Interface MTs repurpose `base` for string's slot table (builtin_interface_slots) and are never
    // assignable to non-interface types other than System.Object (already handled above).
    if (src->flags & CSRT_MT_INTERFACE) return false;
    for (const csrt_MethodTable* mt = src; mt; mt = mt->base) if (mt == dst) return true;
    return false;
}

static inline uint64_t variant_mask(const csrt_VariantInterfaceRecord* r) {
    return (r->mask_or_idx & 0x80000000u) ? s_variant_masks64[r->mask_or_idx & 0x7FFFFFFFu] : (uint64_t)r->mask_or_idx;
}

static bool variant_compatible(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth) {
    if (from == to) return true;
    if (depth > CSRT_VARIANCE_MAX_DEPTH) return false;
    const csrt_VariantInterfaceRecord* f = variant_descriptor(from);
    const csrt_VariantInterfaceRecord* t = variant_descriptor(to);
    if (!f || !t || ((f->def_and_args ^ t->def_and_args) & 0x1FFFFu) != 0) return false;
    uint32_t targc = t->def_and_args & 31u;
    const csrt_MethodTable* const* fargs = s_variant_args + (f->def_and_args >> 17);
    const csrt_MethodTable* const* targs = s_variant_args + (t->def_and_args >> 17);
    uint64_t fmask = variant_mask(f);
    uint64_t tmask = variant_mask(t);
    for (uint32_t i = 0; i < targc; i++) {
        const csrt_MethodTable* a = fargs[i];
        const csrt_MethodTable* b = targs[i];
        if (a == b) continue;
        uint32_t bits = (uint32_t)((tmask >> (3 * i)) & 7ull);
        uint32_t fbits = (uint32_t)((fmask >> (3 * i)) & 7ull);
        if (!(bits & 4u) || !(fbits & 4u)) return false;               // variance needs reference types
        if ((bits & 1u) && argument_assignable(a, b, depth)) continue; // out T
        if ((bits & 2u) && argument_assignable(b, a, depth)) continue; // in T
        return false;
    }
    return true;
}

/// Array covariance (ECMA-335 I.8.7.1): `from` (an object's method table) is a one-dimensional array usable as
/// the one-dimensional array type `to`: integer/enum elements of one reduced type, or reference elements
/// assignable to `to`'s. An element type csharpc can't identify (NULL) only matches itself and object.
static bool array_elements_assignable(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth) {
    uint32_t to_class = (to->flags >> CSRT_MT_ELEMENT_CLASS_SHIFT) & 15;
    if (to_class) return to_class == ((from->flags >> CSRT_MT_ELEMENT_CLASS_SHIFT) & 15);
    if (!(from->flags & CSRT_MT_REFERENCE_ELEMENTS) || !(to->flags & CSRT_MT_REFERENCE_ELEMENTS)) return false;
    const csrt_MethodTable* te = array_element(to);
    const csrt_MethodTable* fe = array_element(from);
    if (!te) return false;
    if (te == &csrt_Object_MT.header || fe == te) return true;
    return fe && argument_assignable(fe, te, depth + 1);
}

__attribute__((noinline)) static bool array_assignable(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth) {
    if (from == to) return true;
    if (depth > CSRT_VARIANCE_MAX_DEPTH || !is_szarray_mt(from)) return false;
    return array_elements_assignable(from, to, depth);
}

__attribute__((noinline)) static bool mdarray_assignable(const csrt_MethodTable* from, const csrt_MethodTable* to, int depth) {
    if (from == to) return true;
    if (depth > CSRT_VARIANCE_MAX_DEPTH || !(from->flags & CSRT_MT_MDARRAY) || CSRT_MDARRAY_RANK(from) != CSRT_MDARRAY_RANK(to)) return false;
    return array_elements_assignable(from, to, depth);
}

void* const* csrt_variant_interface_slots(const csrt_MethodTable* mt, const csrt_MethodTable* itf) {
    if (!variant_descriptor(itf)) return NULL;
    for (uint32_t i = 0; i < mt->interface_count; i++)
        if (variant_compatible(mt->interfaces[i].interface_type, itf, 0)) return mt->interfaces[i].slots;
    return NULL;
}

// Interface call sites cache their last receiver: one word per site (.bss, ModuleCodeGen) holding the
// receiver's method table in the low 48 bits (user-space addresses fit, on every target csharpc
// supports) and the interface's index in its map above them, read and written atomically, so a racing
// update is only a miss. Kestrel's types implement 30+ feature interfaces and most request-path calls
// go through them: scanning the map on every call was 4-7 % of the TechEmpower profile. (A global
// table keyed by method table and interface, validated against the map, was no faster than the scan.)
#define ICACHE_MT_MASK (((uint64_t)1 << 48) - 1)

/// The scan behind both entry points: `site` (or NULL) is refilled when the receiver's own map has it.
__attribute__((noinline)) static void* const* interface_lookup(void* obj, const csrt_MethodTable* interface_type, uint64_t* site) {
    const csrt_MethodTable* mt = ((csrt_Object*)obj)->mt;
    for (uint32_t i = 0; i < mt->interface_count; i++)
        if (mt->interfaces[i].interface_type == interface_type) {
            if (site && ((uintptr_t)mt & ~ICACHE_MT_MASK) == 0)  // maps hold < 65536 entries (ModuleCodeGen)
                __atomic_store_n(site, (uint64_t)(uintptr_t)mt | ((uint64_t)i << 48), __ATOMIC_RELAXED);
            return mt->interfaces[i].slots;
        }
    void* const* slots = builtin_interface_slots(mt, interface_type);
    if (slots) return slots;
    slots = csrt_variant_interface_slots(mt, interface_type);
    if (slots) return slots;
    if (mt->flags & CSRT_MT_DYNAMIC_CASTABLE) {
        slots = csrt_dynamic_interface_slots(obj, interface_type);
        if (slots) return slots;
#if defined(__wasm__) && !defined(CSRT_WASM_EXNREF)
        return NULL;
#endif
    }
    fflush(stdout);
    fprintf(stderr, "Unhandled exception. System.InvalidCastException: Unable to cast object of type '%s' to type '%s'." CSRT_NEWLINE,
            csrt_mt_name(mt), csrt_mt_name(interface_type));
    csrt_fail_unhandled();
}

void* const* csrt_interface_slots(void* obj, const csrt_MethodTable* interface_type) {
    return interface_lookup(obj, interface_type, NULL);
}

/// An interface call: the call site's own cache word (method table | index << 48, as above) remembers
/// its last receiver, so a monomorphic site costs a load and a compare; a hit needs no validation, as a
/// site always asks for the same interface. A miss scans and refills the word (out of line, so the hit
/// path saves no registers).
#ifdef CSRT_ALLOC_PROFILE
// Profiling builds also count the interface calls that reach the cached dispatch (the guarded direct
// calls of ModuleCodeGen.InterfaceStubs.cs don't), by interface and receiver class, printed at exit with
// the collector's statistics: what is left of dynamic dispatch on a server's request path.
#define DISPATCH_SLOTS 4096
static struct { const csrt_MethodTable* itf; const csrt_MethodTable* mt; uint64_t count; } s_dispatch[DISPATCH_SLOTS];

static void note_dispatch(const csrt_MethodTable* itf, const csrt_MethodTable* mt) {
    uintptr_t key = (uintptr_t)itf ^ ((uintptr_t)mt * 31);
    for (size_t i = (key * 0x9E3779B97F4A7C15ull) >> 52, n = 0; n < DISPATCH_SLOTS; i = (i + 1) & (DISPATCH_SLOTS - 1), n++) {
        const csrt_MethodTable* seen = __atomic_load_n(&s_dispatch[i].itf, __ATOMIC_ACQUIRE);
        if (!seen) {
            const csrt_MethodTable* expected = NULL;
            if (__atomic_compare_exchange_n(&s_dispatch[i].itf, &expected, itf, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
                __atomic_store_n(&s_dispatch[i].mt, mt, __ATOMIC_RELEASE);
                __atomic_fetch_add(&s_dispatch[i].count, 1, __ATOMIC_RELAXED);
                return;
            }
            seen = expected;
        }
        if (seen == itf && __atomic_load_n(&s_dispatch[i].mt, __ATOMIC_ACQUIRE) == mt) {
            __atomic_fetch_add(&s_dispatch[i].count, 1, __ATOMIC_RELAXED);
            return;
        }
    }
}

void csrt_dispatch_print(void) {
    fprintf(stderr, "csrt gc: cached interface dispatches (top 40):\n");
    for (int n = 0; n < 40; n++) {
        size_t best = DISPATCH_SLOTS;
        for (size_t i = 0; i < DISPATCH_SLOTS; i++)
            if (s_dispatch[i].count && (best == DISPATCH_SLOTS || s_dispatch[i].count > s_dispatch[best].count)) best = i;
        if (best == DISPATCH_SLOTS) break;
        fprintf(stderr, "  %12llu  %s on %s\n", (unsigned long long)s_dispatch[best].count, csrt_mt_name(s_dispatch[best].itf),
                s_dispatch[best].mt ? csrt_mt_name(s_dispatch[best].mt) : "?");
        s_dispatch[best].count = 0;
    }
}
#endif

__attribute__((noinline)) void* const* csrt_interface_slots_cached(void* obj, const csrt_MethodTable* itf, uint64_t* site) {
    const csrt_MethodTable* mt = ((csrt_Object*)obj)->mt;
#ifdef CSRT_ALLOC_PROFILE
    note_dispatch(itf, mt);
#endif
    uint64_t w = __atomic_load_n(site, __ATOMIC_RELAXED);
    if (__builtin_expect((w & ICACHE_MT_MASK) == (uint64_t)(uintptr_t)mt, 1)) return mt->interfaces[w >> 48].slots;
    return interface_lookup(obj, itf, site);
}

/// An interface call in shared generic code (ADR 0026): the interface comes from the generic dictionary, so one
/// site asks for IComparer<string> on one call and IComparer<Animal> on the next, possibly on the same receiver
/// class (a class implementing both). A hit is therefore valid only if the cached map entry is that interface.
__attribute__((noinline)) void* const* csrt_interface_slots_cached_shared(void* obj, const csrt_MethodTable* itf, uint64_t* site) {
    const csrt_MethodTable* mt = ((csrt_Object*)obj)->mt;
#ifdef CSRT_ALLOC_PROFILE
    note_dispatch(itf, mt);
#endif
    uint64_t w = __atomic_load_n(site, __ATOMIC_RELAXED);
    if (__builtin_expect((w & ICACHE_MT_MASK) == (uint64_t)(uintptr_t)mt, 1)) {
        const csrt_InterfaceMapEntry* entry = &mt->interfaces[w >> 48];
        if (__builtin_expect(entry->interface_type == itf, 1)) return entry->slots;
    }
    return interface_lookup(obj, itf, site);
}

/// The uncommon outcomes of a type test (variance, arrays, ValueType/Enum/Array targets, failures), out
/// of line so that the common ones need no callee-saved registers: csrt_isinst_class used to spill six
/// of them before its first test (3 % of the TechEmpower plaintext profile, most of it the prologue).
__attribute__((noinline)) static void* isinst_slow(void* obj, const csrt_MethodTable* objmt, const csrt_MethodTable* type, bool for_cast) {
    if (type->flags & CSRT_MT_INTERFACE) {
        if (builtin_interface_slots(objmt, type) || csrt_variant_interface_slots(objmt, type)) return obj;
        if (objmt->flags & CSRT_MT_DYNAMIC_CASTABLE)
            return csrt_dynamic_is_implemented(obj, type, for_cast) ? obj : NULL;
        return NULL;
    }
    if (type->base == &csrt_Array_MT.header)
        return ((type->flags & CSRT_MT_MDARRAY) ? mdarray_assignable(objmt, type, 0) : array_assignable(objmt, type, 0)) ? obj : NULL;
    if (type == &csrt_ValueType_MT.header) return (objmt->flags & CSRT_MT_VALUE_TYPE) ? obj : NULL;
    if (type == &csrt_Enum_MT.header) return (objmt->flags & CSRT_MT_ENUM) ? obj : NULL;
    if (type == &csrt_Delegate_MT.header || type == &csrt_MulticastDelegate_MT.header)
        return (objmt->flags & CSRT_MT_DELEGATE) ? obj : NULL;
    if ((type->flags & CSRT_MT_DELEGATE) && (objmt->flags & CSRT_MT_DELEGATE))
        return variant_compatible(objmt, type, 0) ? obj : NULL;
    // `is System.Array`: element-typed array tables derive from csrt_Array_MT; arrays the runtime
    // allocated untagged may still carry the GC's primitive-array table.
    if (type == &csrt_Array_MT.header && objmt == &csrt_PrimitiveArray_MT.header) return obj;
    return NULL;
}

static void* isinst_core(void* obj, const csrt_MethodTable* type, bool for_cast) {
    if (!obj) return NULL;
    const csrt_MethodTable* objmt = ((csrt_Object*)obj)->mt;
    if (objmt == type) return obj;
    // A boxed struct, enum or primitive is only ever its own table (nothing derives from one, and System.ValueType / System.Enum
    // are abstract tables without the flag), so a failed exact compare is the answer: `o switch { int i => .., long l => .. }`
    // over a payload of mixed boxes fails most tests, which used to walk the base chain and go through isinst_slow (#454).
    if (type->flags & CSRT_MT_VALUE_TYPE) return NULL;
    if (type->flags & CSRT_MT_INTERFACE) {
        // The object's own interface map (exact_interface_slots' first step); the rest out of line.
        const csrt_InterfaceMapEntry* map = objmt->interfaces;
        for (uint32_t i = 0, n = objmt->interface_count; i < n; i++)
            if (map[i].interface_type == type) return obj;
    } else {
        for (const csrt_MethodTable* mt = objmt->base; mt; mt = mt->base)
            if (mt == type) return obj;
    }
    return isinst_slow(obj, objmt, type, for_cast);
}

void* csrt_isinst_class(void* obj, const csrt_MethodTable* type) {
    return isinst_core(obj, type, false);
}

// ---------------------------------------------------------------------------------------------
// Array covariance: generated code compares the array's method table with its static type's inline
// and calls these only when they differ (a covariant array, or one the runtime allocated).
// ---------------------------------------------------------------------------------------------

/// Installed by type.c when a reference-element array is synthesized (Array.CreateInstance / MakeArrayType) so
/// programs that never synthesize arrays do not pull reflection's assignable() into csrt_array_store_check.
int32_t (*csrt_synth_assignable_fn)(const csrt_MethodTable* to, const csrt_MethodTable* from);

/// The element type of a runtime-synthesized reference array (Array.CreateInstance / MakeArrayType of a T[] or
/// T[,] the program never allocated): its method table's `element` is NULL (the element's Type need not carry the
/// table its instances do), so the checks below use the element its TypeInfo describes.
static inline const csrt_MethodTable* synthesized_ref_element(const csrt_MethodTable* mt) {
    const uint32_t both = CSRT_MT_SYNTHESIZED_ARRAY | CSRT_MT_REFERENCE_ELEMENTS;
    return (mt->flags & both) == both ? ((const csrt_SynthesizedArray*)mt)->info.element : NULL;
}

static inline int32_t synth_assignable(const csrt_MethodTable* to, const csrt_MethodTable* from) {
    return csrt_synth_assignable_fn ? csrt_synth_assignable_fn(to, from) : -1;
}

/// Does `value` fit a synthesized array's element type? Its method table first; failing that the described types
/// decide (Type.IsAssignableFrom's rules: a library element type may not be the table its instances carry). An
/// element csharpc describes nothing about stays unchecked; a value of an undescribed type never fits a described one.
__attribute__((noinline, cold)) static bool synthesized_element_fits(void* value, const csrt_MethodTable* element) {
    if (element == &csrt_Object_MT.header || ((csrt_Object*)value)->mt == element || csrt_isinst_class(value, element)) return true;
    return synth_assignable(element, ((csrt_Object*)value)->mt) != 0;
}

/// stelem.ref: `value` must fit the array's actual element type (null always does).
__attribute__((noinline)) void csrt_array_store_check(void* array, void* value) {
    if (!value) return;
    const csrt_MethodTable* amt = ((csrt_Object*)array)->mt;
    const csrt_MethodTable* element = ref_array_element(amt);
    if (!element) {
        element = synthesized_ref_element(amt);
        if (element && !synthesized_element_fits(value, element)) csrt_throw_array_type_mismatch();
        return;
    }
    if (element == &csrt_Object_MT.header || ((csrt_Object*)value)->mt == element) return;
    if (!csrt_isinst_class(value, element)) csrt_throw_array_type_mismatch();
}

/// ldelema (without readonly.) and new Span<T>(T[]): the array's element type must be exactly the
/// static one (`expected` is the static array type's method table).
__attribute__((noinline)) void csrt_array_exact_check(void* array, const csrt_MethodTable* expected) {
    const csrt_MethodTable* amt = ((csrt_Object*)array)->mt;
    const csrt_MethodTable* element = ref_array_element(amt);
    if (!element) element = synthesized_ref_element(amt);
    const csrt_MethodTable* wanted = ref_array_element(expected);
    if (element && wanted && element != wanted) csrt_throw_array_type_mismatch();
}

/// Array.Copy between reference-element arrays (Array.CopyImpl's CanAssignArrayType): a plain copy when the
/// source's element type is assignable to the destination's, a cast per element when the destination's
/// element type could be one of the source's (InvalidCastException at the first misfit, after copying the
/// elements before it), else ArrayTypeMismatchException. `destination_type` (or NULL): the destination's static
/// array type, whose element type stands in for a destination's own one csharpc can't identify.
void csrt_array_copy_checked(void* source, int64_t source_index, void* destination, int64_t destination_index, int64_t length,
                             const csrt_MethodTable* destination_type) {
    const csrt_MethodTable* from = ((csrt_Object*)source)->mt;
    const csrt_MethodTable* to = ((csrt_Object*)destination)->mt;
    void** src = (void**)((csrt_Array*)source)->data + source_index;
    void** dst = (void**)((csrt_Array*)destination)->data + destination_index;
    // A synthesized array's element type comes from its TypeInfo (synthesized_ref_element): copying into one is
    // checked like any other destination, not a blind memmove of whatever the source holds.
    const csrt_MethodTable* de = ref_array_element(to);
    bool synthesized = false;
    if (!de && (de = synthesized_ref_element(to))) synthesized = true;
    if (!de && destination_type) de = ref_array_element(destination_type);
    const csrt_MethodTable* se = ref_array_element(from);
    if (!se && (se = synthesized_ref_element(from))) synthesized = true;
    if (from == to || !de || de == &csrt_Object_MT.header || array_assignable(from, to, 0)
        || ((from->flags & CSRT_MT_REFERENCE_ELEMENTS) && se == de)
        || (synthesized && se && (argument_assignable(se, de, 0) || synth_assignable(de, se) == 1))) {
        if (length > 0) {
            size_t bytes = (size_t)length * sizeof(void*);
            CSRT_DIRTY_BEFORE(dst, bytes);  // --gc-nursery: an old array may now hold young objects
            memmove(dst, src, bytes);
            CSRT_DIRTY_AFTER(dst, bytes);
        }
        return;
    }
    if (se && !(se->flags & CSRT_MT_INTERFACE) && !(de->flags & CSRT_MT_INTERFACE) && !argument_assignable(de, se, 0)
        && (!synthesized || synth_assignable(se, de) == 0)) {
        csrt_throw_array_copy_mismatch();
        return;
    }
    for (int64_t i = 0; i < length; i++) {
        void* o = src[i];
        if (o && !(synthesized ? synthesized_element_fits(o, de) : csrt_isinst_class(o, de) != NULL)) {
            csrt_throw_invalid_cast_from(((csrt_Object*)o)->mt, de);
            return;
        }
        CSRT_STORE_REF(dst[i], o);
    }
}

// CorElementType of each boxed primitive (csrt_unbox: enums unbox as their underlying primitive).
enum { CSRT_KIND_Boolean = 2, CSRT_KIND_Char = 3, CSRT_KIND_SByte = 4, CSRT_KIND_Byte = 5, CSRT_KIND_Int16 = 6,
       CSRT_KIND_UInt16 = 7, CSRT_KIND_Int32 = 8, CSRT_KIND_UInt32 = 9, CSRT_KIND_Int64 = 10, CSRT_KIND_UInt64 = 11,
       CSRT_KIND_Single = 12, CSRT_KIND_Double = 13, CSRT_KIND_IntPtr = 0x18, CSRT_KIND_UIntPtr = 0x19 };
#define BOX_PAYLOAD(obj) ((void*)((char*)(obj) + 8))

static const csrt_MethodTable* ref_array_element_for_value_copy(const csrt_MethodTable* mt) {
    const csrt_MethodTable* elem = ref_array_element(mt);
    if (elem) return elem;
    if (mt->flags & CSRT_MT_SYNTHESIZED_ARRAY) return ((const csrt_SynthesizedArray*)mt)->info.element;
    const char* mt_name = csrt_mt_name(mt);
    if (mt_name) {
        if (strcmp(mt_name, "System.Object[]") == 0) return &csrt_Object_MT.header;
        if (strcmp(mt_name, "System.ValueType[]") == 0) return &csrt_ValueType_MT.header;
        if (strcmp(mt_name, "System.Enum[]") == 0) return &csrt_Enum_MT.header;
    }
    return NULL;
}

static bool ref_element_can_hold_any_value_type(const csrt_MethodTable* elem) {
    return elem && (elem == &csrt_Object_MT.header || elem == &csrt_ValueType_MT.header
        || elem == &csrt_Enum_MT.header || (elem->flags & CSRT_MT_INTERFACE));
}

bool csrt_array_accepts_value_type(void* array, const csrt_MethodTable* value_mt, bool is_nullable) {
    const csrt_MethodTable* arr_mt = ((csrt_Object*)array)->mt;
    if (arr_mt == &csrt_Array_MT.header) return true;
    const csrt_MethodTable* de = ref_array_element_for_value_copy(arr_mt);
    if (!de) return false;
    if (de == &csrt_Object_MT.header || de == &csrt_ValueType_MT.header) return true;
    if (is_nullable) return false;
    if (!value_mt) return false;
    csrt_Object dummy = { .mt = value_mt };
    return csrt_isinst_class(&dummy, de) != NULL;
}

static uint32_t array_primitive_kind(const csrt_MethodTable* mt) {
    const char* n = csrt_mt_name(mt);
    if (!n || strncmp(n, "System.", 7) != 0) return 0;
    const char* s = n + 7;
    switch (s[0]) {
        case 'B':
            if (strcmp(s, "Boolean[]") == 0) return CSRT_KIND_Boolean;
            if (strcmp(s, "Byte[]") == 0) return CSRT_KIND_Byte;
            return 0;
        case 'C':
            return strcmp(s, "Char[]") == 0 ? CSRT_KIND_Char : 0;
        case 'D':
            return strcmp(s, "Double[]") == 0 ? CSRT_KIND_Double : 0;
        case 'I':
            if (strcmp(s, "Int32[]") == 0) return CSRT_KIND_Int32;
            if (strcmp(s, "Int64[]") == 0) return CSRT_KIND_Int64;
            if (strcmp(s, "Int16[]") == 0) return CSRT_KIND_Int16;
            if (strcmp(s, "IntPtr[]") == 0) return CSRT_KIND_IntPtr;
            return 0;
        case 'S':
            if (strcmp(s, "SByte[]") == 0) return CSRT_KIND_SByte;
            if (strcmp(s, "Single[]") == 0) return CSRT_KIND_Single;
            return 0;
        case 'U':
            if (strcmp(s, "UInt32[]") == 0) return CSRT_KIND_UInt32;
            if (strcmp(s, "UInt64[]") == 0) return CSRT_KIND_UInt64;
            if (strcmp(s, "UInt16[]") == 0) return CSRT_KIND_UInt16;
            if (strcmp(s, "UIntPtr[]") == 0) return CSRT_KIND_UIntPtr;
            return 0;
        default:
            return 0;
    }
}

static bool is_primitive_reinterpret(uint32_t s, uint32_t d) {
    return (s == CSRT_KIND_SByte && d == CSRT_KIND_Byte) || (s == CSRT_KIND_Byte && d == CSRT_KIND_SByte)
        || (s == CSRT_KIND_Int16 && d == CSRT_KIND_UInt16) || (s == CSRT_KIND_UInt16 && d == CSRT_KIND_Int16)
        || (s == CSRT_KIND_Char && d == CSRT_KIND_UInt16) || (s == CSRT_KIND_UInt16 && d == CSRT_KIND_Char)
        || (s == CSRT_KIND_Int32 && d == CSRT_KIND_UInt32) || (s == CSRT_KIND_UInt32 && d == CSRT_KIND_Int32)
        || (s == CSRT_KIND_Int64 && d == CSRT_KIND_UInt64) || (s == CSRT_KIND_UInt64 && d == CSRT_KIND_Int64)
        || (s == CSRT_KIND_IntPtr && d == CSRT_KIND_UIntPtr) || (s == CSRT_KIND_UIntPtr && d == CSRT_KIND_IntPtr);
}

static bool is_primitive_widen(uint32_t s, uint32_t d) {
    switch (s) {
        case CSRT_KIND_Char:
            return d == CSRT_KIND_Int32 || d == CSRT_KIND_UInt32 || d == CSRT_KIND_Int64 || d == CSRT_KIND_UInt64
                || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_SByte:
            return d == CSRT_KIND_Int16 || d == CSRT_KIND_Int32 || d == CSRT_KIND_Int64
                || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_Byte:
            return d == CSRT_KIND_Char || d == CSRT_KIND_Int16 || d == CSRT_KIND_UInt16
                || d == CSRT_KIND_Int32 || d == CSRT_KIND_UInt32 || d == CSRT_KIND_Int64 || d == CSRT_KIND_UInt64
                || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_Int16:
            return d == CSRT_KIND_Int32 || d == CSRT_KIND_Int64 || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_UInt16:
            return d == CSRT_KIND_Int32 || d == CSRT_KIND_UInt32 || d == CSRT_KIND_Int64 || d == CSRT_KIND_UInt64
                || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_Int32:
            return d == CSRT_KIND_Int64 || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_UInt32:
            return d == CSRT_KIND_Int64 || d == CSRT_KIND_UInt64 || d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_Int64:
        case CSRT_KIND_UInt64:
            return d == CSRT_KIND_Single || d == CSRT_KIND_Double;
        case CSRT_KIND_Single:
            return d == CSRT_KIND_Double;
        default:
            return false;
    }
}

static void widen_primitive_elements(const uint8_t* src, uint32_t sk, uint8_t* dst, uint32_t dk, int64_t length) {
    if (sk == CSRT_KIND_Single) {
        for (int64_t i = 0; i < length; i++) {
            float v;
            memcpy(&v, src + (size_t)i * 4, 4);
            double r = (double)v;
            memcpy(dst + (size_t)i * 8, &r, 8);
        }
        return;
    }
    bool is_signed = sk == CSRT_KIND_SByte || sk == CSRT_KIND_Int16 || sk == CSRT_KIND_Int32 || sk == CSRT_KIND_Int64;
    if (is_signed) {
        for (int64_t i = 0; i < length; i++) {
            int64_t sv = 0;
            if (sk == CSRT_KIND_SByte) { int8_t v; memcpy(&v, src + i, 1); sv = v; }
            else if (sk == CSRT_KIND_Int16) { int16_t v; memcpy(&v, src + (size_t)i * 2, 2); sv = v; }
            else if (sk == CSRT_KIND_Int32) { int32_t v; memcpy(&v, src + (size_t)i * 4, 4); sv = v; }
            else { memcpy(&sv, src + (size_t)i * 8, 8); }
            if (dk == CSRT_KIND_Int16) { int16_t r = (int16_t)sv; memcpy(dst + (size_t)i * 2, &r, 2); }
            else if (dk == CSRT_KIND_Int32) { int32_t r = (int32_t)sv; memcpy(dst + (size_t)i * 4, &r, 4); }
            else if (dk == CSRT_KIND_Int64) { memcpy(dst + (size_t)i * 8, &sv, 8); }
            else if (dk == CSRT_KIND_Single) { float r = (float)sv; memcpy(dst + (size_t)i * 4, &r, 4); }
            else { double r = (double)sv; memcpy(dst + (size_t)i * 8, &r, 8); }
        }
        return;
    }
    for (int64_t i = 0; i < length; i++) {
        uint64_t uv = 0;
        if (sk == CSRT_KIND_Byte) { uv = src[i]; }
        else if (sk == CSRT_KIND_Char || sk == CSRT_KIND_UInt16) { uint16_t v; memcpy(&v, src + (size_t)i * 2, 2); uv = v; }
        else if (sk == CSRT_KIND_UInt32) { uint32_t v; memcpy(&v, src + (size_t)i * 4, 4); uv = v; }
        else { memcpy(&uv, src + (size_t)i * 8, 8); }
        if (dk == CSRT_KIND_Char || dk == CSRT_KIND_UInt16) { uint16_t r = (uint16_t)uv; memcpy(dst + (size_t)i * 2, &r, 2); }
        else if (dk == CSRT_KIND_Int16) { int16_t r = (int16_t)uv; memcpy(dst + (size_t)i * 2, &r, 2); }
        else if (dk == CSRT_KIND_Int32) { int32_t r = (int32_t)uv; memcpy(dst + (size_t)i * 4, &r, 4); }
        else if (dk == CSRT_KIND_UInt32) { uint32_t r = (uint32_t)uv; memcpy(dst + (size_t)i * 4, &r, 4); }
        else if (dk == CSRT_KIND_Int64) { int64_t r = (int64_t)uv; memcpy(dst + (size_t)i * 8, &r, 8); }
        else if (dk == CSRT_KIND_UInt64) { memcpy(dst + (size_t)i * 8, &uv, 8); }
        else if (dk == CSRT_KIND_Single) { float r = (float)uv; memcpy(dst + (size_t)i * 4, &r, 4); }
        else { double r = (double)uv; memcpy(dst + (size_t)i * 8, &r, 8); }
    }
}

/// Array.Copy when at least one operand's static type is System.Array.
/// Returns 0 if handled (or threw), 1 for 1D value-type -> reference-type boxing,
/// 2 for 1D reference-type -> value-type unboxing not handled here, 3 for unsupported MD copy.
int32_t csrt_array_copy_untyped(void* source, int64_t source_index, void* destination, int64_t destination_index, int64_t length) {
    const csrt_MethodTable* from = ((csrt_Object*)source)->mt;
    const csrt_MethodTable* to = ((csrt_Object*)destination)->mt;
    if ((from->flags & CSRT_MT_MDARRAY) || (to->flags & CSRT_MT_MDARRAY)) {
        if (from != to) return 3;
        size_t elem = from->instance_size;
        if (elem == 0) elem = (from->flags & CSRT_MT_REFERENCE_ELEMENTS) ? sizeof(void*) : 0;
        if (elem == 0) return 3;
        uint8_t* s = (uint8_t*)csrt_array_data(source) + (size_t)source_index * elem;
        uint8_t* d = (uint8_t*)csrt_array_data(destination) + (size_t)destination_index * elem;
        if (length > 0) {
            size_t bytes = (size_t)length * elem;
            bool has_refs = !(to->flags & CSRT_MT_NO_REFERENCES);
            if (has_refs) CSRT_DIRTY_BEFORE(d, bytes);
            memmove(d, s, bytes);
            if (has_refs) CSRT_DIRTY_AFTER(d, bytes);
        }
        return 0;
    }
    if (from == to) {
        size_t elem = from->reserved ? (size_t)from->reserved : ((from->flags & CSRT_MT_REFERENCE_ELEMENTS) ? sizeof(void*) : 0);
        if (elem == 0) return 3;
        uint8_t* s = ((csrt_Array*)source)->data + (size_t)source_index * elem;
        uint8_t* d = ((csrt_Array*)destination)->data + (size_t)destination_index * elem;
        if (length > 0) {
            size_t bytes = (size_t)length * elem;
            bool has_refs = !(to->flags & CSRT_MT_NO_REFERENCES);
            if (has_refs) CSRT_DIRTY_BEFORE(d, bytes);
            memmove(d, s, bytes);
            if (has_refs) CSRT_DIRTY_AFTER(d, bytes);
        }
        return 0;
    }
    bool from_ref = (from->flags & CSRT_MT_REFERENCE_ELEMENTS) != 0;
    bool to_ref = (to->flags & CSRT_MT_REFERENCE_ELEMENTS) != 0;
    if (from_ref && to_ref) {
        csrt_array_copy_checked(source, source_index, destination, destination_index, length, NULL);
        return 0;
    }
    if (!from_ref && !to_ref) {
        if (!from->reserved || !to->reserved) return 3;
        uint32_t sk = array_primitive_kind(from);
        uint32_t dk = array_primitive_kind(to);
        uint32_t scls = (from->flags >> CSRT_MT_ELEMENT_CLASS_SHIFT) & 15u;
        uint32_t dcls = (to->flags >> CSRT_MT_ELEMENT_CLASS_SHIFT) & 15u;
        // The CLR copies between integral element types of one normalized type as is: int[] and uint[] (handled by
        // is_primitive_reinterpret), an enum and its underlying type, or two enums of the same underlying size
        // (Array.CopyImpl: enums count as primitives of their underlying type).
        if (is_primitive_reinterpret(sk, dk) || ((sk == 0 || dk == 0) && scls != 0 && scls == dcls)) {
            size_t elem = from->reserved;
            size_t bytes = (size_t)length * elem;
            if (bytes) memmove(((csrt_Array*)destination)->data + (size_t)destination_index * elem,
                               ((csrt_Array*)source)->data + (size_t)source_index * elem, bytes);
            return 0;
        }
        if (sk && dk && is_primitive_widen(sk, dk)) {
            widen_primitive_elements(((csrt_Array*)source)->data + (size_t)source_index * from->reserved, sk,
                                     ((csrt_Array*)destination)->data + (size_t)destination_index * to->reserved, dk, length);
            return 0;
        }
        csrt_throw_array_copy_mismatch();
        return 0;
    }
    if (!from_ref && to_ref) {
        if (to != &csrt_Array_MT.header) {
            const csrt_MethodTable* de = ref_array_element_for_value_copy(to);
            if (!ref_element_can_hold_any_value_type(de)) {
                csrt_throw_array_copy_mismatch();
                return 0;
            }
            if (de == &csrt_Enum_MT.header && array_primitive_kind(from) != 0) {
                csrt_throw_array_copy_mismatch();
                return 0;
            }
        }
        return 1;
    }
    const csrt_MethodTable* se = from == &csrt_Array_MT.header ? &csrt_Object_MT.header : ref_array_element_for_value_copy(from);
    if (!ref_element_can_hold_any_value_type(se)) {
        csrt_throw_array_copy_mismatch();
        return 0;
    }
    uint32_t dk = array_primitive_kind(to);
    if (se == &csrt_Enum_MT.header && dk != 0) {
        csrt_throw_array_copy_mismatch();
        return 0;
    }
    if (dk != 0 && to->reserved != 0 && (se == &csrt_Object_MT.header || se == &csrt_ValueType_MT.header)) {
        size_t elem = to->reserved;
        void** src_ptrs = (void**)((csrt_Array*)source)->data + source_index;
        uint8_t* dst_bytes = ((csrt_Array*)destination)->data + (size_t)destination_index * elem;
        for (int64_t i = 0; i < length; i++) {
            void* o = src_ptrs[i];
            if (!o || !(((csrt_Object*)o)->mt->flags & CSRT_MT_PRIMITIVE) || ((csrt_Object*)o)->mt->reserved != dk) {
                csrt_throw_invalid_cast_copy();
                return 0;
            }
            memcpy(dst_bytes + (size_t)i * elem, BOX_PAYLOAD(o), elem);
        }
        return 0;
    }
    return 2;
}

_Noreturn void csrt_unsupported_method(const char* message) {
    fflush(stdout);
    fprintf(stderr, "csharpc: fatal: %s\n", message);
    abort();
}

CSRT_THROWS static void invalid_cast(const csrt_MethodTable* from, const csrt_MethodTable* to) {
    csrt_throw_invalid_cast_from(from, to);
}

void* csrt_castclass(void* obj, const csrt_MethodTable* type) {
    if (obj && !isinst_core(obj, type, true)) {
#if defined(__wasm__) && !defined(CSRT_WASM_EXNREF)
        extern void* csrt_pending_exception;
        if (csrt_pending_exception) return NULL;
#endif
        invalid_cast(((csrt_Object*)obj)->mt, type);
    }
    return obj;
}

typedef csrt_String* (*csrt_ToStringFn)(void*);

csrt_String* csrt_object_to_string(void* obj) {
    if (!obj) return csrt_string_empty_object();
    const void* const* vtable = (const void* const*)(((csrt_Object*)obj)->mt + 1);
    return ((csrt_ToStringFn)vtable[CSRT_SLOT_TO_STRING])(obj);
}

csrt_String* csrt_object_to_string_default(void* obj) { return string_from_utf8(csrt_mt_name(((csrt_Object*)obj)->mt)); }
bool csrt_object_equals_default(void* self, void* other) { return self == other; }
int32_t csrt_object_get_hash_code_default(void* self) { return (int32_t)(((uintptr_t)self >> 3) * 2654435761u); }

// ---------------------------------------------------------------------------------------------
// Strings
// ---------------------------------------------------------------------------------------------
bool csrt_string_is_null_or_empty(csrt_String* s) { return !s || s->length == 0; }



/// string.Concat(a, b) and `a + b` as .NET's: an empty (or null) operand gives the other one itself, both empty give string.Empty
/// (#492). csrt_string_concat, below, always makes a new string (the runtime's own callers).
csrt_String* csrt_string_concat_net(csrt_String* a, csrt_String* b) {
    if (!a || a->length == 0) return b && b->length ? b : EMPTY_STRING;
    if (!b || b->length == 0) return a;
    return csrt_string_concat(a, b);
}

csrt_String* csrt_string_concat(csrt_String* a, csrt_String* b) {
    int32_t la = a ? a->length : 0, lb = b ? b->length : 0;
    csrt_String* s = string_alloc((int64_t)la + lb);
    if (la) memcpy(s->chars, a->chars, sizeof(uint16_t) * (size_t)la);
    if (lb) memcpy(s->chars + la, b->chars, sizeof(uint16_t) * (size_t)lb);
    return s;
}

bool csrt_string_equals(csrt_String* a, csrt_String* b) {
    if (a == b) return true;
    if (!a || !b || a->length != b->length) return false;
    return memcmp(a->chars, b->chars, sizeof(uint16_t) * (size_t)a->length) == 0;
}

char* csrt_itoa_u64(uint64_t value, char* end) {
    static const char digits2[] =
        "00010203040506070809101112131415161718192021222324252627282930313233343536373839"
        "40414243444546474849505152535455565758596061626364656667686970717273747576777879"
        "8081828384858687888990919293949596979899";
    char* p = end;
    while (value >= 100) {
        unsigned r = (unsigned)(value % 100);
        value /= 100;
        *--p = digits2[r * 2 + 1];
        *--p = digits2[r * 2];
    }
    if (value >= 10) {
        *--p = digits2[value * 2 + 1];
        *--p = digits2[value * 2];
    } else {
        *--p = (char)('0' + value);
    }
    return p;
}

char* csrt_itoa_i64(int64_t value, char* end) {
    if (value >= 0) return csrt_itoa_u64((uint64_t)value, end);
    char* p = csrt_itoa_u64(0 - (uint64_t)value, end);
    *--p = '-';
    return p;
}

static csrt_String* string_from_digits(const char* begin, const char* end) {
    csrt_String* s = string_alloc((int32_t)(end - begin));
    for (int32_t i = 0; begin + i < end; i++) s->chars[i] = (uint8_t)begin[i];
    return s;
}

csrt_String* csrt_string_from_i32(int32_t v) { char b[24]; return string_from_digits(csrt_itoa_i64(v, b + 24), b + 24); }
csrt_String* csrt_string_from_i64(int64_t v) { char b[24]; return string_from_digits(csrt_itoa_i64(v, b + 24), b + 24); }
csrt_String* csrt_string_from_u32(uint32_t v) { char b[24]; return string_from_digits(csrt_itoa_u64(v, b + 24), b + 24); }
csrt_String* csrt_string_from_u64(uint64_t v) { char b[24]; return string_from_digits(csrt_itoa_u64(v, b + 24), b + 24); }
csrt_String* csrt_string_from_bool(bool v) { return string_from_ascii(v ? "True" : "False"); }
csrt_String* csrt_string_from_char(uint16_t v) { csrt_String* s = string_alloc(1); s->chars[0] = v; return s; }

// ---------------------------------------------------------------------------------------------
// Console (UTF-16 -> UTF-8)
// ---------------------------------------------------------------------------------------------
#ifdef _WIN32
void csrt_win32_write_raw(FILE* f, const char* buf, size_t n) {
    intptr_t osf = _get_osfhandle(_fileno(f));
    if (osf == -1) return;
    HANDLE h = (HANDLE)osf;
    size_t sent = 0;
    while (sent < n) {
        DWORD chunk = (n - sent) > 0x7fffffffU ? 0x7fffffffU : (DWORD)(n - sent);
        DWORD written = 0;
        if (!WriteFile(h, buf + sent, chunk, &written, NULL) || written == 0) break;
        sent += written;
    }
}

size_t csrt_win32_read_raw(char* buf, size_t n) {
    if (n == 0) return 0;
    intptr_t osf = _get_osfhandle(_fileno(stdin));
    HANDLE h = osf != -1 ? (HANDLE)osf : GetStdHandle(STD_INPUT_HANDLE);
    if (!h || h == INVALID_HANDLE_VALUE) return 0;
    DWORD chunk = n > 0x7fffffffU ? 0x7fffffffU : (DWORD)n;
    DWORD got = 0;
    if (!ReadFile(h, buf, chunk, &got, NULL)) return 0;
    return (size_t)got;
}
#elif !defined(__wasi__)
void csrt_posix_write_raw(FILE* f, const char* buf, size_t n) {
    int fd = fileno(f);
    if (fd < 0) return;
    size_t sent = 0;
    while (sent < n) {
        ssize_t w = write(fd, buf + sent, n - sent);
        if (w < 0) {
            if (errno == EINTR) continue;
            break;
        }
        if (w == 0) break;
        sent += (size_t)w;
    }
}
#endif

static void (*s_out_redirect)(const char*, size_t);
void csrt_console_set_out_hook(void (*hook)(const char*, size_t)) { __atomic_store_n(&s_out_redirect, hook, __ATOMIC_RELEASE); }

static void write_bytes_raw(FILE* f, const char* buf, size_t n) {
#ifdef _WIN32
    if (csrt_runtime_hosted) { csrt_win32_write_raw(f, buf, n); return; }
#elif !defined(__wasi__)
    if (csrt_runtime_hosted) { csrt_posix_write_raw(f, buf, n); return; }
#endif
    fwrite(buf, 1, n, f);
}

static void write_bytes(FILE* f, const char* buf, size_t n) {
    if (f == stdout) {
        void (*hook)(const char*, size_t) = __atomic_load_n(&s_out_redirect, __ATOMIC_ACQUIRE);
        if (hook) { hook(buf, n); return; }
    }
    write_bytes_raw(f, buf, n);
}

static void write_utf16_mode(FILE* f, const uint16_t* chars, int32_t length, bool raw) {
    char buf[1024];
    size_t pos = 0;
    for (int32_t i = 0; i < length; i++) {
        if (pos + 4 > sizeof buf) {
            if (raw) write_bytes_raw(f, buf, pos); else write_bytes(f, buf, pos);
            pos = 0;
        }
        uint32_t cp = chars[i];
        if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < length && chars[i + 1] >= 0xDC00 && chars[i + 1] <= 0xDFFF) {
            cp = 0x10000 + ((cp - 0xD800) << 10) + (chars[++i] - 0xDC00);
        } else if (cp >= 0xD800 && cp <= 0xDFFF) {
            cp = 0xFFFD;  // lone surrogate
        }
        if (cp < 0x80) buf[pos++] = (char)cp;
        else if (cp < 0x800) { buf[pos++] = (char)(0xC0 | (cp >> 6)); buf[pos++] = (char)(0x80 | (cp & 0x3F)); }
        else if (cp < 0x10000) {
            buf[pos++] = (char)(0xE0 | (cp >> 12)); buf[pos++] = (char)(0x80 | ((cp >> 6) & 0x3F)); buf[pos++] = (char)(0x80 | (cp & 0x3F));
        } else {
            buf[pos++] = (char)(0xF0 | (cp >> 18)); buf[pos++] = (char)(0x80 | ((cp >> 12) & 0x3F));
            buf[pos++] = (char)(0x80 | ((cp >> 6) & 0x3F)); buf[pos++] = (char)(0x80 | (cp & 0x3F));
        }
    }
    if (pos) { if (raw) write_bytes_raw(f, buf, pos); else write_bytes(f, buf, pos); }
}

static void write_utf16(FILE* f, const uint16_t* chars, int32_t length) {
    write_utf16_mode(f, chars, length, false);
}

void csrt_console_write_string_raw(csrt_String* s) {
    if (!s) return;
    write_utf16_mode(stdout, s->chars, s->length, true);
}
void csrt_console_newline_raw(void) {
    write_bytes_raw(stdout, CSRT_NEWLINE, sizeof CSRT_NEWLINE - 1);
#if !defined(__wasi__)
    if (!csrt_runtime_hosted) fflush(stdout);
#else
    fflush(stdout);
#endif
}
void csrt_console_write_string(csrt_String* s) { if (s) write_utf16(stdout, s->chars, s->length); }
static void write_digits(const char* begin, const char* end) { write_bytes(stdout, begin, (size_t)(end - begin)); }
void csrt_console_write_i32(int32_t v) { char b[24]; write_digits(csrt_itoa_i64(v, b + 24), b + 24); }
void csrt_console_write_i64(int64_t v) { char b[24]; write_digits(csrt_itoa_i64(v, b + 24), b + 24); }
void csrt_console_write_u32(uint32_t v) { char b[24]; write_digits(csrt_itoa_u64(v, b + 24), b + 24); }
void csrt_console_write_u64(uint64_t v) { char b[24]; write_digits(csrt_itoa_u64(v, b + 24), b + 24); }
void csrt_console_write_bool(bool v) { write_bytes(stdout, v ? "True" : "False", v ? 4 : 5); }
void csrt_console_write_char(uint16_t v) { write_utf16(stdout, &v, 1); }
// The end of every WriteLine: the line goes out now, as .NET's autoflushing Console.Out writes it.
void csrt_console_newline(void) {
    write_bytes(stdout, CSRT_NEWLINE, sizeof CSRT_NEWLINE - 1);
#if !defined(__wasi__)
    if (!csrt_runtime_hosted) fflush(stdout);
#else
    fflush(stdout);
#endif
}

// ---------------------------------------------------------------------------------------------
// Environment
// ---------------------------------------------------------------------------------------------
void csrt_set_exit_code(int32_t code);
void csrt_environment_exit(int32_t code) {
    csrt_set_exit_code(code); // the handlers see it as Environment.ExitCode
    process_exit_raise_once();
    fflush(stdout);
    exit(code);
}

int64_t csrt_environment_tick_count64(void) {
    struct timespec ts;
#ifdef CLOCK_MONOTONIC_COARSE
    clock_gettime(CLOCK_MONOTONIC_COARSE, &ts);
#else
    clock_gettime(CLOCK_MONOTONIC, &ts);
#endif
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

// ---------------------------------------------------------------------------------------------
// Boxing
// ---------------------------------------------------------------------------------------------

static csrt_String* box_to_string_Int32(void* o) { return csrt_string_from_i32(*(int32_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_Int64(void* o) { return csrt_string_from_i64(*(int64_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_UInt32(void* o) { return csrt_string_from_u32(*(uint32_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_UInt64(void* o) { return csrt_string_from_u64(*(uint64_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_Int16(void* o) { return csrt_string_from_i32(*(int16_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_UInt16(void* o) { return csrt_string_from_i32(*(uint16_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_Byte(void* o) { return csrt_string_from_i32(*(uint8_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_SByte(void* o) { return csrt_string_from_i32(*(int8_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_Double(void* o) { return csrt_string_from_f64(*(double*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_Single(void* o) { return csrt_string_from_f32(*(float*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_Boolean(void* o) { return csrt_string_from_bool(*(uint8_t*)BOX_PAYLOAD(o) != 0); }
static csrt_String* box_to_string_Char(void* o) { return csrt_string_from_char(*(uint16_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_IntPtr(void* o) { return csrt_string_from_i64((int64_t)*(intptr_t*)BOX_PAYLOAD(o)); }
static csrt_String* box_to_string_UIntPtr(void* o) { return csrt_string_from_u64((uint64_t)*(uintptr_t*)BOX_PAYLOAD(o)); }

// Boxed primitives: Equals(object) is true for a box of the same type holding an Equal value, and
// GetHashCode is the primitive's own .NET GetHashCode (deterministic, so programs can print it).
// double/float: NaN equals NaN and 0.0 equals -0.0 (double.Equals), and both hash alike.
static bool box_eq_Int32(int32_t a, int32_t b) { return a == b; }
static bool box_eq_Int64(int64_t a, int64_t b) { return a == b; }
static bool box_eq_UInt32(uint32_t a, uint32_t b) { return a == b; }
static bool box_eq_UInt64(uint64_t a, uint64_t b) { return a == b; }
static bool box_eq_Int16(int16_t a, int16_t b) { return a == b; }
static bool box_eq_UInt16(uint16_t a, uint16_t b) { return a == b; }
static bool box_eq_Byte(uint8_t a, uint8_t b) { return a == b; }
static bool box_eq_SByte(int8_t a, int8_t b) { return a == b; }
static bool box_eq_Double(double a, double b) { return a == b || (a != a && b != b); }
static bool box_eq_Single(float a, float b) { return a == b || (a != a && b != b); }
static bool box_eq_Boolean(bool a, bool b) { return a == b; }
static bool box_eq_Char(uint16_t a, uint16_t b) { return a == b; }
static bool box_eq_IntPtr(intptr_t a, intptr_t b) { return a == b; }
static bool box_eq_UIntPtr(uintptr_t a, uintptr_t b) { return a == b; }

static int32_t box_h_Int32(int32_t v) { return v; }
static int32_t box_h_Int64(int64_t v) { return (int32_t)v ^ (int32_t)(v >> 32); }
static int32_t box_h_UInt32(uint32_t v) { return (int32_t)v; }
static int32_t box_h_UInt64(uint64_t v) { return (int32_t)v ^ (int32_t)(v >> 32); }
static int32_t box_h_Int16(int16_t v) { return v; }
static int32_t box_h_UInt16(uint16_t v) { return v; }
static int32_t box_h_Byte(uint8_t v) { return v; }
static int32_t box_h_SByte(int8_t v) { return v; }
static int32_t box_h_Double(double v) {
    int64_t bits; memcpy(&bits, &v, sizeof bits);
    if ((((uint64_t)bits - 1) & 0x7FFFFFFFFFFFFFFFull) >= 0x7FEFFFFFFFFFFFFFull) bits &= 0x7FF0000000000000ll;
    return (int32_t)bits ^ (int32_t)(bits >> 32);
}
static int32_t box_h_Single(float v) {
    int32_t bits; memcpy(&bits, &v, sizeof bits);
    if ((((uint32_t)bits - 1) & 0x7FFFFFFFu) >= 0x7F7FFFFFu) bits &= 0x7F800000;
    return bits;
}
static int32_t box_h_Boolean(bool v) { return v ? 1 : 0; }
static int32_t box_h_Char(uint16_t v) { return (int32_t)v | ((int32_t)v << 16); }
// nint/nuint hash like the integer of their size (long/ulong on 64-bit targets).
static int32_t box_h_IntPtr(intptr_t v) { return sizeof v == 8 ? (int32_t)v ^ (int32_t)((int64_t)v >> 32) : (int32_t)v; }
static int32_t box_h_UIntPtr(uintptr_t v) { return sizeof v == 8 ? (int32_t)v ^ (int32_t)((uint64_t)v >> 32) : (int32_t)v; }

#define DEFINE_BOXED(Name, CType) \
    static bool box_equals_##Name(void* self, void* other) { \
        return other && ((csrt_Object*)other)->mt == ((csrt_Object*)self)->mt && \
               box_eq_##Name(*(CType*)BOX_PAYLOAD(self), *(CType*)BOX_PAYLOAD(other)); \
    } \
    static int32_t box_hash_##Name(void* self) { return box_h_##Name(*(CType*)BOX_PAYLOAD(self)); } \
    const csrt_BuiltinMethodTable csrt_Boxed_##Name##_MT = { \
        { &csrt_Object_MT.header, "System." #Name, 8 + sizeof(CType), \
          ((CSRT_KIND_##Name == CSRT_KIND_IntPtr || CSRT_KIND_##Name == CSRT_KIND_UIntPtr) ? 0u : CSRT_MT_NO_REFERENCES) | CSRT_MT_VALUE_TYPE | CSRT_MT_PRIMITIVE, \
          NULL, 0, CSRT_KIND_##Name }, \
        { (void*)box_to_string_##Name, (void*)box_equals_##Name, (void*)box_hash_##Name }, \
    };
CSRT_BOXED_TYPES(DEFINE_BOXED)

// The primitive a boxed value is, as the CLR's CorElementType (I4 = 8, ...); 0 for other types: boxed
// primitives and enums (ModuleCodeGen.EnumMethodTable) carry it in `reserved`.
static uint32_t boxed_element_kind(const csrt_MethodTable* mt) {
    return (mt->flags & (CSRT_MT_ENUM | CSRT_MT_PRIMITIVE)) ? mt->reserved : 0;
}

// Unboxing to Nullable<T> is exact in the CLR: a boxed enum is not an int? (nor an int a Color?).
void* csrt_unbox_exact(void* obj, const csrt_MethodTable* type) {
    if (!obj) csrt_throw_null_reference();
    if (((csrt_Object*)obj)->mt != type) invalid_cast(((csrt_Object*)obj)->mt, type);
    return BOX_PAYLOAD(obj);
}

void* csrt_unbox(void* obj, const csrt_MethodTable* type) {
    if (!obj) csrt_throw_null_reference();
    const csrt_MethodTable* mt = ((csrt_Object*)obj)->mt;
    // As in the CLR, an enum unboxes as its underlying primitive and vice versa (`(int)(object)Color.Red`),
    // and as another enum of the same underlying type; int and uint stay distinct.
    if (mt != type && (!((mt->flags | type->flags) & CSRT_MT_ENUM) || !boxed_element_kind(mt) || boxed_element_kind(mt) != boxed_element_kind(type)))
        invalid_cast(mt, type);
    return BOX_PAYLOAD(obj);
}

/// Shared IList.get_Item for tagged non-nullable value-type 1-D arrays (caller verified bounds).
void* csrt_array_box_element(void* array, int32_t index) {
    csrt_Array* a = (csrt_Array*)array;
    const csrt_MethodTable* mt = array_element(a->mt);
    uint32_t size = a->mt->reserved;
    void* box = csrt_alloc(mt, 8 + (int64_t)size);
    if (!box) return NULL;
    if (size) {
        bool has_refs = !(mt->flags & CSRT_MT_NO_REFERENCES);
        if (has_refs) CSRT_DIRTY_BEFORE(BOX_PAYLOAD(box), size);
        memcpy(BOX_PAYLOAD(box), a->data + (size_t)index * size, size);
        if (has_refs) CSRT_DIRTY_AFTER(BOX_PAYLOAD(box), size);
    }
    return box;
}

/// Shared IList.set_Item for tagged non-nullable value-type 1-D arrays (caller verified bounds);
/// returns false on type mismatch so corelib throws InvalidCastException.
bool csrt_array_unbox_element(void* array, int32_t index, void* value) {
    csrt_Array* a = (csrt_Array*)array;
    uint32_t size = a->mt->reserved;
    uint8_t* dst = a->data + (size_t)index * size;
    if (!value) {
        memset(dst, 0, size);
        return true;
    }
    const csrt_MethodTable* mt = array_element(a->mt);
    const csrt_MethodTable* vmt = ((csrt_Object*)value)->mt;
    // Array.SetValue / IList.set_Item accepts an enum into its underlying primitive array,
    // but not a raw primitive or another enum into an enum array.
    if (vmt != mt && (!((vmt->flags & CSRT_MT_ENUM) && (mt->flags & CSRT_MT_PRIMITIVE)) || !boxed_element_kind(vmt) || boxed_element_kind(vmt) != boxed_element_kind(mt)))
        return false;
    if (size) {
        bool has_refs = !(a->mt->flags & CSRT_MT_NO_REFERENCES);
        if (has_refs) CSRT_DIRTY_BEFORE(dst, size);
        memcpy(dst, BOX_PAYLOAD(value), size);
        if (has_refs) CSRT_DIRTY_AFTER(dst, size);
    }
    return true;
}

// Boxed enums (payload at offset 8, instance_size = 8 + payload size): Enum.Equals is a same-type,
// same-value test. Their GetHashCode, and both members of boxed structs, are generated per type
// (ModuleCodeGen.EnumMethodTable, ModuleCodeGen.StructEquality.cs).
bool csrt_valuetype_equals(void* self, void* other) {
    const csrt_MethodTable* mt = ((csrt_Object*)self)->mt;
    if (!other || ((csrt_Object*)other)->mt != mt) return false;
    return memcmp((char*)self + 8, (char*)other + 8, mt->instance_size - 8) == 0;
}

// Enum.HasFlag(flag): (value & flag) == flag on the underlying integers. Used when the IL front-end
// cannot see the enum type of a box (the flag is built across a branch merge, so Unboxed is lost).
bool csrt_enum_has_flag(void* self, void* flag) {
    static const csrt_MethodTable mt_argument_null = { NULL, "System.ArgumentNullException", 0, 0, NULL, 0, 0 };
    static const csrt_MethodTable mt_argument = { NULL, "System.ArgumentException", 0, 0, NULL, 0, 0 };
    if (!self) { csrt_throw_null_reference(); return false; }
    if (!flag) {
        csrt_throw(&mt_argument_null, csrt_string_from_utf8("Value cannot be null. (Parameter 'flag')"));
        return false;
    }
    const csrt_MethodTable* smt = ((csrt_Object*)self)->mt;
    const csrt_MethodTable* fmt = ((csrt_Object*)flag)->mt;
    if (!(smt->flags & CSRT_MT_ENUM) || !(fmt->flags & CSRT_MT_ENUM) || smt != fmt) {
        // .NET: "The argument type, 'Other', is not the same as the enum type 'Color'."
        const char* sn = csrt_mt_name(smt);
        const char* fn = csrt_mt_name(fmt);
        if (!sn) sn = "?";
        if (!fn) fn = "?";
        char message[512];
        snprintf(message, sizeof message,
            "The argument type, '%s', is not the same as the enum type '%s'.", fn, sn);
        csrt_throw(&mt_argument, csrt_string_from_utf8(message));
        return false;
    }
    size_t payload = smt->instance_size > 8 ? smt->instance_size - 8 : 0;
    uint64_t value = 0, bits = 0;
    if (payload > sizeof value) {
        csrt_throw(&mt_argument, csrt_string_from_utf8("Enum underlying type exceeds 64 bits."));
        return false;
    }
    memcpy(&value, (char*)self + 8, payload);
    memcpy(&bits, (char*)flag + 8, payload);
    return (value & bits) == bits;
}

// ---------------------------------------------------------------------------------------------
// Corelib exports (ADR 0008). Number formatting and parsing are C# (src/Csharpc/corelib/Number.*.cs);
// the compiler emits these symbols from the corelib whenever the program references the runtime
// code that calls them (boxed doubles, Enum.Parse, ...). These weak definitions only satisfy the
// linker in programs where that code is dead.
// ---------------------------------------------------------------------------------------------
_Noreturn static void missing_export(const char* name) {
    fprintf(stderr, "csrt: corelib export %s was not emitted\n", name);
    abort();
}
__attribute__((weak)) csrt_String* csrt_string_from_f64(double v) { (void)v; missing_export("csrt_string_from_f64"); }
__attribute__((weak)) csrt_String* csrt_string_from_f32(float v) { (void)v; missing_export("csrt_string_from_f32"); }
__attribute__((weak)) csrt_String* csrt_decimal_to_string(const void* d) { (void)d; missing_export("csrt_decimal_to_string"); }
__attribute__((weak)) int32_t csrt_decimal_compare(const void* a, const void* b) { (void)a; (void)b; missing_export("csrt_decimal_compare"); }
__attribute__((weak)) int32_t csrt_decimal_get_hash_code(const void* d) { (void)d; missing_export("csrt_decimal_get_hash_code"); }
__attribute__((weak)) csrt_String* csrt_int128_to_string(uint64_t lo, uint64_t hi) { (void)lo; (void)hi; missing_export("csrt_int128_to_string"); }
__attribute__((weak)) csrt_String* csrt_uint128_to_string(uint64_t lo, uint64_t hi) { (void)lo; (void)hi; missing_export("csrt_uint128_to_string"); }
__attribute__((weak)) csrt_String* csrt_timespan_to_string(int64_t ticks) { (void)ticks; missing_export("csrt_timespan_to_string"); }
__attribute__((weak)) csrt_String* csrt_datetime_to_string(int64_t ticks) { (void)ticks; missing_export("csrt_datetime_to_string"); }
// CultureInfo.GetFormat(typeof(DateTimeFormatInfo)): only programs that use DateTimeFormatInfo export the
// real one (corelib UpstreamGlobalization.cs); elsewhere no Type object can be DateTimeFormatInfo's.
__attribute__((weak)) void* csrt_culture_get_format_dtfi(void* culture, void* format_type) { (void)culture; (void)format_type; return NULL; }
// The corelib calls this one (a P/Invoke can't share the export's symbol).
void* csrt_culture_format_dtfi(void* culture, void* format_type) { return csrt_culture_get_format_dtfi(culture, format_type); }
__attribute__((weak)) csrt_String* csrt_timespan_format_with(int64_t ticks, csrt_String* f, void* p) { (void)ticks; (void)f; (void)p; missing_export("csrt_timespan_format_with"); }
__attribute__((weak)) csrt_String* csrt_datetime_format_with(int64_t d, csrt_String* f, void* p) { (void)d; (void)f; (void)p; missing_export("csrt_datetime_format_with"); }
