// csrt type: System.Type objects. One canonical Type object per method table, so
// typeof(X) == obj.GetType() is a pointer comparison. Names come from the method table's CLR
// name ("System.Int32", "Program+Nested", "MyNs.Point", "System.Int32[]"); everything else
// (IsGenericType, BaseType, IsAssignableFrom, Assembly, ...) from compile-time metadata tables
// (csrt_TypeInfo in csrt.h, emitted by ModuleCodeGen.TypeInfo.cs only for programs that ask).
//
// Throwing helpers return on wasm32 (CSRT_THROWS), so every throw below is followed by a return.
#ifdef __APPLE__
#define _DARWIN_C_SOURCE
#endif
#define _POSIX_C_SOURCE 200809L
#include "csrt.h"
#include "csrt_pthread.h"
#ifndef _WIN32
#include <sched.h>
#endif
#if defined(_WIN32)
#include <windows.h>
#elif !defined(__wasi__)
#include <sys/mman.h>
#if !defined(MAP_ANONYMOUS) && defined(MAP_ANON)
#define MAP_ANONYMOUS MAP_ANON
#endif
#endif

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// Zero-filled OS virtual allocation for temporary inflation scratch buffers and sparse index tables:
// bypasses glibc's raised M_MMAP_THRESHOLD (32 MiB, gc.c) so freed scratch returns directly to the OS
// instead of leaving trapped holes in [heap], and untouched slots stay demand-paged at 0 KiB RSS.
static void* type_os_alloc(size_t bytes) {
    if (!bytes) bytes = 1;
#if defined(_WIN32)
    return VirtualAlloc(NULL, bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
#elif defined(__wasi__)
    return calloc(1, bytes);
#else
    void* p = mmap(NULL, bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    return p == MAP_FAILED ? NULL : p;
#endif
}

static void type_os_free(void* p, size_t bytes) {
    if (!p) return;
    if (!bytes) bytes = 1;
#if defined(_WIN32)
    (void)bytes;
    VirtualFree(p, 0, MEM_RELEASE);
#elif defined(__wasi__)
    (void)bytes;
    free(p);
#else
    munmap(p, bytes);
#endif
}

// `info`: the type's metadata, cached on first use (info_of). `flags`: CSRT_TI_* flags, cached directly by csrt_type_flag
// and info_of with CSRT_TYPE_FLAGS_KNOWN so repeated flag checks avoid unpacking or locking. A Type object stands for one
// type for good, and the lookup by method table was most of Type.IsInstanceOfType and Type.BaseType in
// componentmodel_throughput (#349). The first two fields are what csrt.c's ArrayTypeObject and the compiler read.
typedef struct { const csrt_MethodTable* mt; const csrt_MethodTable* target; const struct csrt_TypeInfo* info; uint64_t flags; } TypeObject;
#define CSRT_TYPE_FLAGS_MASK (((uint64_t)1 << CSRT_TI_RANK_SHIFT) - 1)
#define CSRT_TYPE_FLAGS_KNOWN (1ull << 63)
#define CSRT_COLD __attribute__((minsize))

CSRT_COLD static csrt_String* type_to_string(void* o);
int32_t csrt_type_get_hash_code(void* o);
CSRT_COLD static void* type_virtual_unsupported(void);
// Type members reach the runtime through the compiler's Type handlers, not this vtable. A MemberInfo
// virtual called on a Type through a MemberInfo-typed reference lands in the slots after Object's:
// they throw instead of running whatever data would follow a three-slot vtable.
#define TYPE_MEMBERINFO_SLOTS 61
const struct { csrt_MethodTable header; void* vtable[3 + TYPE_MEMBERINFO_SLOTS]; } csrt_Type_MT = {
    { &csrt_Object_MT.header, "System.RuntimeType", sizeof(TypeObject), 0 },
    { (void*)type_to_string, (void*)csrt_object_equals_default, (void*)csrt_type_get_hash_code,
      [3 ... 3 + TYPE_MEMBERINFO_SLOTS - 1] = (void*)type_virtual_unsupported },
};

// Method tables sit at addresses whose low bits follow their sizes, so the bits above the alignment collide in runs
// (a probe sequence per run): a multiplicative hash spreads them, and the probes no longer depend on the layout.
static inline size_t mt_hash(const void* mt) { return (size_t)(((uint64_t)(uintptr_t)mt * 0x9E3779B97F4A7C15ull) >> 40); }

// Open-addressing cache starting in .bss (4096 slots, 0 bytes on disk); when load exceeds 75%,
// csrt_type_from_mt_slow grows into a GC-allocated csrt_Array (chained through s_types_backing so
// conservative GC scans every TypeObject* and keeps old tables alive for lock-free readers).
#define TYPE_CACHE_INITIAL_SIZE 4096
typedef struct { const csrt_MethodTable* key; TypeObject* value; } TypeCacheSlot;
typedef struct { size_t cap; TypeCacheSlot* slots; } TypeCacheTable;
static TypeCacheSlot s_types_initial[TYPE_CACHE_INITIAL_SIZE];
static TypeCacheTable s_initial_table = { TYPE_CACHE_INITIAL_SIZE, s_types_initial };
static TypeCacheTable* s_type_table = &s_initial_table;
static csrt_Array* s_types_backing;
static size_t s_types_count;
static pthread_mutex_t s_types_lock = PTHREAD_MUTEX_INITIALIZER;

static inline size_t type_cache_hash(const csrt_MethodTable* mt, size_t mask) {
    return ((uintptr_t)mt >> 4) & mask;
}

static TypeObject* type_cache_find_locked(const TypeCacheTable* tbl, const csrt_MethodTable* mt) {
    size_t mask = tbl->cap - 1;
    size_t h = type_cache_hash(mt, mask);
    for (size_t probe = 0; probe < tbl->cap; probe++, h = (h + 1) & mask) {
        const csrt_MethodTable* key = tbl->slots[h].key;
        if (!key) return NULL;
        if (key == mt) return tbl->slots[h].value;
    }
    return NULL;
}

// Runs once per type asked for: small code, not unrolled copies.
#define CSRT_ONCE_PER_TYPE __attribute__((noinline, minsize))

CSRT_ONCE_PER_TYPE static TypeObject* csrt_type_from_mt_slow(const csrt_MethodTable* mt) {
    // Allocate outside s_types_lock so a GC triggered by csrt_alloc never runs while holding it.
    TypeObject* candidate = csrt_alloc(&csrt_Type_MT.header, sizeof(TypeObject));
    if (!candidate) return NULL;
    candidate->target = mt;
    pthread_mutex_lock(&s_types_lock);
    for (;;) {
        TypeCacheTable* tbl = s_type_table;
        TypeObject* existing = type_cache_find_locked(tbl, mt);
        if (existing) {
            pthread_mutex_unlock(&s_types_lock);
            return existing;
        }
        if (s_types_count * 4 >= tbl->cap * 3) {
            size_t new_cap = tbl->cap * 2;
            pthread_mutex_unlock(&s_types_lock);
            csrt_Array* backing = csrt_new_array(sizeof(void*), (int64_t)(new_cap * 2 + 1));
            if (!backing) return NULL;
            TypeCacheTable* next = malloc(sizeof *next);
            if (!next) { csrt_throw_out_of_memory(NULL); return NULL; }
            pthread_mutex_lock(&s_types_lock);
            if (s_type_table->cap < new_cap) {
                TypeCacheTable* cur = s_type_table;
                TypeCacheSlot* slots = (TypeCacheSlot*)backing->data;
                size_t new_mask = new_cap - 1;
                CSRT_DIRTY_BEFORE(slots, new_cap * sizeof(TypeCacheSlot));
                for (size_t i = 0; i < cur->cap; i++) {
                    const csrt_MethodTable* k = cur->slots[i].key;
                    if (!k) continue;
                    size_t h = type_cache_hash(k, new_mask);
                    while (slots[h].key) h = (h + 1) & new_mask;
                    slots[h] = cur->slots[i];
                }
                CSRT_DIRTY_AFTER(slots, new_cap * sizeof(TypeCacheSlot));
                CSRT_STORE_REF(((void**)backing->data)[new_cap * 2], s_types_backing);
                s_types_backing = backing;
                next->cap = new_cap;
                next->slots = slots;
                __atomic_store_n(&s_type_table, next, __ATOMIC_RELEASE);
            } else {
                free(next);
            }
            continue;
        }
        size_t mask = tbl->cap - 1;
        size_t h = type_cache_hash(mt, mask);
        while (tbl->slots[h].key) h = (h + 1) & mask;
        // Publish value before release-storing key so lock-free readers never observe a NULL value.
        if (tbl != &s_initial_table) CSRT_STORE_REF(tbl->slots[h].value, candidate);
        else tbl->slots[h].value = candidate;
        __atomic_store_n(&tbl->slots[h].key, mt, __ATOMIC_RELEASE);
        s_types_count++;
        pthread_mutex_unlock(&s_types_lock);
        return candidate;
    }
}

TypeObject* csrt_type_from_mt(const csrt_MethodTable* mt) {
    TypeCacheTable* tbl = __atomic_load_n(&s_type_table, __ATOMIC_ACQUIRE);
    size_t mask = tbl->cap - 1;
    size_t h = type_cache_hash(mt, mask);  // the hot path: a shift (the indexes below spread better, once per type)
    for (size_t probe = 0; probe < tbl->cap; probe++, h = (h + 1) & mask) {
        const csrt_MethodTable* key = __atomic_load_n(&tbl->slots[h].key, __ATOMIC_ACQUIRE);
        if (!key) break;
        if (key == mt) return __atomic_load_n(&tbl->slots[h].value, __ATOMIC_ACQUIRE);
    }
    return csrt_type_from_mt_slow(mt);
}

/// `t == typeof(X)` without looking X's Type object up: Type objects are canonical per method table, so t is that object exactly
/// when it is a runtime Type whose target is X's method table (a Type subclass of the program's is never equal to it).
bool csrt_type_is_mt(const TypeObject* t, const csrt_MethodTable* mt) {
    return t && t->mt == &csrt_Type_MT.header && t->target == mt;
}

TypeObject* csrt_type_of_object(void* obj) {
    if (!obj) csrt_throw_null_reference();
    return csrt_type_from_mt(((csrt_Object*)obj)->mt);
}

static csrt_String* from_utf8(const char* p, size_t n) { return csrt_string_from_utf8_n(p, n); }

static const char* full_name(TypeObject* t) {
    if (!t) { csrt_throw_null_reference(); return ""; }
    const char* name = csrt_mt_name(t->target);
    return name ? name : "";
}

/// Type.ToString() (and Type.FullName of non-generic types): "Program+Nested", "System.Int32[]",
/// "System.Collections.Generic.List`1[System.Int32]".
csrt_String* csrt_type_full_name(TypeObject* t) { const char* n = full_name(t); return from_utf8(n, strlen(n)); }

/// Suffix offset (relative to n) when `n` names a function pointer or array/pointer/byref thereof, else SIZE_MAX.
static size_t fnptr_suffix_start(const char* n, size_t len) {
    size_t end = len;
    while (end > 0) {
        char c = n[end - 1];
        if (c == '*' || c == '&') {
            end--;
            continue;
        }
        if (c == ']') {
            size_t i = end - 1;
            while (i > 0 && (n[i - 1] == ',' || n[i - 1] == '*')) i--;
            if (i > 0 && n[i - 1] == '[') {
                end = i - 1;
                continue;
            }
        }
        break;
    }
    return (end > 0 && n[end - 1] == ')') ? end : (size_t)-1;
}

/// Type.Name: the last '.'/'+' separated component, without generic arguments but with array and
/// pointer suffixes ("System.Collections.Generic.List`1[System.Int32][]" -> "List`1[]").
csrt_String* csrt_type_name(TypeObject* t) {
    const char* n = full_name(t);
    size_t len = strlen(n);
    if (t->target->flags & CSRT_MT_FUNCTION_POINTER) return from_utf8("", 0);
    size_t fnptr_suffix = fnptr_suffix_start(n, len);
    if (fnptr_suffix != (size_t)-1) return from_utf8(n + fnptr_suffix, len - fnptr_suffix);
    char stack[256];
    char* buf = len < sizeof stack ? stack : malloc(len + 1);
    if (!buf) { csrt_throw_out_of_memory(NULL); return NULL; }
    size_t out = 0, start = 0;
    for (size_t i = 0; i < len; i++) {
        // A generic argument list: '[' not followed by ']', ',' or '*' (those are array ranks).
        if (n[i] == '[' && n[i + 1] != ']' && n[i + 1] != ',' && n[i + 1] != '*') {
            for (int depth = 0; i < len; i++) {
                if (n[i] == '[') depth++;
                else if (n[i] == ']' && --depth == 0) break;
            }
            continue;
        }
        if (n[i] == '.' || n[i] == '+') start = out + 1;
        buf[out++] = n[i];
    }
    csrt_String* r = from_utf8(buf + start, out - start);
    if (buf != stack) free(buf);
    return r;
}

static const csrt_TypeInfoTable* s_table;  // the program's metadata, registered by the first query
static const csrt_TypeInfo* lookup_info(const csrt_MethodTable* mt);

/// Type.Namespace: the part of the top-level type name before its last '.'; null if none. Generic
/// parameters (only reachable through the metadata) report their declaring type's namespace.
csrt_String* csrt_type_namespace(TypeObject* t) {
    const char* n = full_name(t);
    if (t->target->flags & CSRT_MT_FUNCTION_POINTER) return NULL;
    if (fnptr_suffix_start(n, strlen(n)) != (size_t)-1) return NULL;
    if (t && __atomic_load_n(&s_table, __ATOMIC_ACQUIRE)) {
        const csrt_TypeInfo* info = lookup_info(t->target);
        if (info && (info->flags & CSRT_TI_BYREF)) return csrt_type_namespace(csrt_type_from_mt(info->element));
        if (info && (info->flags & CSRT_TI_GENERIC_PARAMETER))
            return info->namespace_name ? csrt_string_from_utf8(info->namespace_name) : NULL;
    }
    const char* end = NULL;
    for (const char* p = n; *p && *p != '+' && *p != '['; p++)
        if (*p == '.') end = p;
    return end ? from_utf8(n, (size_t)(end - n)) : NULL;
}

CSRT_COLD static csrt_String* type_to_string(void* o) { return csrt_type_full_name(o); }

/// Type.GetHashCode(): Type objects are canonical per method table, so the method table's address identifies one as well as the
/// object's would. Mixed (Fibonacci hashing) rather than taken as is: Dictionary<Type, ...> and Hashtable buckets then don't depend
/// on where the program's method tables and Type objects happen to lie (aligned addresses collide in runs). Only the program's own
/// types reach it, never an input. NativeAOT's differs from RuntimeHelpers.GetHashCode(type) too (the JIT's is that).
int32_t csrt_type_get_hash_code(void* o) {
    return (int32_t)(((uint64_t)(uintptr_t)((TypeObject*)o)->target * 0x9E3779B97F4A7C15ull) >> 32);
}

static bool mt_is_assignable(const csrt_MethodTable* mt, const csrt_MethodTable* target) {
    for (const csrt_MethodTable* m = mt; m; m = m->base)
        if (m == target) return true;
    for (uint32_t i = 0; i < mt->interface_count; i++)
        if (mt->interfaces[i].interface_type == target) return true;
    if ((target->flags & CSRT_MT_INTERFACE) && csrt_tagged_array_interface_slots(mt, target)) return true;
    return target == &csrt_Object_MT.header;
}

/// CoreIntrinsics.IsInstanceOfType (System.Text.Json): obj's class or one of its bases, or an
/// interface it implements. Needs no metadata table.
bool csrt_type_is_instance(TypeObject* t, void* obj) {
    if (!t) { csrt_throw_null_reference(); return false; }
    if (!obj) return false;
    const csrt_MethodTable* mt = ((csrt_Object*)obj)->mt;
    if (mt_is_assignable(mt, t->target)) return true;
    return (t->target->flags & CSRT_MT_INTERFACE) && (mt->flags & CSRT_MT_DYNAMIC_CASTABLE)
        && csrt_dynamic_is_implemented(obj, t->target, false);
}

// ============================================================================================
// Type metadata: System.Type reflection over the compile-time tables
// ============================================================================================

static const csrt_MethodTable mt_not_supported = { NULL, "System.NotSupportedException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_invalid_operation = { NULL, "System.InvalidOperationException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_argument = { NULL, "System.ArgumentException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_argument_null = { NULL, "System.ArgumentNullException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_type_load = { NULL, "System.TypeLoadException", 0, 0, NULL, 0, 0 };

// mt -> table entry, open addressing over pointers into the constant table. A program has at most
// one table of each kind, so each index is built once.
typedef struct { const void** slots; size_t mask; } Index;

CSRT_ONCE_PER_TYPE static void build_index_slow(Index* index, const void* entries, int64_t count, size_t stride) {
    if (__atomic_load_n(&index->slots, __ATOMIC_ACQUIRE)) return;
    size_t size = 16;
    while (size < (size_t)count * 2) size <<= 1;
    const void** slots = calloc(size, sizeof *slots);
    if (!slots) { csrt_throw_out_of_memory(NULL); return; }
    for (int64_t i = 0; i < count; i++) {
        const void* entry = (const char*)entries + (size_t)i * stride;
        const csrt_MethodTable* key = *(const csrt_MethodTable* const*)entry;
        size_t h = mt_hash(key) & (size - 1);
        while (slots[h]) h = (h + 1) & (size - 1);
        slots[h] = entry;
    }
    // Racing threads build identical indexes; the first one published wins.
    __atomic_store_n(&index->mask, size - 1, __ATOMIC_RELAXED);
    const void** expected = NULL;
    if (!__atomic_compare_exchange_n(&index->slots, &expected, slots, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
        free(slots);
}

static inline void build_index(Index* index, const void* entries, int64_t count, size_t stride) {
    if (__builtin_expect(!__atomic_load_n(&index->slots, __ATOMIC_ACQUIRE), 0))
        build_index_slow(index, entries, count, stride);
}

static inline const void* index_find(const Index* index, const csrt_MethodTable* mt) {
    const void** slots = __atomic_load_n(&index->slots, __ATOMIC_ACQUIRE);
    if (!slots) return NULL;
    size_t mask = __atomic_load_n(&index->mask, __ATOMIC_RELAXED);
    for (size_t h = mt_hash(mt) & mask;; h = (h + 1) & mask) {
        const void* entry = __atomic_load_n(&slots[h], __ATOMIC_ACQUIRE);
        if (!entry || *(const csrt_MethodTable* const*)entry == mt) return entry;
    }
}

static Index s_type_index;  // method table -> its place in the metadata table's `types`
static Index s_info_index;  // method table -> its csrt_TypeInfo: those asked for so far (sized for all of them)
static Index s_name_index;

static const csrt_TypeInfo* synthesized_info_for(const csrt_MethodTable* mt); // below, with CreateInstance

/// An interface made from a lazy interface record: its method table, then its metadata.
typedef struct {
    csrt_MethodTable mt;
    csrt_TypeInfo info;
    const char* name;       // lazy_names[k]
    const char* full_name;  // Type.FullName, composed on first use
} SynthesizedInterface;

/// Synthesized T[] TypeInfo entries for Array.CreateInstance / MakeArrayType when the program never
/// named T[] at compile time (DI / configuration binders). Compile-time tables stay preferred.
typedef csrt_SynthesizedArray SynthesizedArray;

/// By-ref types ("System.Int32&") exist only for reflection: csrt makes one per element type that is asked for.
typedef struct SynthesizedByRef {
    csrt_MethodTable mt;
    csrt_TypeInfo info;
    struct SynthesizedByRef* next;
    const char* full_name;  // Type.FullName, composed on first use
} SynthesizedByRef;

static const csrt_MethodTable** s_lazy_mts;  // per lazy interface of the program's table

// Inflated copy of compressed TypeInfo records, refs, names, and lazy_names (ModuleCodeGen.TypeInfo.cs). Small binaries
// emit uncompressed tables and never call csrt_typeinfo_enable_compression(), so LTO strips the inflater.
typedef struct {
    const csrt_TypeRecord* records;
    const uint32_t* refs;
    const csrt_TypeNames* names;
    const char* const* lazy_names;
    uint32_t refs_count;
    uint32_t names_count;
} InflatedTypeInfo;

static const InflatedTypeInfo* s_inflated_ti;
static const InflatedTypeInfo* (*s_ti_inflater)(const csrt_TypeInfoTable* table);

static inline uint32_t ti_read_le32(const uint8_t* p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

CSRT_COLD static const InflatedTypeInfo* inflate_typeinfo_data(const csrt_TypeInfoTable* table) {
    const InflatedTypeInfo* cached = __atomic_load_n(&s_inflated_ti, __ATOMIC_ACQUIRE);
    if (cached) return cached;
    if (table->comp_size < 16 || !table->records) {
        fflush(stdout);
        fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    const uint8_t* blob = (const uint8_t*)table->records;
    uint32_t refs_count = ti_read_le32(blob);
    uint32_t names_count = ti_read_le32(blob + 4);
    uint32_t string_count = ti_read_le32(blob + 8);
    uint32_t str_bytes = ti_read_le32(blob + 12);
    if ((string_count == 0) != (str_bytes == 0) || (size_t)str_bytes < (size_t)string_count) {
        fflush(stdout);
        fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    size_t total_records = (size_t)table->count + (size_t)table->lazy_count;
    if (total_records > SIZE_MAX / 9u || (size_t)names_count > SIZE_MAX / 2u) abort();
    size_t record_words = total_records * 9u;
    size_t names_words = (size_t)names_count * 2u;
    size_t lazy_words = (size_t)table->lazy_count;
    if (record_words > SIZE_MAX - (size_t)refs_count
        || record_words + (size_t)refs_count > SIZE_MAX - names_words
        || record_words + (size_t)refs_count + names_words > SIZE_MAX - lazy_words) abort();
    size_t total_words = record_words + (size_t)refs_count + names_words + lazy_words;
    if (total_words > SIZE_MAX / 4u) abort();
    size_t words_bytes = total_words * 4u;
    if (words_bytes > SIZE_MAX - (size_t)str_bytes) abort();
    size_t raw_bytes = words_bytes + (size_t)str_bytes;
    size_t raw_alloc = raw_bytes ? raw_bytes : 1u;
    uint8_t* raw = type_os_alloc(raw_alloc);
    if (!raw) abort();
    if (raw_bytes && !csrt_inflate(blob + 16, (size_t)table->comp_size - 16u, raw, raw_bytes)) {
        type_os_free(raw, raw_alloc);
        fflush(stdout);
        fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    if (str_bytes > 0 && raw[raw_bytes - 1u] != '\0') {
        type_os_free(raw, raw_alloc);
        fflush(stdout);
        fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    if (total_records > SIZE_MAX / sizeof(csrt_TypeRecord)
        || (size_t)refs_count > SIZE_MAX / sizeof(uint32_t)
        || (size_t)names_count > SIZE_MAX / sizeof(csrt_TypeNames)
        || lazy_words > SIZE_MAX / sizeof(const char*)) {
        type_os_free(raw, raw_alloc);
        abort();
    }
    size_t hdr_size = (sizeof(InflatedTypeInfo) + 7u) & ~(size_t)7u;
    size_t records_bytes = (total_records * sizeof(csrt_TypeRecord) + 7u) & ~(size_t)7u;
    size_t refs_bytes = ((size_t)refs_count * sizeof(uint32_t) + 7u) & ~(size_t)7u;
    size_t names_bytes = ((size_t)names_count * sizeof(csrt_TypeNames) + 7u) & ~(size_t)7u;
    size_t lazy_bytes = (lazy_words * sizeof(const char*) + 7u) & ~(size_t)7u;
    if (total_records * sizeof(csrt_TypeRecord) > SIZE_MAX - 7u
        || (size_t)refs_count * sizeof(uint32_t) > SIZE_MAX - 7u
        || (size_t)names_count * sizeof(csrt_TypeNames) > SIZE_MAX - 7u
        || lazy_words * sizeof(const char*) > SIZE_MAX - 7u
        || hdr_size > SIZE_MAX - records_bytes
        || hdr_size + records_bytes > SIZE_MAX - refs_bytes
        || hdr_size + records_bytes + refs_bytes > SIZE_MAX - names_bytes
        || hdr_size + records_bytes + refs_bytes + names_bytes > SIZE_MAX - lazy_bytes
        || hdr_size + records_bytes + refs_bytes + names_bytes + lazy_bytes > SIZE_MAX - (size_t)str_bytes) {
        type_os_free(raw, raw_alloc);
        abort();
    }
    uint8_t* mem = malloc(hdr_size + records_bytes + refs_bytes + names_bytes + lazy_bytes + (size_t)str_bytes);
    if (!mem) { type_os_free(raw, raw_alloc); abort(); }
    InflatedTypeInfo* out = (InflatedTypeInfo*)mem;
    csrt_TypeRecord* dst_records = (csrt_TypeRecord*)(mem + hdr_size);
    uint32_t* dst_refs = (uint32_t*)(mem + hdr_size + records_bytes);
    csrt_TypeNames* dst_names = (csrt_TypeNames*)(mem + hdr_size + records_bytes + refs_bytes);
    const char** dst_lazy = (const char**)(mem + hdr_size + records_bytes + refs_bytes + names_bytes);
    char* dst_strbuf = (char*)(mem + hdr_size + records_bytes + refs_bytes + names_bytes + lazy_bytes);
    size_t stride = total_records * 4u;
    for (size_t i = 0; i < total_records; i++) {
        size_t off = i * 4u;
        dst_records[i].flags_low    = ti_read_le32(raw + 0u * stride + off);
        dst_records[i].flags_high   = ti_read_le32(raw + 1u * stride + off);
        dst_records[i].base         = ti_read_le32(raw + 2u * stride + off);
        dst_records[i].element      = ti_read_le32(raw + 3u * stride + off);
        dst_records[i].definition   = ti_read_le32(raw + 4u * stride + off);
        dst_records[i].declaring    = ti_read_le32(raw + 5u * stride + off);
        dst_records[i].generic_args = ti_read_le32(raw + 6u * stride + off);
        dst_records[i].interfaces   = ti_read_le32(raw + 7u * stride + off);
        dst_records[i].names        = ti_read_le32(raw + 8u * stride + off);
    }
    const uint8_t* raw_refs = raw + record_words * 4u;
    for (size_t i = 0; i < (size_t)refs_count; i++)
        dst_refs[i] = ti_read_le32(raw_refs + i * 4u);
    if (str_bytes) memcpy(dst_strbuf, raw + words_bytes, str_bytes);
    const char** str_ptrs = NULL;
    if (string_count) {
        if ((size_t)string_count > SIZE_MAX / sizeof(const char*)) { type_os_free(raw, raw_alloc); free(mem); abort(); }
        str_ptrs = malloc((size_t)string_count * sizeof(const char*));
        if (!str_ptrs) { type_os_free(raw, raw_alloc); free(mem); abort(); }
        size_t pos = 0;
        for (uint32_t i = 0; i < string_count; i++) {
            if (pos >= (size_t)str_bytes) {
                free(str_ptrs); type_os_free(raw, raw_alloc); free(mem);
                fflush(stdout);
                fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
                abort();
            }
            str_ptrs[i] = dst_strbuf + pos;
            const char* nul = memchr(dst_strbuf + pos, '\0', (size_t)str_bytes - pos);
            if (!nul) {
                free(str_ptrs); type_os_free(raw, raw_alloc); free(mem);
                fflush(stdout);
                fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
                abort();
            }
            pos = (size_t)(nul - dst_strbuf) + 1u;
        }
        if (pos != (size_t)str_bytes) {
            free(str_ptrs); type_os_free(raw, raw_alloc); free(mem);
            fflush(stdout);
            fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
            abort();
        }
    }
    const uint8_t* raw_ns = raw + (record_words + (size_t)refs_count) * 4u;
    const uint8_t* raw_asm = raw_ns + (size_t)names_count * 4u;
    for (uint32_t i = 0; i < names_count; i++) {
        uint32_t ns_idx = ti_read_le32(raw_ns + (size_t)i * 4u);
        uint32_t asm_idx = ti_read_le32(raw_asm + (size_t)i * 4u);
        if (ns_idx > string_count || asm_idx > string_count) {
            free(str_ptrs); type_os_free(raw, raw_alloc); free(mem);
            fflush(stdout);
            fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
            abort();
        }
        dst_names[i].namespace_name = ns_idx ? str_ptrs[ns_idx - 1u] : NULL;
        dst_names[i].assembly = asm_idx ? str_ptrs[asm_idx - 1u] : NULL;
    }
    const uint8_t* raw_lazy = raw_asm + (size_t)names_count * 4u;
    for (size_t i = 0; i < lazy_words; i++) {
        uint32_t idx = ti_read_le32(raw_lazy + i * 4u);
        if (idx > string_count) {
            free(str_ptrs); type_os_free(raw, raw_alloc); free(mem);
            fflush(stdout);
            fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
            abort();
        }
        dst_lazy[i] = idx ? str_ptrs[idx - 1u] : NULL;
    }
    free(str_ptrs);
    type_os_free(raw, raw_alloc);
    for (size_t i = 0; i < total_records; i++) {
        const csrt_TypeRecord* r = &dst_records[i];
        bool ok = r->base <= table->type_count
            && r->element <= table->type_count
            && r->definition <= table->type_count
            && r->declaring <= table->type_count
            && (names_count == 0 ? r->names == 0 : r->names < names_count)
            && r->generic_args < refs_count
            && r->interfaces < refs_count;
        if (ok) {
            uint32_t gcount = dst_refs[r->generic_args];
            if ((uint64_t)r->generic_args + 1u + (uint64_t)gcount + 1u > (uint64_t)refs_count) ok = false;
            else {
                for (uint32_t k = 0; k < gcount; k++) {
                    if (dst_refs[r->generic_args + 1u + k] > table->type_count) { ok = false; break; }
                }
            }
        }
        if (ok) {
            uint32_t icount = dst_refs[r->interfaces];
            uint64_t max_itf = (uint64_t)table->type_count + (uint64_t)table->lazy_count;
            if ((uint64_t)r->interfaces + 1u + (uint64_t)icount > (uint64_t)refs_count) ok = false;
            else {
                for (uint32_t k = 0; k < icount; k++) {
                    if ((uint64_t)dst_refs[r->interfaces + 1u + k] > max_itf) { ok = false; break; }
                }
            }
        }
        if (!ok) {
            free(mem);
            fflush(stdout);
            fputs("csharpc: the type-info table is corrupt" CSRT_NEWLINE, stderr);
            abort();
        }
    }
    out->records = total_records ? dst_records : NULL;
    out->refs = refs_count ? dst_refs : NULL;
    out->names = names_count ? dst_names : NULL;
    out->lazy_names = lazy_words ? dst_lazy : NULL;
    out->refs_count = refs_count;
    out->names_count = names_count;
    const InflatedTypeInfo* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_inflated_ti, &expected, out, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(mem);
        return expected;
    }
    return out;
}

typedef struct {
    const csrt_MethodTable* const* types;
    const void* codes;
    const char* const* strings;
    const uint8_t* compositions;
    uint32_t string_count;
    uint32_t comp_bytes;
    uint32_t total_types;
} InflatedTypeNames;

static const InflatedTypeNames* s_inflated_names;
static const InflatedTypeNames* (*s_typename_inflater)(const csrt_TypeNameTable* names);

static inline uint16_t ti_read_le16(const uint8_t* p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

CSRT_COLD static const InflatedTypeNames* inflate_typename_table(const csrt_TypeNameTable* names) {
    const InflatedTypeNames* cached = __atomic_load_n(&s_inflated_names, __ATOMIC_ACQUIRE);
    if (cached) return cached;
    const csrt_CompressedTypeNames* comp = (const csrt_CompressedTypeNames*)names->codes;
    if (!comp || !names->compositions || !(names->flags & CSRT_TYPE_NAME_COMPRESSED)) {
        fflush(stdout);
        fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    bool codes16 = (names->flags & CSRT_TYPE_NAME_CODES16) != 0;
    bool shared_types = (names->flags & CSRT_TYPE_NAME_SHARED_TYPES) != 0;
    const csrt_TypeInfoTable* ti = shared_types ? (const csrt_TypeInfoTable*)names->strings : NULL;
    if (shared_types && (!ti || comp->total_types < names->count)) {
        fflush(stdout);
        fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    if (shared_types && ((size_t)comp->total_types > SIZE_MAX / 4u || (size_t)comp->total_types > SIZE_MAX / sizeof(const csrt_MethodTable*)))
        abort();
    size_t types_raw_bytes = shared_types ? (size_t)comp->total_types * 4u : 0u;
    size_t code_elem = codes16 ? 2u : 4u;
    if ((size_t)names->count > SIZE_MAX / code_elem) abort();
    size_t codes_bytes = (size_t)names->count * code_elem;
    if (types_raw_bytes > (size_t)comp->raw_size
        || codes_bytes > (size_t)comp->raw_size - types_raw_bytes
        || (size_t)comp->comp_bytes > (size_t)comp->raw_size - types_raw_bytes - codes_bytes) {
        fflush(stdout);
        fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    size_t str_bytes = (size_t)comp->raw_size - types_raw_bytes - codes_bytes - (size_t)comp->comp_bytes;
    size_t raw_alloc = comp->raw_size ? comp->raw_size : 1u;
    uint8_t* raw = type_os_alloc(raw_alloc);
    if (!raw) abort();
    if (comp->raw_size && !csrt_inflate(names->compositions, comp->comp_size, raw, comp->raw_size)) {
        type_os_free(raw, raw_alloc);
        fflush(stdout);
        fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    if (str_bytes > 0 && raw[types_raw_bytes + codes_bytes + comp->comp_bytes + str_bytes - 1u] != '\0') {
        type_os_free(raw, raw_alloc);
        fflush(stdout);
        fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    size_t hdr_size = (sizeof(InflatedTypeNames) + 7u) & ~(size_t)7u;
    size_t type_ptrs_bytes = shared_types ? ((((size_t)comp->total_types * sizeof(const csrt_MethodTable*)) + 7u) & ~(size_t)7u) : 0u;
    if ((size_t)comp->string_count > SIZE_MAX / sizeof(const char*)) { type_os_free(raw, raw_alloc); abort(); }
    size_t str_ptrs_bytes = (((size_t)comp->string_count * sizeof(const char*)) + 7u) & ~(size_t)7u;
    size_t codes_alloc = (codes_bytes + 7u) & ~(size_t)7u;
    if (hdr_size > SIZE_MAX - type_ptrs_bytes
        || hdr_size + type_ptrs_bytes > SIZE_MAX - str_ptrs_bytes
        || hdr_size + type_ptrs_bytes + str_ptrs_bytes > SIZE_MAX - codes_alloc
        || hdr_size + type_ptrs_bytes + str_ptrs_bytes + codes_alloc > SIZE_MAX - (size_t)comp->comp_bytes
        || hdr_size + type_ptrs_bytes + str_ptrs_bytes + codes_alloc + (size_t)comp->comp_bytes > SIZE_MAX - str_bytes) {
        type_os_free(raw, raw_alloc);
        abort();
    }
    size_t total = hdr_size + type_ptrs_bytes + str_ptrs_bytes + codes_alloc + (size_t)comp->comp_bytes + str_bytes;
    uint8_t* mem = malloc(total ? total : 1u);
    if (!mem) { type_os_free(raw, raw_alloc); abort(); }
    InflatedTypeNames* out = (InflatedTypeNames*)mem;
    const csrt_MethodTable** dst_types = shared_types ? (const csrt_MethodTable**)(mem + hdr_size) : NULL;
    const char** dst_strings = (const char**)(mem + hdr_size + type_ptrs_bytes);
    uint8_t* dst_codes = mem + hdr_size + type_ptrs_bytes + str_ptrs_bytes;
    uint8_t* dst_comp = dst_codes + codes_alloc;
    char* dst_strbuf = (char*)(dst_comp + comp->comp_bytes);
    if (shared_types) {
        uint32_t ti_count = ti->type_count;
        for (uint32_t i = 0; i < comp->total_types; i++) {
            uint32_t idx = ti_read_le32(raw + (size_t)i * 4u);
            if (idx < ti_count && ti->types) {
                dst_types[i] = ti->types[idx];
            } else if (idx >= ti_count && idx - ti_count < comp->extra_types_count && names->types) {
                dst_types[i] = names->types[idx - ti_count];
            } else {
                type_os_free(raw, raw_alloc);
                free(mem);
                fflush(stdout);
                fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
                abort();
            }
        }
    }
    if (codes16) {
        uint16_t* c16 = (uint16_t*)dst_codes;
        for (uint32_t i = 0; i < names->count; i++) c16[i] = ti_read_le16(raw + types_raw_bytes + (size_t)i * 2u);
    } else {
        uint32_t* c32 = (uint32_t*)dst_codes;
        for (uint32_t i = 0; i < names->count; i++) c32[i] = ti_read_le32(raw + types_raw_bytes + (size_t)i * 4u);
    }
    if (comp->comp_bytes) memcpy(dst_comp, raw + types_raw_bytes + codes_bytes, comp->comp_bytes);
    if (str_bytes) memcpy(dst_strbuf, raw + types_raw_bytes + codes_bytes + comp->comp_bytes, str_bytes);
    type_os_free(raw, raw_alloc);
    size_t pos = 0;
    for (uint32_t i = 0; i < comp->string_count; i++) {
        if (pos >= str_bytes) {
            free(mem);
            fflush(stdout);
            fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
            abort();
        }
        dst_strings[i] = dst_strbuf + pos;
        const char* nul = memchr(dst_strbuf + pos, '\0', str_bytes - pos);
        if (!nul) {
            free(mem);
            fflush(stdout);
            fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
            abort();
        }
        pos = (size_t)(nul - dst_strbuf) + 1u;
    }
    if (pos != str_bytes) {
        free(mem);
        fflush(stdout);
        fputs("csharpc: the type name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    out->types = shared_types ? (comp->total_types ? (const csrt_MethodTable* const*)dst_types : NULL) : names->types;
    out->codes = names->count ? (const void*)dst_codes : NULL;
    out->strings = comp->string_count ? (const char* const*)dst_strings : NULL;
    out->compositions = comp->comp_bytes ? (const uint8_t*)dst_comp : NULL;
    out->string_count = comp->string_count;
    out->comp_bytes = comp->comp_bytes;
    out->total_types = shared_types ? comp->total_types : 0;
    const InflatedTypeNames* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_inflated_names, &expected, out, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(mem);
        return expected;
    }
    return out;
}

void csrt_typeinfo_enable_compression(void) {
    s_ti_inflater = inflate_typeinfo_data;
    s_typename_inflater = inflate_typename_table;
}

static inline const InflatedTypeInfo* typeinfo_inflated(const csrt_TypeInfoTable* table) {
    const InflatedTypeInfo* inf = __atomic_load_n(&s_inflated_ti, __ATOMIC_ACQUIRE);
    if (__builtin_expect(!inf, 0)) {
        if (!s_ti_inflater) abort();
        inf = s_ti_inflater(table);
    }
    return inf;
}

static inline const csrt_TypeRecord* typeinfo_records(const csrt_TypeInfoTable* table) {
    return table->comp_size ? typeinfo_inflated(table)->records : table->records;
}

static inline const uint32_t* typeinfo_refs(const csrt_TypeInfoTable* table) {
    return table->comp_size ? typeinfo_inflated(table)->refs : table->refs;
}

static inline const csrt_TypeNames* typeinfo_names(const csrt_TypeInfoTable* table) {
    return table->comp_size ? typeinfo_inflated(table)->names : table->names;
}

static inline const char* const* typeinfo_lazy_names(const csrt_TypeInfoTable* table) {
    return table->comp_size ? typeinfo_inflated(table)->lazy_names : table->lazy_names;
}

static const csrt_MethodTable* type_ref(const csrt_TypeInfoTable* table, uint32_t ref) {
    if (!ref) return NULL;
    if (ref > table->type_count) abort();
    return table->types[ref - 1];
}

/// How many method table pointers unpack() writes for a record's lists.
static size_t unpacked_lists(const csrt_TypeInfoTable* table, const csrt_TypeRecord* r) {
    const uint32_t* refs = typeinfo_refs(table);
    return (size_t)refs[r->generic_args] + refs[r->interfaces];
}

/// `info` from a record; `lists` has room for its lists.
CSRT_ONCE_PER_TYPE static void unpack(const csrt_TypeInfoTable* table, const csrt_TypeRecord* r, const csrt_MethodTable* mt, csrt_TypeInfo* info, const csrt_MethodTable** lists) {
    info->mt = mt;
    info->base = type_ref(table, r->base);
    info->element = type_ref(table, r->element);
    info->definition = type_ref(table, r->definition);
    info->declaring = type_ref(table, r->declaring);
    const csrt_TypeNames* names = typeinfo_names(table);
    info->namespace_name = names[r->names].namespace_name;
    info->assembly = names[r->names].assembly;
    info->flags = CSRT_TYPE_RECORD_FLAGS(r) & CSRT_TYPE_FLAGS_MASK;
    const uint32_t* refs = typeinfo_refs(table);
    const uint32_t* args = refs + r->generic_args;
    const uint32_t* interfaces = refs + r->interfaces;
    info->generic_count = *args++;
    info->interface_count = *interfaces++;
    info->rank = r->flags_high >> (CSRT_TI_RANK_SHIFT - 32);
    info->variance = args[info->generic_count];
    info->generic_args = lists;
    for (uint32_t k = 0; k < info->generic_count; k++) *lists++ = type_ref(table, args[k]);
    info->interfaces = lists;
    for (uint32_t k = 0; k < info->interface_count; k++) {
        uint32_t ref = interfaces[k];
        *lists++ = ref > table->type_count ? (const csrt_MethodTable*)(((uintptr_t)(ref - table->type_count - 1) << 1) | 1) : type_ref(table, ref);
    }
}

/// The method table of a lazily described interface, made once (NULL when out of memory).
CSRT_ONCE_PER_TYPE static const csrt_MethodTable* lazy_interface_mt(uint32_t index) {
    const csrt_TypeInfoTable* table = __atomic_load_n(&s_table, __ATOMIC_ACQUIRE);
    if (!table || index >= table->lazy_count) return NULL;
    const csrt_MethodTable** cache = __atomic_load_n(&s_lazy_mts, __ATOMIC_ACQUIRE);
    if (!cache) {
        const csrt_MethodTable** fresh = calloc(table->lazy_count, sizeof *fresh);
        if (!fresh) return NULL;
        const csrt_MethodTable** expected = NULL;
        if (__atomic_compare_exchange_n(&s_lazy_mts, &expected, fresh, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) cache = fresh;
        else { free(fresh); cache = expected; }
    }
    const csrt_MethodTable* known = __atomic_load_n(&cache[index], __ATOMIC_ACQUIRE);
    if (known) return known;
    const csrt_TypeRecord* record = &typeinfo_records(table)[table->count + index];
    const char* definition = typeinfo_lazy_names(table)[index];
    if (!definition) return NULL;
    SynthesizedInterface* s = calloc(1, sizeof *s + unpacked_lists(table, record) * sizeof(csrt_MethodTable*));
    if (!s) return NULL;
    unpack(table, record, &s->mt, &s->info, (const csrt_MethodTable**)(s + 1));
    // The method table's name, as the compiler spells it (Mangler.MetadataName): "Def`1[Arg1,Arg2]".
    size_t def_len = strlen(definition);
    if (def_len > SIZE_MAX - 3u) { free(s); return NULL; }
    size_t length = def_len + 3u;
    for (uint32_t i = 0; i < s->info.generic_count; i++) {
        const csrt_MethodTable* arg_mt = s->info.generic_args[i];
        const char* arg_name = arg_mt ? csrt_mt_name(arg_mt) : NULL;
        if (!arg_name) { free(s); return NULL; }
        size_t n = strlen(arg_name);
        if (n >= SIZE_MAX - length) { free(s); return NULL; }
        length += n + 1u;
    }
    char* name = malloc(length);
    if (!name) { free(s); return NULL; }
    size_t used = def_len;
    memcpy(name, definition, used);
    if (s->info.generic_count) {
        name[used++] = '[';
        for (uint32_t i = 0; i < s->info.generic_count; i++) {
            if (i) name[used++] = ',';
            const char* arg_name = csrt_mt_name(s->info.generic_args[i]);
            size_t n = strlen(arg_name);
            memcpy(name + used, arg_name, n);
            used += n;
        }
        name[used++] = ']';
    }
    name[used] = 0;
    s->mt.name = name;
    s->mt.flags = CSRT_MT_INTERFACE | CSRT_MT_SYNTHESIZED_INTERFACE;
    s->name = definition;
    const csrt_MethodTable* expected = NULL;
    if (!__atomic_compare_exchange_n(&cache[index], &expected, &s->mt, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(name);
        free(s);
        return expected;
    }
    return &s->mt;
}

/// An entry of a csrt_TypeInfo's `interfaces`: a method table, or a tagged lazy interface (csrt.h).
/// NULL after throwing OutOfMemoryException.
static const csrt_MethodTable* interface_at(const csrt_TypeInfo* info, uint32_t i) {
    const csrt_MethodTable* entry = info->interfaces[i];
    if (!((uintptr_t)entry & 1)) return entry;
    const csrt_MethodTable* mt = lazy_interface_mt((uint32_t)((uintptr_t)entry >> 1));
    if (!mt) csrt_throw_out_of_memory(NULL);
    return mt;
}

/// The reference csrt_TypeRecords use for `mt` (0: none does).
static uint32_t ref_to(const csrt_TypeInfoTable* table, const csrt_MethodTable* mt) {
    build_index(&s_type_index, table->types, table->type_count, sizeof(void*));
    const csrt_MethodTable* const* entry = index_find(&s_type_index, mt);
    return entry ? (uint32_t)(entry - table->types) + 1 : 0;
}

/// The csrt_TypeInfo of a described type, unpacked and published in s_info_index (NULL: not described, or out of memory after throwing).
CSRT_ONCE_PER_TYPE static const csrt_TypeInfo* unpack_type(const csrt_TypeInfoTable* table, const csrt_MethodTable* mt) {
    uint32_t ref = ref_to(table, mt);
    if (!ref || ref > table->count) return NULL;
    const void** slots = __atomic_load_n(&s_info_index.slots, __ATOMIC_ACQUIRE);
    size_t mask = __atomic_load_n(&s_type_index.mask, __ATOMIC_RELAXED);
    if (!slots) {
        size_t slots_bytes = (mask + 1) * sizeof(const void*);
        const void** fresh = type_os_alloc(slots_bytes);
        if (!fresh) { csrt_throw_out_of_memory(NULL); return NULL; }
        __atomic_store_n(&s_info_index.mask, mask, __ATOMIC_RELAXED);  // every thread stores the same value before the slots are published
        if (__atomic_compare_exchange_n(&s_info_index.slots, &slots, fresh, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) slots = fresh;
        else type_os_free(fresh, slots_bytes);
    }
    const csrt_TypeRecord* record = &typeinfo_records(table)[ref - 1];
    csrt_TypeInfo* info = calloc(1, sizeof *info + unpacked_lists(table, record) * sizeof(csrt_MethodTable*));
    if (!info) { csrt_throw_out_of_memory(NULL); return NULL; }
    unpack(table, record, mt, info, (const csrt_MethodTable**)(info + 1));
    for (size_t h = mt_hash(mt) & mask;; h = (h + 1) & mask) {
        const void* published = NULL;
        if (__atomic_compare_exchange_n(&slots[h], &published, info, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) return info;
        if (((const csrt_TypeInfo*)published)->mt == mt) { free(info); return published; }  // another thread's
    }
}

static const csrt_TypeInfo* lookup_info(const csrt_MethodTable* mt) {
    const csrt_TypeInfoTable* table = __atomic_load_n(&s_table, __ATOMIC_ACQUIRE);
    if (!table) return NULL;
    const csrt_TypeInfo* found = index_find(&s_info_index, mt);
    if (found) return found;
    // An interface csrt made from a lazy interface record; a described type not asked for before; a synthesized array.
    if (mt && (mt->flags & CSRT_MT_SYNTHESIZED_INTERFACE)) return &((const SynthesizedInterface*)mt)->info;
    if ((found = unpack_type(table, mt))) return found;
    return synthesized_info_for(mt);
}

CSRT_COLD static void throw_utf8(const csrt_MethodTable* type, const char* message) { csrt_throw(type, csrt_string_from_utf8(message)); }

CSRT_COLD static void* type_virtual_unsupported(void) {
    throw_utf8(&mt_not_supported, "Calling a MemberInfo member on a System.Type through a MemberInfo-typed reference is not supported by csharpc yet.");
    return NULL;
}

/// A type or query the compile-time metadata doesn't describe: an explicit NotSupportedException
/// rather than a wrong answer.
CSRT_COLD static void throw_unsupported(const csrt_MethodTable* mt, const char* what) {
    char message[512];
    const char* mt_name = csrt_mt_name(mt);
    snprintf(message, sizeof message, "%s of type '%s' is not supported by csharpc yet.", what, mt_name ? mt_name : "?");
    throw_utf8(&mt_not_supported, message);
}

/// NULL after throwing NotSupportedException.
static const csrt_TypeInfo* info_for(const csrt_MethodTable* mt) {
    const csrt_TypeInfo* info = lookup_info(mt);
    if (!info) throw_unsupported(mt, "Reflection");
    return info;
}

/// The metadata of a Type object (NULL after throwing); registers the program's table on first use.
static const csrt_TypeInfo* info_of(TypeObject* t, const csrt_TypeInfoTable* table) {
    if (!t) { csrt_throw_null_reference(); return NULL; }
    const csrt_TypeInfo* cached = __atomic_load_n(&t->info, __ATOMIC_ACQUIRE);
    if (__builtin_expect(cached != NULL, 1)) return cached;
    if (!__atomic_load_n(&s_table, __ATOMIC_ACQUIRE)) __atomic_store_n(&s_table, table, __ATOMIC_RELEASE);
    const csrt_TypeInfo* info = info_for(t->target);
    // Every thread computes the same pointer, so a race only stores it twice.
    if (info) {
        __atomic_store_n(&t->flags, (info->flags & CSRT_TYPE_FLAGS_MASK) | CSRT_TYPE_FLAGS_KNOWN, __ATOMIC_RELEASE);
        __atomic_store_n(&t->info, info, __ATOMIC_RELEASE);
    }
    return info;
}

static TypeObject* type_or_null(const csrt_MethodTable* mt) { return mt ? csrt_type_from_mt(mt) : NULL; }

/// Slow path for csrt_type_flag: reads packed records and synthesized TypeInfos directly without unpacking or
/// touching s_table so flag-only programs (tests/size/typeinfo.cs) LTO-strip the unpacker, index builder, and refs.
CSRT_ONCE_PER_TYPE static bool type_flag_slow(TypeObject* t, const csrt_TypeInfoTable* table, uint64_t mask) {
    if (!t) { csrt_throw_null_reference(); return false; }
    const csrt_TypeInfo* cached = __atomic_load_n(&t->info, __ATOMIC_ACQUIRE);
    uint64_t flags;
    if (cached) {
        flags = cached->flags;
    } else {
        const csrt_MethodTable* mt = t->target;
        if (mt && (mt->flags & CSRT_MT_SYNTHESIZED_INTERFACE)) {
            flags = ((const SynthesizedInterface*)mt)->info.flags;
        } else if (mt && (mt->flags & CSRT_MT_BYREF)) {
            flags = ((const SynthesizedByRef*)mt)->info.flags;
        } else if (mt && (mt->flags & CSRT_MT_SYNTHESIZED_ARRAY)) {
            flags = ((const SynthesizedArray*)mt)->info.flags;
        } else {
            const csrt_TypeRecord* record = NULL;
            if (mt) {
                if (__atomic_load_n(&s_type_index.slots, __ATOMIC_ACQUIRE)) {
                    const csrt_MethodTable* const* entry = index_find(&s_type_index, mt);
                    if (entry && (size_t)(entry - table->types) < table->count)
                        record = &typeinfo_records(table)[entry - table->types];
                } else {
                    for (uint32_t i = 0; i < table->count; i++)
                        if (table->types[i] == mt) { record = &typeinfo_records(table)[i]; break; }
                }
            }
            if (!record) { throw_unsupported(mt, "Reflection"); return false; }
            flags = CSRT_TYPE_RECORD_FLAGS(record) & CSRT_TYPE_FLAGS_MASK;
        }
    }
    __atomic_store_n(&t->flags, (flags & CSRT_TYPE_FLAGS_MASK) | CSRT_TYPE_FLAGS_KNOWN, __ATOMIC_RELEASE);
    return (flags & CSRT_TYPE_FLAGS_MASK & mask) != 0;
}

/// Boolean Type properties (IsClass, IsGenericType, ...): one bit each, computed at compile time.
/// Small enough to inline into hot reflection callers; `mask` is always a CSRT_TI_* bit below CSRT_TI_RANK_SHIFT.
bool csrt_type_flag(TypeObject* t, const csrt_TypeInfoTable* table, uint64_t mask) {
    if (__builtin_expect(t != NULL, 1)) {
        uint64_t flags = __atomic_load_n(&t->flags, __ATOMIC_ACQUIRE);
        if (__builtin_expect((flags & CSRT_TYPE_FLAGS_KNOWN) != 0, 1))
            return (flags & mask) != 0;
    }
    return type_flag_slow(t, table, mask);
}

/// Type.Attributes (System.Reflection.TypeAttributes) from the flags the compiler records.
int32_t csrt_type_attributes(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return 0;
    uint64_t f = info->flags;
    int32_t a = 0;
    if (f & CSRT_TI_NESTED) {
        a = (f & CSRT_TI_NESTED_PUBLIC) ? 2 : (f & CSRT_TI_NESTED_PRIVATE) ? 3 : (f & CSRT_TI_NESTED_FAMILY) ? 4 : (f & CSRT_TI_NESTED_ASSEMBLY) ? 5
          : (f & CSRT_TI_NESTED_FAM_AND_ASSEM) ? 6 : (f & CSRT_TI_NESTED_FAM_OR_ASSEM) ? 7 : 3;
    } else if (f & CSRT_TI_PUBLIC) a = 1;
    if (f & CSRT_TI_INTERFACE) a |= 0x20 | 0x80;
    if (f & CSRT_TI_ABSTRACT) a |= 0x80;
    if (f & CSRT_TI_SEALED) a |= 0x100;
    if (f & CSRT_TI_SEQUENTIAL_LAYOUT) a |= 0x8;
    if (f & CSRT_TI_EXPLICIT_LAYOUT) a |= 0x10;
    if (f & CSRT_TI_SPECIAL_NAME) a |= 0x400;
    if (f & CSRT_TI_METADATA_SERIALIZABLE) a |= 0x2000;
    if (f & CSRT_TI_BEFORE_FIELD_INIT) a |= 0x100000;
    a |= (int32_t)((f >> CSRT_TI_STRING_FORMAT_SHIFT) & 3) << 16;
    return a;
}

/// NULL (after throwing) when the base type and interfaces of `info` are not described.
static const csrt_TypeInfo* with_hierarchy(const csrt_TypeInfo* info, const char* what) {
    if (info && (info->flags & CSRT_TI_NO_HIERARCHY)) { throw_unsupported(info->mt, what); return NULL; }
    return info;
}

/// Type.BaseType.
TypeObject* csrt_type_base(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = with_hierarchy(info_of(t, table), "Type.BaseType");
    return info ? type_or_null(info->base) : NULL;
}

/// Type.GetElementType().
TypeObject* csrt_type_element(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    return info && !(info->flags & CSRT_TI_ENUM) ? type_or_null(info->element) : NULL;
}

/// Type.GetEnumUnderlyingType().
TypeObject* csrt_type_enum_underlying(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    if (!(info->flags & CSRT_TI_ENUM)) { throw_utf8(&mt_argument, "Type provided must be an Enum. (Parameter 'enumType')"); return NULL; }
    return type_or_null(info->element);
}

/// Type.DeclaringType.
TypeObject* csrt_type_declaring(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    return info ? type_or_null(info->declaring) : NULL;
}

/// Type.GetGenericTypeDefinition().
TypeObject* csrt_type_generic_definition(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    if (!(info->flags & CSRT_TI_GENERIC_TYPE)) {
        throw_utf8(&mt_invalid_operation, "This operation is only valid on generic types.");
        return NULL;
    }
    // A framework-internal interface GetInterfaces() listed (ModuleCodeGen.HiddenInterfaceDescription)
    // has no Type for its definition.
    if (!info->definition) { throw_unsupported(info->mt, "Type.GetGenericTypeDefinition()"); return NULL; }
    return csrt_type_from_mt(info->definition);
}

/// Type.GetGenericArguments(), or Type.GenericTypeArguments (constructed_only: empty for generic
/// type definitions). A new array each call, as in .NET; the caller tags it as System.Type[].
csrt_Array* csrt_type_generic_arguments(TypeObject* t, const csrt_TypeInfoTable* table, bool constructed_only) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    uint32_t count = constructed_only && !(info->flags & CSRT_TI_CONSTRUCTED_GENERIC) ? 0 : info->generic_count;
    csrt_Array* array = csrt_new_array(sizeof(void*), count);
    if (!array) return NULL;
    for (uint32_t i = 0; i < count; i++) CSRT_STORE_REF(((TypeObject**)array->data)[i], csrt_type_from_mt(info->generic_args[i]));
    return array;
}

/// Type.GetInterfaces(): all implemented interfaces described for this Type (empty when open generics
/// omit the list). A new array each call; the caller tags it as System.Type[].
csrt_Array* csrt_type_interfaces(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    if (info->flags & (CSRT_TI_NO_INTERFACES | CSRT_TI_INTERFACES_INEXACT)) {
        throw_unsupported(info->mt, "Type.GetInterfaces()");
        return NULL;
    }
    uint32_t count = info->interface_count;
    csrt_Array* array = csrt_new_array(sizeof(void*), count);
    if (!array) return NULL;
    for (uint32_t i = 0; i < count; i++) {
        const csrt_MethodTable* itf = interface_at(info, i);
        if (!itf) return NULL;
        CSRT_STORE_REF(((TypeObject**)array->data)[i], csrt_type_from_mt(itf));
    }
    return array;
}

static uint16_t fold_ascii(uint16_t c) { return c >= 'A' && c <= 'Z' ? (uint16_t)(c + 32) : c; }

// Type.GetType(name, throwOnError, ignoreCase: true) compares names as StringComparison.OrdinalIgnoreCase does:
// code points upper-cased with the invariant simple mapping. The BMP's mappings from U+0080 up, as runs (start,
// end, stride, delta mod 2^16) derived from .NET 11's own Unicode data (corelib/UnicodeData.g.cs, the tables
// corelib/OrdinalCasing.cs uses; U+017F is left alone there, as by .NET's ordinal casing).
typedef struct { uint16_t start, end, stride, delta; } CaseRun;
static const CaseRun k_upper_runs[] = {
    { 0x00B5, 0x00B5, 1, 0x02E7 }, { 0x00E0, 0x00F6, 1, 0xFFE0 }, { 0x00F8, 0x00FE, 1, 0xFFE0 }, { 0x00FF, 0x00FF, 1, 0x0079 },
    { 0x0101, 0x012F, 2, 0xFFFF }, { 0x0133, 0x0137, 2, 0xFFFF }, { 0x013A, 0x0148, 2, 0xFFFF }, { 0x014B, 0x0177, 2, 0xFFFF },
    { 0x017A, 0x017E, 2, 0xFFFF }, { 0x0180, 0x0180, 1, 0x00C3 }, { 0x0183, 0x0185, 2, 0xFFFF }, { 0x0188, 0x018C, 4, 0xFFFF },
    { 0x0192, 0x0192, 1, 0xFFFF }, { 0x0195, 0x0195, 1, 0x0061 }, { 0x0199, 0x0199, 1, 0xFFFF }, { 0x019A, 0x019A, 1, 0x00A3 },
    { 0x019E, 0x019E, 1, 0x0082 }, { 0x01A1, 0x01A5, 2, 0xFFFF }, { 0x01A8, 0x01AD, 5, 0xFFFF }, { 0x01B0, 0x01B4, 4, 0xFFFF },
    { 0x01B6, 0x01B9, 3, 0xFFFF }, { 0x01BD, 0x01BD, 1, 0xFFFF }, { 0x01BF, 0x01BF, 1, 0x0038 }, { 0x01C5, 0x01C5, 1, 0xFFFF },
    { 0x01C6, 0x01C6, 1, 0xFFFE }, { 0x01C8, 0x01C8, 1, 0xFFFF }, { 0x01C9, 0x01C9, 1, 0xFFFE }, { 0x01CB, 0x01CB, 1, 0xFFFF },
    { 0x01CC, 0x01CC, 1, 0xFFFE }, { 0x01CE, 0x01DC, 2, 0xFFFF }, { 0x01DD, 0x01DD, 1, 0xFFB1 }, { 0x01DF, 0x01EF, 2, 0xFFFF },
    { 0x01F2, 0x01F2, 1, 0xFFFF }, { 0x01F3, 0x01F3, 1, 0xFFFE }, { 0x01F5, 0x01F9, 4, 0xFFFF }, { 0x01FB, 0x021F, 2, 0xFFFF },
    { 0x0223, 0x0233, 2, 0xFFFF }, { 0x023C, 0x023C, 1, 0xFFFF }, { 0x023F, 0x0240, 1, 0x2A3F }, { 0x0242, 0x0247, 5, 0xFFFF },
    { 0x0249, 0x024F, 2, 0xFFFF }, { 0x0250, 0x0250, 1, 0x2A1F }, { 0x0251, 0x0251, 1, 0x2A1C }, { 0x0252, 0x0252, 1, 0x2A1E },
    { 0x0253, 0x0253, 1, 0xFF2E }, { 0x0254, 0x0254, 1, 0xFF32 }, { 0x0256, 0x0257, 1, 0xFF33 }, { 0x0259, 0x0259, 1, 0xFF36 },
    { 0x025B, 0x025B, 1, 0xFF35 }, { 0x025C, 0x025C, 1, 0xA54F }, { 0x0260, 0x0260, 1, 0xFF33 }, { 0x0261, 0x0261, 1, 0xA54B },
    { 0x0263, 0x0263, 1, 0xFF31 }, { 0x0265, 0x0265, 1, 0xA528 }, { 0x0266, 0x0266, 1, 0xA544 }, { 0x0268, 0x0268, 1, 0xFF2F },
    { 0x0269, 0x0269, 1, 0xFF2D }, { 0x026A, 0x026A, 1, 0xA544 }, { 0x026B, 0x026B, 1, 0x29F7 }, { 0x026C, 0x026C, 1, 0xA541 },
    { 0x026F, 0x026F, 1, 0xFF2D }, { 0x0271, 0x0271, 1, 0x29FD }, { 0x0272, 0x0272, 1, 0xFF2B }, { 0x0275, 0x0275, 1, 0xFF2A },
    { 0x027D, 0x027D, 1, 0x29E7 }, { 0x0280, 0x0280, 1, 0xFF26 }, { 0x0282, 0x0282, 1, 0xA543 }, { 0x0283, 0x0283, 1, 0xFF26 },
    { 0x0287, 0x0287, 1, 0xA52A }, { 0x0288, 0x0288, 1, 0xFF26 }, { 0x0289, 0x0289, 1, 0xFFBB }, { 0x028A, 0x028B, 1, 0xFF27 },
    { 0x028C, 0x028C, 1, 0xFFB9 }, { 0x0292, 0x0292, 1, 0xFF25 }, { 0x029D, 0x029D, 1, 0xA515 }, { 0x029E, 0x029E, 1, 0xA512 },
    { 0x0345, 0x0345, 1, 0x0054 }, { 0x0371, 0x0373, 2, 0xFFFF }, { 0x0377, 0x0377, 1, 0xFFFF }, { 0x037B, 0x037D, 1, 0x0082 },
    { 0x03AC, 0x03AC, 1, 0xFFDA }, { 0x03AD, 0x03AF, 1, 0xFFDB }, { 0x03B1, 0x03C1, 1, 0xFFE0 }, { 0x03C2, 0x03C2, 1, 0xFFE1 },
    { 0x03C3, 0x03CB, 1, 0xFFE0 }, { 0x03CC, 0x03CC, 1, 0xFFC0 }, { 0x03CD, 0x03CE, 1, 0xFFC1 }, { 0x03D0, 0x03D0, 1, 0xFFC2 },
    { 0x03D1, 0x03D1, 1, 0xFFC7 }, { 0x03D5, 0x03D5, 1, 0xFFD1 }, { 0x03D6, 0x03D6, 1, 0xFFCA }, { 0x03D7, 0x03D7, 1, 0xFFF8 },
    { 0x03D9, 0x03EF, 2, 0xFFFF }, { 0x03F0, 0x03F0, 1, 0xFFAA }, { 0x03F1, 0x03F1, 1, 0xFFB0 }, { 0x03F2, 0x03F2, 1, 0x0007 },
    { 0x03F3, 0x03F3, 1, 0xFF8C }, { 0x03F5, 0x03F5, 1, 0xFFA0 }, { 0x03F8, 0x03FB, 3, 0xFFFF }, { 0x0430, 0x044F, 1, 0xFFE0 },
    { 0x0450, 0x045F, 1, 0xFFB0 }, { 0x0461, 0x0481, 2, 0xFFFF }, { 0x048B, 0x04BF, 2, 0xFFFF }, { 0x04C2, 0x04CE, 2, 0xFFFF },
    { 0x04CF, 0x04CF, 1, 0xFFF1 }, { 0x04D1, 0x052F, 2, 0xFFFF }, { 0x0561, 0x0586, 1, 0xFFD0 }, { 0x10D0, 0x10FA, 1, 0x0BC0 },
    { 0x10FD, 0x10FF, 1, 0x0BC0 }, { 0x13F8, 0x13FD, 1, 0xFFF8 }, { 0x1C80, 0x1C80, 1, 0xE792 }, { 0x1C81, 0x1C81, 1, 0xE793 },
    { 0x1C82, 0x1C82, 1, 0xE79C }, { 0x1C83, 0x1C84, 1, 0xE79E }, { 0x1C85, 0x1C85, 1, 0xE79D }, { 0x1C86, 0x1C86, 1, 0xE7A4 },
    { 0x1C87, 0x1C87, 1, 0xE7DB }, { 0x1C88, 0x1C88, 1, 0x89C2 }, { 0x1D79, 0x1D79, 1, 0x8A04 }, { 0x1D7D, 0x1D7D, 1, 0x0EE6 },
    { 0x1D8E, 0x1D8E, 1, 0x8A38 }, { 0x1E01, 0x1E95, 2, 0xFFFF }, { 0x1E9B, 0x1E9B, 1, 0xFFC5 }, { 0x1EA1, 0x1EFF, 2, 0xFFFF },
    { 0x1F00, 0x1F07, 1, 0x0008 }, { 0x1F10, 0x1F15, 1, 0x0008 }, { 0x1F20, 0x1F27, 1, 0x0008 }, { 0x1F30, 0x1F37, 1, 0x0008 },
    { 0x1F40, 0x1F45, 1, 0x0008 }, { 0x1F51, 0x1F57, 2, 0x0008 }, { 0x1F60, 0x1F67, 1, 0x0008 }, { 0x1F70, 0x1F71, 1, 0x004A },
    { 0x1F72, 0x1F75, 1, 0x0056 }, { 0x1F76, 0x1F77, 1, 0x0064 }, { 0x1F78, 0x1F79, 1, 0x0080 }, { 0x1F7A, 0x1F7B, 1, 0x0070 },
    { 0x1F7C, 0x1F7D, 1, 0x007E }, { 0x1F80, 0x1F87, 1, 0x0008 }, { 0x1F90, 0x1F97, 1, 0x0008 }, { 0x1FA0, 0x1FA7, 1, 0x0008 },
    { 0x1FB0, 0x1FB1, 1, 0x0008 }, { 0x1FB3, 0x1FB3, 1, 0x0009 }, { 0x1FBE, 0x1FBE, 1, 0xE3DB }, { 0x1FC3, 0x1FC3, 1, 0x0009 },
    { 0x1FD0, 0x1FD1, 1, 0x0008 }, { 0x1FE0, 0x1FE1, 1, 0x0008 }, { 0x1FE5, 0x1FE5, 1, 0x0007 }, { 0x1FF3, 0x1FF3, 1, 0x0009 },
    { 0x214E, 0x214E, 1, 0xFFE4 }, { 0x2170, 0x217F, 1, 0xFFF0 }, { 0x2184, 0x2184, 1, 0xFFFF }, { 0x24D0, 0x24E9, 1, 0xFFE6 },
    { 0x2C30, 0x2C5F, 1, 0xFFD0 }, { 0x2C61, 0x2C61, 1, 0xFFFF }, { 0x2C65, 0x2C65, 1, 0xD5D5 }, { 0x2C66, 0x2C66, 1, 0xD5D8 },
    { 0x2C68, 0x2C6C, 2, 0xFFFF }, { 0x2C73, 0x2C76, 3, 0xFFFF }, { 0x2C81, 0x2CE3, 2, 0xFFFF }, { 0x2CEC, 0x2CEE, 2, 0xFFFF },
    { 0x2CF3, 0x2CF3, 1, 0xFFFF }, { 0x2D00, 0x2D25, 1, 0xE3A0 }, { 0x2D27, 0x2D2D, 6, 0xE3A0 }, { 0xA641, 0xA66D, 2, 0xFFFF },
    { 0xA681, 0xA69B, 2, 0xFFFF }, { 0xA723, 0xA72F, 2, 0xFFFF }, { 0xA733, 0xA76F, 2, 0xFFFF }, { 0xA77A, 0xA77C, 2, 0xFFFF },
    { 0xA77F, 0xA787, 2, 0xFFFF }, { 0xA78C, 0xA791, 5, 0xFFFF }, { 0xA793, 0xA793, 1, 0xFFFF }, { 0xA794, 0xA794, 1, 0x0030 },
    { 0xA797, 0xA7A9, 2, 0xFFFF }, { 0xA7B5, 0xA7C3, 2, 0xFFFF }, { 0xA7C8, 0xA7CA, 2, 0xFFFF }, { 0xA7D1, 0xA7D7, 6, 0xFFFF },
    { 0xA7D9, 0xA7F6, 29, 0xFFFF }, { 0xAB53, 0xAB53, 1, 0xFC60 }, { 0xAB70, 0xABBF, 1, 0x6830 }, { 0xFF41, 0xFF5A, 1, 0xFFE0 },
};

/// The OrdinalIgnoreCase upper case of a code point (corelib/OrdinalCasing.cs ToUpper).
CSRT_COLD static uint32_t ordinal_upper(uint32_t cp) {
    if (cp < 0x80) return cp >= 'a' && cp <= 'z' ? cp - 32 : cp;
    if (cp < 0x10000) {
        size_t lo = 0, hi = sizeof k_upper_runs / sizeof k_upper_runs[0];
        while (lo < hi) {
            size_t mid = (lo + hi) / 2;
            const CaseRun* r = &k_upper_runs[mid];
            if (cp < r->start) hi = mid;
            else if (cp > r->end) lo = mid + 1;
            else return (cp - r->start) % r->stride == 0 ? (uint16_t)(cp + r->delta) : cp;
        }
        return cp;
    }
    // Supplementary-plane case pairs (Deseret, Osage, Vithkuqi, Old Hungarian, Garay, Warang Citi, Medefaidrin, Adlam).
    if (cp >= 0x10428 && cp <= 0x1044F) return cp - 40;
    if (cp >= 0x104D8 && cp <= 0x104FB) return cp - 40;
    if (cp >= 0x10597 && cp <= 0x105BC && cp != 0x105A2 && cp != 0x105B2 && cp != 0x105BA) return cp - 39;
    if (cp >= 0x10CC0 && cp <= 0x10CF2) return cp - 64;
    if (cp >= 0x10D70 && cp <= 0x10D85) return cp - 32;
    if (cp >= 0x118C0 && cp <= 0x118DF) return cp - 32;
    if (cp >= 0x16E60 && cp <= 0x16E7F) return cp - 32;
    if (cp >= 0x1E922 && cp <= 0x1E943) return cp - 34;
    return cp;
}

/// The name index's hash unit: ASCII case-folded, every other code unit the same constant, so names that differ only
/// in the case of non-ASCII letters land in one bucket (name_equals_n then compares them with ordinal_upper) while
/// the hash needs no casing table.
static inline uint32_t fnv_step(uint32_t h, uint16_t cu) {
    return (h ^ (cu < 0x80 ? fold_ascii(cu) : 0x80u)) * 16777619u;
}

static uint32_t hash_utf16_folded(const uint16_t* s, int32_t length) {
    uint32_t h = 2166136261u;
    for (int32_t i = 0; i < length; i++) h = fnv_step(h, s[i]);
    return h;
}

static uint32_t hash_utf8_folded_step(uint32_t h, const char* n, size_t n_len, bool* ok) {
    const unsigned char* p = (const unsigned char*)n;
    const unsigned char* end = p + n_len;
    while (p < end) {
        uint32_t cp;
        if (*p < 0x80) cp = *p++;
        else if ((*p & 0xE0) == 0xC0 && p + 1 < end && (p[1] & 0xC0) == 0x80) { cp = ((uint32_t)(p[0] & 0x1F) << 6) | (p[1] & 0x3F); p += 2; }
        else if ((*p & 0xF0) == 0xE0 && p + 2 < end && (p[1] & 0xC0) == 0x80 && (p[2] & 0xC0) == 0x80) { cp = ((uint32_t)(p[0] & 0x0F) << 12) | ((uint32_t)(p[1] & 0x3F) << 6) | (p[2] & 0x3F); p += 3; }
        else if ((*p & 0xF8) == 0xF0 && p + 3 < end && (p[1] & 0xC0) == 0x80 && (p[2] & 0xC0) == 0x80 && (p[3] & 0xC0) == 0x80) { cp = ((uint32_t)(p[0] & 0x07) << 18) | ((uint32_t)(p[1] & 0x3F) << 12) | ((uint32_t)(p[2] & 0x3F) << 6) | (p[3] & 0x3F); p += 4; }
        else { *ok = false; return h; }
        if (cp >= 0x10000) {
            h = fnv_step(h, (uint16_t)(0xD800 + ((cp - 0x10000) >> 10)));
            h = fnv_step(h, (uint16_t)(0xDC00 + ((cp - 0x10000) & 0x3FF)));
        } else {
            h = fnv_step(h, (uint16_t)cp);
        }
    }
    return h;
}

static uint32_t hash_lazy_name_folded(const csrt_TypeInfoTable* table, const csrt_TypeRecord* record, const uint32_t* refs, uint32_t lazy_idx, bool* ok) {
    const char* def = typeinfo_lazy_names(table)[lazy_idx];
    if (!def) { *ok = false; return 0; }
    uint32_t h = hash_utf8_folded_step(2166136261u, def, strlen(def), ok);
    if (!*ok) return h;
    const uint32_t* args = refs + record->generic_args;
    uint32_t argc = *args++;
    if (argc) {
        h = fnv_step(h, '[');
        for (uint32_t k = 0; k < argc; k++) {
            if (k) h = fnv_step(h, ',');
            const csrt_MethodTable* arg_mt = type_ref(table, args[k]);
            const char* arg_name = arg_mt ? csrt_mt_name(arg_mt) : NULL;
            if (!arg_name) { *ok = false; return h; }
            h = hash_utf8_folded_step(h, arg_name, strlen(arg_name), ok);
            if (!*ok) return h;
        }
        h = fnv_step(h, ']');
    }
    return h;
}

/// Does the UTF-8 type name `n[0..n_len)` equal the UTF-16 `s` (as OrdinalIgnoreCase when `ignore_case`)?
static bool name_equals_n(const char* n, size_t n_len, const uint16_t* s, int32_t length, bool ignore_case) {
    int32_t i = 0;
    const unsigned char* p = (const unsigned char*)n;
    const unsigned char* end = p + n_len;
    while (p < end) {
        uint32_t cp;
        if (*p < 0x80) cp = *p++;
        else if ((*p & 0xE0) == 0xC0 && p + 1 < end && p[1]) { cp = ((uint32_t)(p[0] & 0x1F) << 6) | (p[1] & 0x3F); p += 2; }
        else if ((*p & 0xF0) == 0xE0 && p + 2 < end && p[1] && p[2]) { cp = ((uint32_t)(p[0] & 0x0F) << 12) | ((uint32_t)(p[1] & 0x3F) << 6) | (p[2] & 0x3F); p += 3; }
        else if (p + 3 < end && p[1] && p[2] && p[3]) { cp = ((uint32_t)(p[0] & 0x07) << 18) | ((uint32_t)(p[1] & 0x3F) << 12) | ((uint32_t)(p[2] & 0x3F) << 6) | (p[3] & 0x3F); p += 4; }
        else return false;
        if (i >= length) return false;
        if (!ignore_case) {
            if (cp >= 0x10000) {
                if (i + 1 >= length) return false;
                uint32_t hi = 0xD800 + ((cp - 0x10000) >> 10), lo = 0xDC00 + ((cp - 0x10000) & 0x3FF);
                if (s[i] != hi || s[i + 1] != lo) return false;
                i += 2;
                continue;
            }
            if ((uint16_t)cp != s[i++]) return false;
            continue;
        }
        // OrdinalIgnoreCase: a valid surrogate pair is one code point; a lone surrogate compares as itself.
        uint32_t d = s[i++];
        if (d >= 0xD800 && d <= 0xDBFF && i < length && s[i] >= 0xDC00 && s[i] <= 0xDFFF)
            d = 0x10000 + ((d - 0xD800) << 10) + (uint32_t)(s[i++] - 0xDC00);
        if (cp != d && ordinal_upper(cp) != ordinal_upper(d)) return false;
    }
    return i == length;
}

static bool name_equals(const char* n, const uint16_t* s, int32_t length, bool ignore_case) {
    return name_equals_n(n, strlen(n), s, length, ignore_case);
}

/// Open generic definitions carry "[T,U]" in their CLR metadata name, whereas Type.GetType("Ns.Gen`1") omits it.
static bool generic_def_name_equals(const char* mt_name, const uint16_t* s, int32_t length, bool ignore_case) {
    for (int32_t i = 0; i < length; i++)
        if (s[i] == '[') return false;
    const char* bracket = strchr(mt_name, '[');
    if (!bracket) return false;
    return name_equals_n(mt_name, (size_t)(bracket - mt_name), s, length, ignore_case);
}

#define INDEX_NO_NODE UINT32_MAX

typedef struct {
    uint32_t hash;
    uint32_t idx;    // < table->count: regular type; >= table->count: lazy interface (idx - table->count)
    uint32_t next;
    uint8_t is_stem;
} TypeNameNode;

typedef struct {
    size_t mask;
    TypeNameNode* nodes;
    uint32_t* buckets;
} TypeNameIndex;

static TypeNameIndex* s_type_name_index;

CSRT_ONCE_PER_TYPE static TypeNameIndex* build_type_name_index(const csrt_TypeInfoTable* table) {
    const csrt_TypeRecord* records = (table->count || table->lazy_count) ? typeinfo_records(table) : NULL;
    const uint32_t* refs = table->lazy_count ? typeinfo_refs(table) : NULL;
    size_t node_count = (size_t)table->lazy_count;
    for (uint32_t i = 0; i < table->count; i++) {
        const char* mt_name = csrt_mt_name(table->types[i]);
        if (!mt_name || (records[i].flags_low & CSRT_TI_GENERIC_PARAMETER)
            || (records[i].flags_high & (uint32_t)(CSRT_TI_NOT_BY_NAME >> 32))) continue;
        node_count++;
        if ((records[i].flags_low & CSRT_TI_GENERIC_DEFINITION) && strchr(mt_name, '[')) node_count++;
    }
    size_t bucket_count = 16;
    while (bucket_count < node_count * 2) bucket_count <<= 1;
    TypeNameIndex* index = calloc(1, sizeof *index + node_count * sizeof(TypeNameNode) + bucket_count * sizeof(uint32_t));
    if (!index) return NULL;
    TypeNameNode* nodes = (TypeNameNode*)(index + 1);
    uint32_t* buckets = (uint32_t*)(nodes + node_count);
    size_t mask = bucket_count - 1;
    memset(buckets, 0xFF, bucket_count * sizeof(uint32_t));
    index->mask = mask;
    index->nodes = nodes;
    index->buckets = buckets;
    uint32_t next_node = 0;
    // Insert in reverse precedence order so bucket chains stay ordered: regular types ascending (full before stem), then lazy interfaces ascending.
    for (uint32_t i = table->lazy_count; i > 0; i--) {
        uint32_t li = i - 1;
        bool ok = true;
        uint32_t h = hash_lazy_name_folded(table, &records[table->count + li], refs, li, &ok);
        if (!ok) { free(index); return NULL; }
        size_t b = h & mask;
        nodes[next_node] = (TypeNameNode){ h, table->count + li, buckets[b], 0 };
        buckets[b] = next_node++;
    }
    for (uint32_t i = table->count; i > 0; i--) {
        uint32_t ti = i - 1;
        const char* mt_name = csrt_mt_name(table->types[ti]);
        if (!mt_name || (records[ti].flags_low & CSRT_TI_GENERIC_PARAMETER)
            || (records[ti].flags_high & (uint32_t)(CSRT_TI_NOT_BY_NAME >> 32))) continue;
        size_t len = strlen(mt_name);
        if (records[ti].flags_low & CSRT_TI_GENERIC_DEFINITION) {
            const char* bracket = strchr(mt_name, '[');
            if (bracket) {
                bool ok = true;
                uint32_t sh = hash_utf8_folded_step(2166136261u, mt_name, (size_t)(bracket - mt_name), &ok);
                if (!ok) { free(index); return NULL; }
                size_t sb = sh & mask;
                nodes[next_node] = (TypeNameNode){ sh, ti, buckets[sb], 1 };
                buckets[sb] = next_node++;
            }
        }
        bool ok = true;
        uint32_t h = hash_utf8_folded_step(2166136261u, mt_name, len, &ok);
        if (!ok) { free(index); return NULL; }
        size_t b = h & mask;
        nodes[next_node] = (TypeNameNode){ h, ti, buckets[b], 0 };
        buckets[b] = next_node++;
    }
    TypeNameIndex* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_type_name_index, &expected, index, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(index);
        return expected;
    }
    return index;
}

/// Type.GetType(name) once the corelib normalized the name (no assembly qualification, generic arguments
/// in ToString form): the program's type of that full name, or NULL — a type csharpc didn't keep is
/// missing, as under NativeAOT.
TypeObject* csrt_type_find(csrt_String* name, bool ignore_case, const csrt_TypeInfoTable* table) {
    if (!name) { csrt_throw_null_reference(); return NULL; }
    if (!__atomic_load_n(&s_table, __ATOMIC_ACQUIRE)) __atomic_store_n(&s_table, table, __ATOMIC_RELEASE);
    if (!table->count && !table->lazy_count) return NULL;
    TypeNameIndex* index = __atomic_load_n(&s_type_name_index, __ATOMIC_ACQUIRE);
    if (__builtin_expect(!index, 0)) index = build_type_name_index(table);
    if (index) {
        uint32_t h = hash_utf16_folded(name->chars, name->length);
        for (uint32_t cur = index->buckets[h & index->mask]; cur != INDEX_NO_NODE; cur = index->nodes[cur].next) {
            const TypeNameNode* node = &index->nodes[cur];
            if (node->hash != h) continue;
            if (node->idx < table->count) {
                const csrt_MethodTable* mt = table->types[node->idx];
                const char* mt_name = csrt_mt_name(mt);
                if (node->is_stem
                    ? generic_def_name_equals(mt_name, name->chars, name->length, ignore_case)
                    : name_equals(mt_name, name->chars, name->length, ignore_case))
                    return csrt_type_from_mt(mt);
            } else {
                const csrt_MethodTable* mt = lazy_interface_mt(node->idx - table->count);
                if (!mt) { csrt_throw_out_of_memory(NULL); return NULL; }
                if (name_equals(csrt_mt_name(mt), name->chars, name->length, ignore_case))
                    return csrt_type_from_mt(mt);
            }
        }
        return NULL;
    }
    const csrt_TypeRecord* records = table->count ? typeinfo_records(table) : NULL;
    for (uint32_t i = 0; i < table->count; i++) {
        const csrt_MethodTable* mt = table->types[i];
        const char* mt_name = csrt_mt_name(mt);
        if (!mt_name || (records[i].flags_low & CSRT_TI_GENERIC_PARAMETER)
            || (records[i].flags_high & (uint32_t)(CSRT_TI_NOT_BY_NAME >> 32))) continue;
        if (name_equals(mt_name, name->chars, name->length, ignore_case)
            || ((records[i].flags_low & CSRT_TI_GENERIC_DEFINITION) && generic_def_name_equals(mt_name, name->chars, name->length, ignore_case)))
            return csrt_type_from_mt(mt);
    }
    for (uint32_t i = 0; i < table->lazy_count; i++) {
        const csrt_MethodTable* mt = lazy_interface_mt(i);
        if (!mt) { csrt_throw_out_of_memory(NULL); return NULL; }
        if (name_equals(csrt_mt_name(mt), name->chars, name->length, ignore_case)) return csrt_type_from_mt(mt);
    }
    return NULL;
}

/// Type.GetArrayRank().
int32_t csrt_type_array_rank(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return 0;
    if (!(info->flags & CSRT_TI_ARRAY)) { throw_utf8(&mt_argument, "Must be an array type."); return 0; }
    return (int32_t)info->rank;
}

/// Type.GenericParameterPosition.
int32_t csrt_type_generic_parameter_position(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return 0;
    if (!(info->flags & CSRT_TI_GENERIC_PARAMETER)) {
        throw_utf8(&mt_invalid_operation, "Method may only be called on a Type for which Type.IsGenericParameter is true.");
        return 0;
    }
    return (int32_t)info->rank;
}

/// Nullable.GetUnderlyingType(nullableType).
TypeObject* csrt_type_nullable_underlying(TypeObject* t, const csrt_TypeInfoTable* table) {
    if (!t) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'nullableType')"); return NULL; }
    const csrt_TypeInfo* info = info_of(t, table);
    return info && (info->flags & CSRT_TI_NULLABLE) && (info->flags & CSRT_TI_CONSTRUCTED_GENERIC)
        ? csrt_type_from_mt(info->generic_args[0]) : NULL;
}

// Assignability. Each helper returns false after throwing (wasm32 continues past throws).

static bool assignable(const csrt_TypeInfo* to, const csrt_TypeInfo* from);

static uint32_t element_class(const csrt_TypeInfo* info) { return (uint32_t)(info->flags >> CSRT_TI_ELEMENT_CLASS_SHIFT) & 15; }

/// Array element compatibility (the CLR's array covariance): the same type, primitives sharing a
/// storage class (int[] and uint[], enums and their underlying type), or assignable reference types.
static bool element_compatible(const csrt_MethodTable* to_mt, const csrt_MethodTable* from_mt) {
    if (to_mt == from_mt) return true;
    const csrt_TypeInfo* to = info_for(to_mt);
    const csrt_TypeInfo* from = to ? info_for(from_mt) : NULL;
    if (!from) return false;
    if (element_class(to) && element_class(to) == element_class(from)) return true;
    return (from->flags & CSRT_TI_REFERENCE_TYPE) && assignable(to, from);
}

/// The variance of a generic argument past the 16 whose bits a csrt_TypeInfo holds: its definition's parameter says.
static uint32_t parameter_variance(const csrt_TypeInfo* info, uint32_t k) {
    const csrt_TypeInfo* definition = info->definition ? lookup_info(info->definition) : NULL;
    const csrt_TypeInfo* parameter = definition && k < definition->generic_count ? lookup_info(definition->generic_args[k]) : NULL;
    return parameter && (parameter->flags & CSRT_TI_GENERIC_PARAMETER) ? parameter->variance & 3 : 0;
}

/// `from` converts to `to` through generic variance: the same definition, and every argument
/// identical or related as its parameter's variance allows (reference types only).
static bool variant_compatible(const csrt_TypeInfo* to, const csrt_TypeInfo* from) {
    if ((!to->variance && to->generic_count <= 16) || !(to->flags & CSRT_TI_CONSTRUCTED_GENERIC) || to->definition != from->definition
        || !(from->flags & CSRT_TI_CONSTRUCTED_GENERIC))
        return false;
    for (uint32_t k = 0; k < to->generic_count; k++) {
        if (to->generic_args[k] == from->generic_args[k]) continue;
        const csrt_TypeInfo* a = info_for(to->generic_args[k]);
        const csrt_TypeInfo* b = a ? info_for(from->generic_args[k]) : NULL;
        if (!b) return false;
        uint32_t v = k < 16 ? (to->variance >> (2 * k)) & 3 : parameter_variance(to, k);
        if (v == 1 && (b->flags & CSRT_TI_REFERENCE_TYPE) && assignable(a, b)) continue;
        if (v == 2 && (a->flags & CSRT_TI_REFERENCE_TYPE) && assignable(b, a)) continue;
        return false;
    }
    return true;
}

/// to.IsAssignableFrom(from), with the CLR's rules (RuntimeType.IsAssignableFrom).
static bool assignable(const csrt_TypeInfo* to, const csrt_TypeInfo* from) {
    if (to == from) return true;
    if ((to->flags | from->flags) & CSRT_TI_GENERIC_PARAMETER) {
        throw_unsupported(from->mt, "Type.IsAssignableFrom with generic parameters");
        return false;
    }
    if (to->flags & CSRT_TI_GENERIC_DEFINITION) return false;  // nothing derives from an open definition
    if (from->flags & CSRT_TI_POINTER) {
        // int* and uint*: the pointed-at types' reduced forms are the same.
        if (!(to->flags & CSRT_TI_POINTER)) return false;
        const csrt_TypeInfo* a = info_for(to->element);
        const csrt_TypeInfo* b = a ? info_for(from->element) : NULL;
        return b && element_class(a) && element_class(a) == element_class(b);
    }
    if ((to->flags | from->flags) & CSRT_TI_BYREF)
        return (to->flags & from->flags & CSRT_TI_BYREF) && element_compatible(to->element, from->element);
    if (to->mt == &csrt_Object_MT.header) return true;
    // typeof(int?).IsAssignableFrom(typeof(int)): boxing an int gives something an int? unboxes.
    if ((to->flags & CSRT_TI_NULLABLE) && (to->flags & CSRT_TI_CONSTRUCTED_GENERIC)) return from->mt == to->generic_args[0];
    if (to->flags & CSRT_TI_INTERFACE) {
        if (variant_compatible(to, from)) return true;
        if (from->flags & CSRT_TI_NO_INTERFACES) { throw_unsupported(from->mt, "Type.IsAssignableFrom"); return false; }
        for (uint32_t i = 0; i < from->interface_count; i++) {
            const csrt_MethodTable* entry = interface_at(from, i);
            if (!entry) return false;
            if (entry == to->mt) return true;
            const csrt_TypeInfo* itf = info_for(entry);
            if (!itf) return false;
            if (variant_compatible(to, itf)) return true;
        }
        // T[] implements IList<U> & co. for every U its elements are compatible with.
        if ((from->flags & CSRT_TI_SZARRAY) && (to->flags & CSRT_TI_ARRAY_INTERFACE))
            return element_compatible(to->generic_args[0], from->element);
        return false;
    }
    if (!with_hierarchy(from, "Type.IsAssignableFrom")) return false;
    for (const csrt_MethodTable* b = from->base; b;) {
        if (b == to->mt) return true;
        if (b == &csrt_Object_MT.header) break;
        const csrt_TypeInfo* info = lookup_info(b);
        b = info ? info->base : b->base;
    }
    if ((to->flags & CSRT_TI_ARRAY) && (from->flags & CSRT_TI_ARRAY) && to->rank == from->rank
        && (to->flags & CSRT_TI_SZARRAY) == (from->flags & CSRT_TI_SZARRAY))
        return element_compatible(to->element, from->element);
    return variant_compatible(to, from);  // delegates: Func<string> as Func<object>
}

/// Type.IsAssignableFrom(c): false for null.
bool csrt_type_is_assignable_from(TypeObject* to, TypeObject* from, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* target = info_of(to, table);
    if (!target || !from) return false;
    const csrt_TypeInfo* source = info_of(from, table);
    return source && assignable(target, source);
}

extern int32_t (*csrt_synth_assignable_fn)(const csrt_MethodTable*, const csrt_MethodTable*);  // csrt.c

/// to.IsAssignableFrom(from) by method table, for the element checks of synthesized arrays (csrt.c): 1 or 0, and -1
/// when `to` isn't described (nothing to check against). A `from` csharpc doesn't describe is not assignable to a
/// described `to` (csrt.c asks only after the method tables' own cast test failed).
CSRT_COLD static int32_t csrt_type_mt_assignable(const csrt_MethodTable* to, const csrt_MethodTable* from) {
    if (!__atomic_load_n(&s_table, __ATOMIC_ACQUIRE)) return -1;
    const csrt_TypeInfo* target = lookup_info(to);
    if (!target) return -1;
    if (to == from) return 1;
    const csrt_TypeInfo* source = lookup_info(from);
    return source && assignable(target, source) ? 1 : 0;
}

/// Type.IsAssignableTo(targetType): false for null.
bool csrt_type_is_assignable_to(TypeObject* from, TypeObject* to, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* source = info_of(from, table);
    if (!source || !to) return false;
    const csrt_TypeInfo* target = info_of(to, table);
    return target && assignable(target, source);
}

/// Type.IsInstanceOfType(o): false for null.
bool csrt_type_is_instance_of(TypeObject* t, void* obj, const csrt_TypeInfoTable* table) {
    // An object of exactly this type: no metadata needed.
    if (t && obj && ((csrt_Object*)obj)->mt == t->target) return true;
    const csrt_TypeInfo* target = info_of(t, table);
    if (!target || !obj) return false;
    const csrt_MethodTable* objmt = ((csrt_Object*)obj)->mt;
    const csrt_TypeInfo* source = info_for(objmt);
    if (source && assignable(target, source)) return true;
    if ((t->target->flags & CSRT_MT_INTERFACE) && (objmt->flags & CSRT_MT_DYNAMIC_CASTABLE))
        return csrt_dynamic_is_implemented(obj, t->target, false);
    return false;
}

/// Type.IsSubclassOf(c): a proper base class (interfaces never count).
bool csrt_type_is_subclass_of(TypeObject* t, TypeObject* c, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return false;
    if (!c) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'type')"); return false; }
    if (c->target == t->target || !with_hierarchy(info, "Type.IsSubclassOf")) return false;
    for (const csrt_MethodTable* b = info->base; b;) {
        if (b == c->target) return true;
        const csrt_TypeInfo* base = info_for(b);
        if (!base) return false;
        b = base->base;
    }
    return false;
}

/// NULL after throwing when csharpc doesn't know the assembly.
static const char* assembly_of(const csrt_TypeInfo* info) {
    if (!info->assembly) throw_unsupported(info->mt, "Type.Assembly");
    return info->assembly;
}

/// The full name of Type.Assembly ("System.Private.CoreLib, Version=11.0.0.0, ..."); the corelib
/// turns it into one Assembly object per name.
csrt_String* csrt_type_assembly_name(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    const char* assembly = info ? assembly_of(info) : NULL;
    return assembly ? csrt_string_from_utf8(assembly) : NULL;
}

/// Type.FullName: the method table's name, unless the (small) name table says otherwise — generic
/// instantiations list assembly-qualified arguments, generic parameters have none.
/// NULL for a null FullName (and after throwing).
CSRT_ONCE_PER_TYPE static const char* composed_full_name(const csrt_TypeNameTable* names, uint32_t index, int depth);

CSRT_COLD static bool read_uleb(const uint8_t** p, const uint8_t* end, uint32_t* out) {
    uint32_t v = 0, s = 0;
    for (;;) {
        if (end && *p >= end) return false;
        uint8_t b = *(*p)++;
        if (s >= 32u || (s == 28u && (b & 0x70u) != 0u)) return false;
        v |= (uint32_t)(b & 0x7fu) << s;
        if (!(b & 0x80u)) { *out = v; return true; }
        s += 7u;
    }
}

static inline void resolved_type_names(const csrt_TypeNameTable* names, const csrt_MethodTable* const** types,
                                       const void** codes, const char* const** strings, const uint8_t** compositions) {
    if (__builtin_expect((names->flags & CSRT_TYPE_NAME_COMPRESSED) != 0, 0)) {
        const InflatedTypeNames* inf = __atomic_load_n(&s_inflated_names, __ATOMIC_ACQUIRE);
        if (__builtin_expect(!inf, 0)) {
            if (!s_typename_inflater) abort();
            inf = s_typename_inflater(names);
        }
        if (types) *types = inf->types;
        if (codes) *codes = inf->codes;
        if (strings) *strings = inf->strings;
        if (compositions) *compositions = inf->compositions;
        return;
    }
    if (types) *types = names->types;
    if (codes) *codes = names->codes;
    if (strings) *strings = names->strings;
    if (compositions) *compositions = names->compositions;
}

static inline uint32_t name_code_from(const void* codes, uint32_t flags, uint32_t index) {
    return (flags & CSRT_TYPE_NAME_CODES16) ? ((const uint16_t*)codes)[index] : ((const uint32_t*)codes)[index];
}

/// The index in the name table of a type with a code, or -1.
CSRT_COLD static int64_t name_index(const csrt_TypeNameTable* names, const csrt_MethodTable* mt) {
    const csrt_MethodTable* const* types;
    resolved_type_names(names, &types, NULL, NULL, NULL);
    build_index(&s_name_index, types, names->count, sizeof(void*));
    const csrt_MethodTable* const* entry = index_find(&s_name_index, mt);
    return entry ? entry - types : -1;
}

/// FullName of a generic argument's type (NULL: unknown, too deep, or out of memory).
CSRT_COLD static inline const char* argument_full_name(const csrt_TypeNameTable* names, const csrt_MethodTable* mt, int depth) {
    int64_t index = name_index(names, mt);
    if (index < 0) return csrt_mt_name(mt);
    const void* codes; const char* const* strings; const uint8_t* compositions;
    resolved_type_names(names, NULL, &codes, &strings, &compositions);
    uint32_t code = name_code_from(codes, names->flags, (uint32_t)index);
    switch (code & 3) {
        case CSRT_TYPE_NAME_STRING: return strings[code >> 2];
        case CSRT_TYPE_NAME_COMPOSED: return composed_full_name(names, (uint32_t)index, depth + 1);
        default: return NULL;
    }
}

static const char** s_composed_names;  // per name-table entry, built on first use

static inline char* append_cstr(char* to, const char* s) {
    size_t n = strlen(s);
    memcpy(to, s, n);
    return to + n;
}

/// "Def[[Arg, Assembly],...]" for an entry with arguments (csrt.h), cached per entry.
CSRT_ONCE_PER_TYPE static const char* composed_full_name(const csrt_TypeNameTable* names, uint32_t index, int depth) {
    if (depth > 64) return NULL;
    const char** cache = __atomic_load_n(&s_composed_names, __ATOMIC_ACQUIRE);
    if (!cache) {
        const char** fresh = calloc(names->count, sizeof *fresh);
        if (!fresh) return NULL;
        const char** expected = NULL;
        if (__atomic_compare_exchange_n(&s_composed_names, &expected, fresh, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) cache = fresh;
        else { free(fresh); cache = expected; }
    }
    const char* known = __atomic_load_n(&cache[index], __ATOMIC_ACQUIRE);
    if (known) return known;
    const csrt_MethodTable* const* types; const void* codes; const char* const* strings; const uint8_t* compositions;
    resolved_type_names(names, &types, &codes, &strings, &compositions);
    const uint8_t* comp_end = NULL;
    bool has_bounds = false;
    uint32_t string_count = 0, total_types = 0;
    uint32_t comp_offset = name_code_from(codes, names->flags, index) >> 2;
    if (names->flags & CSRT_TYPE_NAME_COMPRESSED) {
        const InflatedTypeNames* inf = __atomic_load_n(&s_inflated_names, __ATOMIC_ACQUIRE);
        if (!inf || comp_offset >= inf->comp_bytes) return NULL;
        comp_end = compositions + inf->comp_bytes;
        string_count = inf->string_count;
        total_types = inf->total_types;
        has_bounds = true;
    }
    const uint8_t* cursor = compositions + comp_offset;
    uint32_t def_idx, argument_count;
    if (!read_uleb(&cursor, comp_end, &def_idx)) return NULL;
    if (has_bounds && def_idx >= string_count) return NULL;
    const char* definition = strings[def_idx];
    if (!definition) return NULL;
    if (!read_uleb(&cursor, comp_end, &argument_count)) return NULL;
    size_t def_len = strlen(definition);
    if (def_len > SIZE_MAX - 3u) return NULL;
    size_t length = def_len + 3u;
    const char* parts[2 * 64];
    if (argument_count > 64) return NULL;
    for (uint32_t i = 0; i < argument_count; i++) {
        uint32_t type_idx, asm_idx;
        if (!read_uleb(&cursor, comp_end, &type_idx)) return NULL;
        if (has_bounds && total_types && type_idx >= total_types) return NULL;
        const csrt_MethodTable* arg_mt = types[type_idx];
        if (!arg_mt) return NULL;
        const char* name = argument_full_name(names, arg_mt, depth);
        if (!name) return NULL;
        if (!read_uleb(&cursor, comp_end, &asm_idx)) return NULL;
        if (has_bounds && asm_idx >= string_count) return NULL;
        const char* asm_name = strings[asm_idx];
        if (!asm_name) return NULL;
        parts[2 * i] = name;
        parts[2 * i + 1] = asm_name;
        size_t name_len = strlen(name), asm_len = strlen(asm_name);
        if (name_len > SIZE_MAX - length || asm_len > SIZE_MAX - (length + name_len) || 5u > SIZE_MAX - (length + name_len + asm_len)) return NULL;
        length += name_len + asm_len + 5u;
    }
    char* built = malloc(length);
    if (!built) return NULL;
    char* p = built;
    p = append_cstr(p, definition);
    *p++ = '[';
    for (uint32_t i = 0; i < argument_count; i++) {
        if (i) *p++ = ',';
        *p++ = '[';
        p = append_cstr(p, parts[2 * i]);
        p = append_cstr(p, ", ");
        p = append_cstr(p, parts[2 * i + 1]);
        *p++ = ']';
    }
    *p++ = ']';
    *p = 0;
    const char* expected = NULL;
    if (!__atomic_compare_exchange_n(&cache[index], &expected, built, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(built);
        return expected;
    }
    return built;
}

/// Type.FullName of a synthesized generic interface: "Def[[Arg, Assembly],...]" (NULL: an argument csharpc
/// can't name, or out of memory), cached in it.
CSRT_ONCE_PER_TYPE static const char* synthesized_full_name(const csrt_TypeNameTable* names, SynthesizedInterface* s) {
    const char* known = __atomic_load_n(&s->full_name, __ATOMIC_ACQUIRE);
    if (known) return known;
    const csrt_TypeInfo* info = &s->info;
    if (info->generic_count > 64) return NULL;
    const char* parts[2 * 64];
    size_t length = strlen(s->name) + 3;
    for (uint32_t i = 0; i < info->generic_count; i++) {
        const char* name = argument_full_name(names, info->generic_args[i], 0);
        const csrt_TypeInfo* argument = lookup_info(info->generic_args[i]);
        if (!name || !argument || !argument->assembly) return NULL;
        parts[2 * i] = name;
        parts[2 * i + 1] = argument->assembly;
        length += strlen(name) + strlen(argument->assembly) + 5;
    }
    char* built = malloc(length);
    if (!built) return NULL;
    char* p = append_cstr(built, s->name);
    *p++ = '[';
    for (uint32_t i = 0; i < info->generic_count; i++) {
        if (i) *p++ = ',';
        *p++ = '[';
        p = append_cstr(p, parts[2 * i]);
        p = append_cstr(p, ", ");
        p = append_cstr(p, parts[2 * i + 1]);
        *p++ = ']';
    }
    *p++ = ']';
    *p = 0;
    const char* expected = NULL;
    if (!__atomic_compare_exchange_n(&s->full_name, &expected, built, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(built);
        return expected;
    }
    return built;
}

static bool s_has_byref;
CSRT_ONCE_PER_TYPE static const char* byref_full_name(const csrt_MethodTable* mt, const csrt_TypeNameTable* names, const char* what);

CSRT_COLD static inline const char* full_name_of(TypeObject* t, const csrt_TypeNameTable* names, const char* what) {
    if (__atomic_load_n(&s_has_byref, __ATOMIC_ACQUIRE) && (t->target->flags & CSRT_MT_BYREF)) return byref_full_name(t->target, names, what);
    int64_t index = name_index(names, t->target);
    if (index < 0 && (t->target->flags & CSRT_MT_SYNTHESIZED_INTERFACE) && ((const SynthesizedInterface*)t->target)->info.generic_count) {
        const char* composed = synthesized_full_name(names, (SynthesizedInterface*)t->target);
        if (!composed) throw_unsupported(t->target, what);
        return composed;
    }
    if (index < 0) {
        if (t->target->flags & CSRT_MT_FUNCTION_POINTER) return NULL;
        const char* raw = full_name(t);
        if (fnptr_suffix_start(raw, strlen(raw)) != (size_t)-1) return NULL;
        return raw;
    }
    const void* codes; const char* const* strings; const uint8_t* compositions;
    resolved_type_names(names, NULL, &codes, &strings, &compositions);
    (void)compositions;
    uint32_t code = name_code_from(codes, names->flags, (uint32_t)index);
    if (code == CSRT_TYPE_NAME_UNKNOWN) { throw_unsupported(t->target, what); return NULL; }
    if (code == CSRT_TYPE_NAME_NULL) return NULL;
    if ((code & 3) == CSRT_TYPE_NAME_STRING) return strings[code >> 2];
    const char* composed = composed_full_name(names, (uint32_t)index, 0);
    if (!composed) { throw_unsupported(t->target, what); return NULL; }
    return composed;
}

CSRT_ONCE_PER_TYPE csrt_String* csrt_type_full_name_of(TypeObject* t, const csrt_TypeNameTable* names) {
    if (!t) { csrt_throw_null_reference(); return NULL; }
    const char* n = full_name_of(t, names, "Type.FullName");
    return n ? csrt_string_from_utf8(n) : NULL;
}

/// Type.AssemblyQualifiedName: "FullName, Assembly"; null when FullName is.
csrt_String* csrt_type_assembly_qualified_name(TypeObject* t, const csrt_TypeInfoTable* table, const csrt_TypeNameTable* names) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    const char* name = full_name_of(t, names, "Type.AssemblyQualifiedName");
    if (!name) return NULL;
    const char* assembly = assembly_of(info);
    if (!assembly) return NULL;
    size_t a = strlen(name), b = strlen(assembly);
    char* buf = malloc(a + b + 3);
    if (!buf) { csrt_throw_out_of_memory(NULL); return NULL; }
    memcpy(buf, name, a);
    memcpy(buf + a, ", ", 2);
    memcpy(buf + a + 2, assembly, b + 1);
    csrt_String* r = csrt_string_from_utf8(buf);
    free(buf);
    return r;
}

// ============================================================================================
// Reflection beyond System.Type's own answers (docs/adr/0018-reflection-metadata.md): generic
// instantiation and arrays over the program's method tables, and the member metadata tables.
// ============================================================================================

static const csrt_MethodTable mt_index_out_of_range = { NULL, "System.IndexOutOfRangeException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_invalid_cast = { NULL, "System.InvalidCastException", 0, 0, NULL, 0, 0 };

static void throw_formatted(const csrt_MethodTable* type, const char* format, const char* argument) {
    char message[768];
    snprintf(message, sizeof message, format, argument);
    throw_utf8(type, message);
}

/// The method table of a Type object (corelib: CoreIntrinsics.TypeHandle).
const csrt_MethodTable* csrt_type_handle(TypeObject* t) {
    if (!t) { csrt_throw_null_reference(); return NULL; }
    return t->target;
}

/// False only when a packed csrt_TypeRecord marks CSRT_TI_NO_EETYPE (metadata-only type with no runtime EEType).
bool csrt_type_has_handle(TypeObject* t, const csrt_TypeInfoTable* table) {
    if (!t || !table) return true;
    uint64_t flags = __atomic_load_n(&t->flags, __ATOMIC_ACQUIRE);
    if (__builtin_expect((flags & CSRT_TYPE_FLAGS_KNOWN) != 0, 1))
        return (flags & CSRT_TI_NO_EETYPE) == 0;
    const csrt_MethodTable* mt = t->target;
    if (!mt || (mt->flags & (CSRT_MT_SYNTHESIZED_INTERFACE | CSRT_MT_BYREF | CSRT_MT_SYNTHESIZED_ARRAY)))
        return true;
    const csrt_TypeRecord* record = NULL;
    if (__atomic_load_n(&s_type_index.slots, __ATOMIC_ACQUIRE)) {
        const csrt_MethodTable* const* entry = index_find(&s_type_index, mt);
        if (entry && (size_t)(entry - table->types) < table->count)
            record = &typeinfo_records(table)[entry - table->types];
    } else {
        for (uint32_t i = 0; i < table->count; i++)
            if (table->types[i] == mt) { record = &typeinfo_records(table)[i]; break; }
    }
    return !record || !(CSRT_TYPE_RECORD_FLAGS(record) & CSRT_TI_NO_EETYPE);
}

/// Argument lists of MakeGenericType that violate the definition's constraints, found at compile time
/// (ModuleCodeGen.InvalidGenerics.cs).
typedef struct {
    const csrt_MethodTable* definition;
    const csrt_MethodTable* const* arguments;
    uint32_t count, index;          // the arguments, and the first one whose constraint fails
    const char* parameter;          // the type parameter's name
} InvalidGeneric;
typedef struct { int64_t count; const InvalidGeneric* entries; } InvalidGenericTable;

typedef struct {
    uint32_t def_ref;
    uint32_t idx;
    uint32_t next;
} GenericNode;

typedef struct {
    size_t mask;
    GenericNode* nodes;
    uint32_t* buckets;
} GenericIndex;

static GenericIndex* s_generic_index;

CSRT_ONCE_PER_TYPE static GenericIndex* build_generic_index(const csrt_TypeInfoTable* table) {
    size_t total = (size_t)table->count + (size_t)table->lazy_count;
    const csrt_TypeRecord* records = total ? typeinfo_records(table) : NULL;
    size_t node_count = 0;
    for (size_t e = 0; e < total; e++) {
        if (records[e].definition && (e >= table->count || (records[e].flags_low & CSRT_TI_CONSTRUCTED_GENERIC)))
            node_count++;
    }
    size_t bucket_count = 16;
    while (bucket_count < node_count * 2) bucket_count <<= 1;
    GenericIndex* index = calloc(1, sizeof *index + node_count * sizeof(GenericNode) + bucket_count * sizeof(uint32_t));
    if (!index) return NULL;
    GenericNode* nodes = (GenericNode*)(index + 1);
    uint32_t* buckets = (uint32_t*)(nodes + node_count);
    size_t mask = bucket_count - 1;
    memset(buckets, 0xFF, bucket_count * sizeof(uint32_t));
    index->mask = mask;
    index->nodes = nodes;
    index->buckets = buckets;
    uint32_t next_node = 0;
    // Reverse order keeps each definition bucket sorted by ascending record index.
    for (size_t e = total; e > 0; e--) {
        size_t idx = e - 1;
        uint32_t def_ref = records[idx].definition;
        if (!def_ref || (idx < table->count && !(records[idx].flags_low & CSRT_TI_CONSTRUCTED_GENERIC))) continue;
        size_t b = ((uint32_t)(def_ref * 2654435761u)) & mask;
        nodes[next_node] = (GenericNode){ def_ref, (uint32_t)idx, buckets[b] };
        buckets[b] = next_node++;
    }
    GenericIndex* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_generic_index, &expected, index, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(index);
        return expected;
    }
    return index;
}

/// Type.MakeGenericType(typeArguments): the closed instantiation among the program's types. csharpc
/// compiles generic code per instantiation, so one the program never creates has no code (NativeAOT's
/// limit for value types; csharpc's for every type): NotSupportedException rather than a wrong answer.
TypeObject* csrt_type_make_generic(TypeObject* t, csrt_Array* arguments, const csrt_TypeInfoTable* table, const InvalidGenericTable* invalid) {
    const csrt_TypeInfo* definition = info_of(t, table);
    if (!definition) return NULL;
    if (!(definition->flags & CSRT_TI_GENERIC_DEFINITION)) {
        throw_formatted(&mt_invalid_operation, "%s is not a GenericTypeDefinition. MakeGenericType may only be called on a type for which Type.IsGenericTypeDefinition is true.", full_name(t));
        return NULL;
    }
    if (!arguments) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'typeArguments')"); return NULL; }
    TypeObject** args = (TypeObject**)arguments->data;
    for (int64_t i = 0; i < arguments->length; i++)
        if (!args[i]) { throw_utf8(&mt_argument_null, "Value cannot be null."); return NULL; }
    if (arguments->length != (int64_t)definition->generic_count) {
        throw_utf8(&mt_argument, "The number of generic arguments provided doesn't equal the arity of the generic type definition.");
        return NULL;
    }
    for (int64_t i = 0; i < arguments->length; i++) {
        const csrt_TypeInfo* arg_info = info_of(args[i], table);
        if ((args[i]->target->flags & CSRT_MT_BYREF) || strcmp(full_name(args[i]), "System.Void") == 0
            || (arg_info && (arg_info->flags & (CSRT_TI_BYREF | CSRT_TI_POINTER | CSRT_TI_GENERIC_PARAMETER | CSRT_TI_GENERIC_DEFINITION | CSRT_TI_CONTAINS_GENERIC_PARAMETERS)))) {
            throw_utf8(&mt_argument, "Invalid generic argument type.");
            return NULL;
        }
    }
    uint32_t definition_ref = ref_to(table, definition->mt);
    size_t total = (size_t)table->count + (size_t)table->lazy_count;
    const csrt_TypeRecord* records = (definition_ref && total) ? typeinfo_records(table) : NULL;
    const uint32_t* refs = records ? typeinfo_refs(table) : NULL;
    if (definition_ref && total) {
        GenericIndex* gidx = __atomic_load_n(&s_generic_index, __ATOMIC_ACQUIRE);
        if (__builtin_expect(!gidx, 0)) gidx = build_generic_index(table);
        if (gidx) {
            size_t b = ((uint32_t)(definition_ref * 2654435761u)) & gidx->mask;
            for (uint32_t cur = gidx->buckets[b]; cur != INDEX_NO_NODE; cur = gidx->nodes[cur].next) {
                const GenericNode* node = &gidx->nodes[cur];
                if (node->def_ref != definition_ref) continue;
                size_t e = node->idx;
                const csrt_TypeRecord* candidate = &records[e];
                if (refs[candidate->generic_args] != definition->generic_count) continue;
                bool same = true;
                for (uint32_t k = 0; k < definition->generic_count && same; k++)
                    same = type_ref(table, refs[candidate->generic_args + 1 + k]) == args[k]->target;
                if (!same) continue;
                const csrt_MethodTable* mt = e < table->count ? table->types[e] : lazy_interface_mt((uint32_t)(e - table->count));
                if (!mt) { csrt_throw_out_of_memory(NULL); return NULL; }
                return csrt_type_from_mt(mt);
            }
        } else {
            for (size_t e = 0; e < total; e++) {
                const csrt_TypeRecord* candidate = &records[e];
                // A type's own definition and arguments, or a lazy interface's (always constructed).
                if (candidate->definition != definition_ref || refs[candidate->generic_args] != definition->generic_count
                    || (e < table->count && !(candidate->flags_low & CSRT_TI_CONSTRUCTED_GENERIC)))
                    continue;
                bool same = true;
                for (uint32_t k = 0; k < definition->generic_count && same; k++)
                    same = type_ref(table, refs[candidate->generic_args + 1 + k]) == args[k]->target;
                if (!same) continue;
                const csrt_MethodTable* mt = e < table->count ? table->types[e] : lazy_interface_mt((uint32_t)(e - table->count));
                if (!mt) { csrt_throw_out_of_memory(NULL); return NULL; }
                return csrt_type_from_mt(mt);
            }
        }
    }
    for (int64_t e = 0; invalid && e < invalid->count; e++) {
        const InvalidGeneric* entry = &invalid->entries[e];
        if (entry->definition != t->target || (int64_t)entry->count != arguments->length || entry->index >= entry->count) continue;
        bool same = true;
        for (uint32_t k = 0; k < entry->count && same; k++) same = entry->arguments[k] == args[k]->target;
        if (!same) continue;
        char message[1024];
        snprintf(message, sizeof message, "GenericArguments[%u], '%s', on '%s' violates the constraint of type '%s'.",
                 entry->index, full_name(args[entry->index]), full_name(t), entry->parameter);
        throw_utf8(&mt_argument, message);
        return NULL;
    }
    char names[512];
    size_t used = 0;
    names[0] = 0;
    for (int64_t i = 0; i < arguments->length && used < sizeof names - 1; i++)
        used += (size_t)snprintf(names + used, sizeof names - used, i ? ",%s" : "%s", full_name(args[i]));
    // Name the instantiation itself too, as NativeAOT's message does ("'G`1[A]' is missing native code or metadata").
    const char* definition_name = full_name(t);
    size_t stem = strlen(definition_name);
    if (stem && definition_name[stem - 1] == ']') {
        const char* open = strrchr(definition_name, '[');
        if (open) stem = (size_t)(open - definition_name);
    }
    char message[1536];
    snprintf(message, sizeof message, "MakeGenericType of '%s' with [%s] ('%.*s[%s]') is not supported by csharpc yet: csharpc compiles only the generic instantiations the program creates.",
             definition_name, names, (int)stem, definition_name, names);
    throw_utf8(&mt_not_supported, message);
    return NULL;
}

static SynthesizedArray** s_synth_arrays;
static size_t s_synth_arrays_count, s_synth_arrays_cap;
static pthread_mutex_t s_synth_arrays_mu = PTHREAD_MUTEX_INITIALIZER;

static SynthesizedByRef* s_byrefs[256];  // by element, chained; entries are only added

/// Type.FullName of a by-ref type: its element's and "&" (NULL when the element has none, and after throwing), cached in it.
CSRT_ONCE_PER_TYPE static const char* byref_full_name(const csrt_MethodTable* mt, const csrt_TypeNameTable* names, const char* what) {
    SynthesizedByRef* byref = (SynthesizedByRef*)mt;
    const char* known = __atomic_load_n(&byref->full_name, __ATOMIC_ACQUIRE);
    if (known) return known;
    const char* element = full_name_of(csrt_type_from_mt(byref->info.element), names, what);
    if (!element) return NULL;
    size_t n = strlen(element);
    char* built = malloc(n + 2);
    if (!built) { csrt_throw_out_of_memory(NULL); return NULL; }
    memcpy(built, element, n);
    memcpy(built + n, "&", 2);
    const char* expected = NULL;
    if (!__atomic_compare_exchange_n(&byref->full_name, &expected, built, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) { free(built); return expected; }
    return built;
}

bool csrt_type_is_byref(TypeObject* t) {
    if (!t) { csrt_throw_null_reference(); return false; }
    return (t->target->flags & CSRT_MT_BYREF) != 0;
}

bool csrt_type_is_function_pointer(TypeObject* t) {
    if (!t) { csrt_throw_null_reference(); return false; }
    return (t->target->flags & CSRT_MT_FUNCTION_POINTER) != 0;
}

bool csrt_type_is_unmanaged_function_pointer(TypeObject* t) {
    if (!t) { csrt_throw_null_reference(); return false; }
    return (t->target->flags & CSRT_MT_UNMANAGED_FUNCTION_POINTER) != 0;
}

static const csrt_FunctionPointerRecord* find_fnptr_record(TypeObject* t, const csrt_FunctionPointerTable* fnptrs, const char* what) {
    if (!t) { csrt_throw_null_reference(); return NULL; }
    if (!(t->target->flags & CSRT_MT_FUNCTION_POINTER)) {
        throw_utf8(&mt_invalid_operation, "Method may only be called on a Type for which Type.IsFunctionPointer is true.");
        return NULL;
    }
    if (fnptrs) {
        for (uint32_t i = 0; i < fnptrs->count; i++)
            if (fnptrs->records[i].mt == t->target) return &fnptrs->records[i];
    }
    throw_unsupported(t->target, what);
    return NULL;
}

TypeObject* csrt_type_make_byref(TypeObject* t, const csrt_TypeInfoTable* table);

static TypeObject* fnptr_member_type(const csrt_MethodTable* mt, bool is_byref, const csrt_TypeInfoTable* table) {
    TypeObject* type = csrt_type_from_mt(mt);
    return is_byref ? csrt_type_make_byref(type, table) : type;
}

TypeObject* csrt_type_fnptr_return_type(TypeObject* t, const csrt_FunctionPointerTable* fnptrs, const csrt_TypeInfoTable* table) {
    const csrt_FunctionPointerRecord* rec = find_fnptr_record(t, fnptrs, "Type.GetFunctionPointerReturnType()");
    if (!rec) return NULL;
    return fnptr_member_type(rec->return_mt, rec->return_byref != 0, table);
}

csrt_Array* csrt_type_fnptr_parameter_types(TypeObject* t, const csrt_FunctionPointerTable* fnptrs, const csrt_TypeInfoTable* table) {
    const csrt_FunctionPointerRecord* rec = find_fnptr_record(t, fnptrs, "Type.GetFunctionPointerParameterTypes()");
    if (!rec) return NULL;
    csrt_Array* array = csrt_new_array(sizeof(void*), rec->param_count);
    if (!array) return NULL;
    for (uint32_t i = 0; i < rec->param_count; i++) {
        bool is_byref = rec->param_byref && rec->param_byref[i] != 0;
        TypeObject* pt = fnptr_member_type(rec->param_mts[i], is_byref, table);
        if (!pt) return NULL;
        CSRT_STORE_REF(((TypeObject**)array->data)[i], pt);
    }
    return array;
}

csrt_Array* csrt_type_fnptr_calling_conventions(TypeObject* t) {
    if (!t) { csrt_throw_null_reference(); return NULL; }
    if (!(t->target->flags & CSRT_MT_FUNCTION_POINTER)) {
        throw_utf8(&mt_invalid_operation, "Method may only be called on a Type for which Type.IsFunctionPointer is true.");
        return NULL;
    }
    // Unmodified function-pointer Type objects (typeof(delegate*...), FieldType, ParameterType) always return an empty array in .NET;
    // calling convention modifiers are only exposed on modified types from GetModified*Type().
    return csrt_new_array(sizeof(void*), 0);
}

void* csrt_runtime_box(void* data, TypeObject* type, const csrt_TypeInfoTable* table) {
    if (!type) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'type')"); return NULL; }
    if (!data) { csrt_throw_null_reference(); return NULL; }
    const csrt_TypeInfo* info = info_of(type, table);
    if (!info) return NULL;
    if (info->flags & CSRT_TI_NULLABLE) {
        if (!*(const uint8_t*)data) return NULL;
        const csrt_MethodTable* umt = info->generic_count > 0 ? info->generic_args[0] : NULL;
        size_t value_offset = info->rank;
        if (!umt || umt->instance_size < 8 || value_offset == 0) { throw_unsupported(type->target, "RuntimeHelpers.Box"); return NULL; }
        size_t payload = umt->instance_size - 8;
        void* box = csrt_alloc(umt, umt->instance_size);
        bool has_refs = !(umt->flags & CSRT_MT_NO_REFERENCES);
        if (has_refs) CSRT_DIRTY_BEFORE((char*)box + 8, payload);
        memcpy((char*)box + 8, (const char*)data + value_offset, payload);
        if (has_refs) CSRT_DIRTY_AFTER((char*)box + 8, payload);
        return box;
    }
    if (!(info->flags & CSRT_TI_VALUE_TYPE)) return *(void* const*)data;
    const csrt_MethodTable* mt = info->mt;
    if (mt->instance_size < 8) { throw_unsupported(mt, "RuntimeHelpers.Box"); return NULL; }
    size_t payload = mt->instance_size - 8;
    void* box = csrt_alloc(mt, mt->instance_size);
    bool has_refs = !(mt->flags & CSRT_MT_NO_REFERENCES);
    if (has_refs) CSRT_DIRTY_BEFORE((char*)box + 8, payload);
    memcpy((char*)box + 8, data, payload);
    if (has_refs) CSRT_DIRTY_AFTER((char*)box + 8, payload);
    return box;
}

void csrt_array_initialize(csrt_Array* array, const csrt_ArrayInitTable* table) {
    if (!array) { csrt_throw_null_reference(); return; }
    if (!table || table->count == 0) return;
    const csrt_MethodTable* mt = array->mt;
    for (uint32_t r = 0; r < table->count; r++) {
        if (table->records[r].array_mt == mt) {
            uint8_t* data = (uint8_t*)csrt_array_data(array);
            size_t step = table->records[r].element_size;
            void (*ctor)(void*) = table->records[r].ctor;
            for (int64_t i = 0; i < array->length; i++)
                ctor(data + (size_t)i * step);
            return;
        }
    }
}

void csrt_run_class_constructor(TypeObject* t, const csrt_ClassInitTable* table) {
    if (!t) { throw_utf8(&mt_argument, "Handle is not initialized."); return; }
    if (!table || !table->run) return;
    const csrt_MethodTable* mt = t->target;
    for (uint32_t i = 0; i < table->plain_count; i++) {
        if (table->plain[i].mt == mt) {
            const csrt_ClassInitPlainRecord* rec = &table->plain[i];
            table->run(rec->state, rec->body, NULL, csrt_mt_name(mt));
            return;
        }
    }
    for (uint32_t i = 0; i < table->shared_count; i++) {
        if (table->shared[i].mt == mt) {
            const csrt_ClassInitSharedRecord* rec = &table->shared[i];
            table->run(rec->state, table->shared_bodies[table->shared_body_index[i]], rec->arg, csrt_mt_name(mt));
            return;
        }
    }
}

/// Type.MakeByRefType(), and the type of a by-ref parameter, return value or property.
TypeObject* csrt_type_make_byref(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* element = info_of(t, table);
    if (!element) return NULL;
    if (element->flags & CSRT_TI_BYREF) {
        // .NET: TypeLoadException (a ByRef of a ByRef is no type), naming the ByRef type and its assembly.
        char message[640];
        const char* name = csrt_mt_name(element->mt);
        snprintf(message, sizeof message, "Could not create a ByRef of a ByRef. Type: '%s'. Assembly: '%s'.",
                 name ? name : "?", element->assembly ? element->assembly : "");
        throw_utf8(&mt_type_load, message);
        return NULL;
    }
    SynthesizedByRef** bucket = &s_byrefs[((uintptr_t)element->mt >> 4) & 255];
    SynthesizedByRef* made = NULL;
    for (SynthesizedByRef* head = __atomic_load_n(bucket, __ATOMIC_ACQUIRE);;) {
        for (SynthesizedByRef* b = head; b; b = b->next)
            if (b->info.element == element->mt) {
                if (made) { free((char*)made->mt.name); free(made); }
                return csrt_type_from_mt(&b->mt);
            }
        if (!made) {
            const char* name = csrt_mt_name(element->mt);
            if (!name) name = "?";
            size_t n = strlen(name);
            char* text = malloc(n + 2);
            made = calloc(1, sizeof *made);
            if (!text || !made) { free(text); free(made); csrt_throw_out_of_memory(NULL); return NULL; }
            memcpy(text, name, n);
            memcpy(text + n, "&", 2);
            made->mt.name = text;
            made->mt.flags = CSRT_MT_BYREF;
            made->info.mt = &made->mt;
            made->info.element = element->mt;
            made->info.assembly = element->assembly;
            made->info.flags = CSRT_TI_CLASS | CSRT_TI_PUBLIC | CSRT_TI_HAS_ELEMENT_TYPE | CSRT_TI_BYREF
                | (element->flags & CSRT_TI_VISIBLE)
                | (element->flags & CSRT_TI_GENERIC_DEFINITION ? 0 : element->flags & CSRT_TI_CONTAINS_GENERIC_PARAMETERS);  // as NativeAOT
        }
        made->next = head;
        __atomic_store_n(&s_has_byref, true, __ATOMIC_RELEASE);
        if (__atomic_compare_exchange_n(bucket, &head, made, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) return csrt_type_from_mt(&made->mt);
    }
}

static const csrt_TypeInfo* synthesized_info_for(const csrt_MethodTable* mt) {
    if (mt && (mt->flags & CSRT_MT_BYREF)) return &((const SynthesizedByRef*)mt)->info;
    if (mt && (mt->flags & CSRT_MT_SYNTHESIZED_ARRAY)) return &((const SynthesizedArray*)mt)->info;
    return NULL;
}

static const csrt_TypeInfo* synthesized_array_of_locked(const csrt_MethodTable* element, uint32_t rank) {
    for (size_t i = 0; i < s_synth_arrays_count; i++)
        if (s_synth_arrays[i]->info.element == element && s_synth_arrays[i]->info.rank == rank) return &s_synth_arrays[i]->info;
    return NULL;
}

static const csrt_TypeInfo* synthesized_array_of(const csrt_MethodTable* element, uint32_t rank) {
    pthread_mutex_lock(&s_synth_arrays_mu);
    const csrt_TypeInfo* found = synthesized_array_of_locked(element, rank);
    pthread_mutex_unlock(&s_synth_arrays_mu);
    return found;
}

/// The program's method table for `element[]` (NULL if there is none), including synthesized ones.
static const csrt_TypeInfo* array_info_of(const csrt_MethodTable* element, const csrt_TypeInfoTable* table) {
    uint32_t ref = ref_to(table, element);
    const csrt_TypeRecord* records = (ref && table->count) ? typeinfo_records(table) : NULL;
    for (uint32_t e = 0; ref && e < table->count; e++)
        if ((records[e].flags_low & CSRT_TI_SZARRAY) && records[e].element == ref) return lookup_info(table->types[e]);
    return synthesized_array_of(element, 1);
}

/// The described instantiation of the one-argument generic `definition` over `element` as an interface-list entry
/// (a method table, or a tagged lazy interface: csrt.h), or NULL when the program describes none.
static const csrt_MethodTable* described_instantiation(const csrt_TypeInfoTable* table, const csrt_MethodTable* definition,
                                                        const csrt_MethodTable* element) {
    uint32_t def_ref = definition ? ref_to(table, definition) : 0;
    uint32_t elem_ref = ref_to(table, element);
    if (!def_ref || !elem_ref) return NULL;
    const csrt_TypeRecord* records = typeinfo_records(table);
    const uint32_t* refs = typeinfo_refs(table);
    for (uint32_t r = 0; r < table->count + table->lazy_count; r++) {
        if (records[r].definition != def_ref) continue;
        const uint32_t* args = refs + records[r].generic_args;
        if (args[0] != 1 || args[1] != elem_ref) continue;
        return r < table->count ? table->types[r] : (const csrt_MethodTable*)(((uintptr_t)(r - table->count) << 1) | 1);
    }
    return NULL;
}

/// Cached runtime-synthesized generic array interfaces (e.g. IList<T> for a synthesized T[] when the program never
/// described IList<T>). Guarded by s_synth_arrays_mu so concurrent MakeArrayType calls reuse the same Type.
typedef struct SynthArrayItf {
    const csrt_MethodTable* model_itf;
    const csrt_MethodTable* element;
    SynthesizedInterface* iface;
    struct SynthArrayItf* next;
} SynthArrayItf;
static SynthArrayItf* s_synth_array_itfs;

static const csrt_MethodTable* synthesize_array_generic_interface(const csrt_MethodTable* model_itf,
                                                                  const csrt_TypeInfo* model_info,
                                                                  const csrt_TypeInfo* element_info) {
    const csrt_MethodTable* element = element_info->mt;
    pthread_mutex_lock(&s_synth_arrays_mu);
    for (SynthArrayItf* n = s_synth_array_itfs; n; n = n->next)
        if (n->model_itf == model_itf && n->element == element) {
            pthread_mutex_unlock(&s_synth_arrays_mu);
            return &n->iface->mt;
        }
    pthread_mutex_unlock(&s_synth_arrays_mu);

    const char* model_name = csrt_mt_name(model_itf);
    const char* bracket = model_name ? strchr(model_name, '[') : NULL;
    if (!bracket) return NULL;
    size_t def_len = (size_t)(bracket - model_name);
    const char* elem_name = csrt_mt_name(element);
    if (!elem_name) elem_name = "?";
    size_t elem_len = strlen(elem_name);
    if (def_len > SIZE_MAX - elem_len - 4u) return NULL;

    // Pack both the generic definition name ("...IList`1") and full MT name ("...IList`1[Elem]") in one allocation.
    char* strings = malloc(def_len + 1u + def_len + 1u + elem_len + 2u);
    SynthesizedInterface* s = calloc(1, sizeof *s + sizeof(csrt_MethodTable*));
    SynthArrayItf* node = malloc(sizeof *node);
    if (!strings || !s || !node) { free(strings); free(s); free(node); return NULL; }
    char* def_name = strings;
    memcpy(def_name, model_name, def_len);
    def_name[def_len] = 0;
    char* mt_name = def_name + def_len + 1u;
    memcpy(mt_name, model_name, def_len);
    mt_name[def_len] = '[';
    memcpy(mt_name + def_len + 1u, elem_name, elem_len);
    mt_name[def_len + 1u + elem_len] = ']';
    mt_name[def_len + 2u + elem_len] = 0;

    s->mt.name = mt_name;
    s->mt.flags = CSRT_MT_INTERFACE | CSRT_MT_SYNTHESIZED_INTERFACE;
    s->name = def_name;
    s->info.mt = &s->mt;
    s->info.definition = model_info->definition;
    s->info.namespace_name = model_info->namespace_name;
    s->info.assembly = model_info->assembly;
    s->info.flags = (model_info->flags & ~(CSRT_TI_VISIBLE | CSRT_TI_CONTAINS_GENERIC_PARAMETERS | CSRT_TI_INTERFACES_INEXACT))
        | CSRT_TI_NO_INTERFACES
        | (element_info->flags & CSRT_TI_VISIBLE)
        | (element_info->flags & CSRT_TI_GENERIC_DEFINITION ? 0 : element_info->flags & CSRT_TI_CONTAINS_GENERIC_PARAMETERS);
    s->info.variance = model_info->variance;
    s->info.generic_count = 1;
    const csrt_MethodTable** args = (const csrt_MethodTable**)(s + 1);
    args[0] = element;
    s->info.generic_args = args;

    pthread_mutex_lock(&s_synth_arrays_mu);
    for (SynthArrayItf* n = s_synth_array_itfs; n; n = n->next)
        if (n->model_itf == model_itf && n->element == element) {
            pthread_mutex_unlock(&s_synth_arrays_mu);
            free(strings); free(s); free(node);
            return &n->iface->mt;
        }
    node->model_itf = model_itf;
    node->element = element;
    node->iface = s;
    node->next = s_synth_array_itfs;
    s_synth_array_itfs = node;
    pthread_mutex_unlock(&s_synth_arrays_mu);
    return &s->mt;
}

/// The interface list of a synthesized reference-element array (.NET: ICloneable, IList, ICollection, IEnumerable,
/// IStructuralComparable, IStructuralEquatable; plus for 1-D arrays IList<T>, ICollection<T>, IEnumerable<T>,
/// IReadOnlyList<T>, IReadOnlyCollection<T>): copied from a described reference array in .NET's order, with
/// element-generic entries resolved to `element` (from described metadata when present, else synthesized).
/// Runs unlocked: unpacking may throw OutOfMemoryException.
static const csrt_MethodTable** synthesized_array_interfaces(const csrt_TypeInfo* element_info, bool include_generic,
                                                             uint32_t* count, bool* exact) {
    *count = 0;
    *exact = false;
    const csrt_TypeInfoTable* table = __atomic_load_n(&s_table, __ATOMIC_ACQUIRE);
    if (!table) return NULL;
    const csrt_TypeRecord* records = typeinfo_records(table);
    const csrt_TypeInfo* model = NULL;
    for (uint32_t e = 0; e < table->count && !model; e++) {
        uint64_t flags = CSRT_TYPE_RECORD_FLAGS(&records[e]);
        if (!(flags & CSRT_TI_SZARRAY) || (flags & (CSRT_TI_NO_INTERFACES | CSRT_TI_INTERFACES_INEXACT))) continue;
        uint32_t elem_ref = records[e].element;
        if (!elem_ref || elem_ref > table->count || !(CSRT_TYPE_RECORD_FLAGS(&records[elem_ref - 1]) & CSRT_TI_REFERENCE_TYPE)) continue;
        const csrt_TypeInfo* info = lookup_info(table->types[e]);
        if (info && info->interface_count) model = info;
    }
    if (!model) return NULL;
    const csrt_MethodTable** list = malloc(model->interface_count * sizeof *list);
    if (!list) return NULL;
    bool all = true;
    for (uint32_t i = 0; i < model->interface_count; i++) {
        const csrt_MethodTable* itf = interface_at(model, i);
        const csrt_TypeInfo* itf_info = itf ? lookup_info(itf) : NULL;
        if (!itf_info) { free(list); return NULL; }
        if (!(itf_info->flags & CSRT_TI_ARRAY_INTERFACE)) { list[(*count)++] = model->interfaces[i]; continue; }
        if (!include_generic) continue;
        const csrt_MethodTable* made = described_instantiation(table, itf_info->definition, element_info->mt);
        if (!made) made = synthesize_array_generic_interface(itf, itf_info, element_info);
        if (made) list[(*count)++] = made;
        else all = false;
    }
    *exact = all;
    return list;
}

/// Allocate a T[] method table + TypeInfo for a reference-type element the program described but
/// never allocated as T[]. Locked: binders create many distinct element types concurrently.
static const csrt_TypeInfo* synthesize_szarray(const csrt_TypeInfo* element_info) {
    const csrt_MethodTable* element = element_info->mt;
    const csrt_TypeInfo* existing = synthesized_array_of(element, 1);
    if (existing) return existing;
    uint32_t interface_count = 0;
    bool interfaces_exact = false;
    const csrt_MethodTable** interfaces = synthesized_array_interfaces(element_info, true, &interface_count, &interfaces_exact);
    pthread_mutex_lock(&s_synth_arrays_mu);
    existing = synthesized_array_of_locked(element, 1);
    if (existing) { pthread_mutex_unlock(&s_synth_arrays_mu); free(interfaces); return existing; }

    const char* ename = csrt_mt_name(element);
    if (!ename) ename = "?";
    size_t n = strlen(ename);
    char* name = malloc(n + 3);
    if (!name) { pthread_mutex_unlock(&s_synth_arrays_mu); free(interfaces); csrt_throw_out_of_memory(NULL); return NULL; }
    memcpy(name, ename, n);
    name[n] = '['; name[n + 1] = ']'; name[n + 2] = 0;

    SynthesizedArray* syn = calloc(1, sizeof *syn);
    if (!syn) { free(name); pthread_mutex_unlock(&s_synth_arrays_mu); free(interfaces); csrt_throw_out_of_memory(NULL); return NULL; }
    syn->name = name;
    syn->array_mt.header.base = &csrt_Array_MT.header;
    syn->array_mt.header.name = name;
    syn->array_mt.header.instance_size = 0;
    // Reference elements, but no element table: the Type's method table may not be the one its instances
    // carry (library types). Stores and copies are still checked, against info.element through the described
    // types (csrt_array_store_check / csrt_array_copy_checked, synthesized_ref_element in csrt.c).
    syn->array_mt.header.flags = CSRT_MT_REFERENCE_ELEMENTS | CSRT_MT_SYNTHESIZED_ARRAY;
    syn->array_mt.element = NULL;
    syn->array_mt.header.interfaces = NULL;
    syn->array_mt.header.interface_count = 0;
    syn->array_mt.header.reserved = (uint32_t)sizeof(void*);
    syn->array_mt.vtable[0] = (void*)csrt_object_to_string_default;
    syn->array_mt.vtable[1] = (void*)csrt_object_equals_default;
    syn->array_mt.vtable[2] = (void*)csrt_object_get_hash_code_default;
    // Match ModuleCodeGen.TypeInfo array flags (Class|Public|Sealed|Array|HasElementType|ReferenceType|SZArray|Serializable|MetadataSerializable + element Visible).
    syn->info.mt = &syn->array_mt.header;
    syn->info.base = &csrt_Array_MT.header;
    syn->info.element = element;
    syn->info.assembly = element_info->assembly;  // T[]'s assembly is T's, as for rectangular arrays
    syn->info.interfaces = interfaces;
    syn->info.interface_count = interface_count;
    syn->info.flags = CSRT_TI_CLASS | CSRT_TI_PUBLIC | CSRT_TI_SEALED | CSRT_TI_ARRAY | CSRT_TI_HAS_ELEMENT_TYPE
        | CSRT_TI_SZARRAY | CSRT_TI_REFERENCE_TYPE | CSRT_TI_SERIALIZABLE | CSRT_TI_METADATA_SERIALIZABLE
        | (element_info->flags & CSRT_TI_VISIBLE) | (interfaces_exact ? 0 : CSRT_TI_INTERFACES_INEXACT);
    syn->info.rank = 1;

    if (s_synth_arrays_count == s_synth_arrays_cap) {
        size_t ncap = s_synth_arrays_cap ? s_synth_arrays_cap * 2 : 8;
        SynthesizedArray** grown = realloc(s_synth_arrays, ncap * sizeof *grown);
        if (!grown) {
            free(name); free(syn); free(interfaces);
            pthread_mutex_unlock(&s_synth_arrays_mu);
            csrt_throw_out_of_memory(NULL);
            return NULL;
        }
        s_synth_arrays = grown;
        s_synth_arrays_cap = ncap;
    }
    s_synth_arrays[s_synth_arrays_count++] = syn;
    csrt_synth_assignable_fn = csrt_type_mt_assignable;
    pthread_mutex_unlock(&s_synth_arrays_mu);
    return &syn->info;
}

static const csrt_TypeInfo* ensure_szarray(const csrt_TypeInfo* element_info, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* array = array_info_of(element_info->mt, table);
    return array ? array : synthesize_szarray(element_info);
}

/// Allocate a rectangular T[,...] method table + TypeInfo for a reference-type element (rank 2..32).
static const csrt_TypeInfo* synthesize_mdarray(const csrt_TypeInfo* element_info, uint32_t rank) {
    if (rank < 2 || rank > 32) return NULL;
    const csrt_MethodTable* element = element_info->mt;
    const csrt_TypeInfo* existing = synthesized_array_of(element, rank);
    if (existing) return existing;
    uint32_t interface_count = 0;
    bool interfaces_exact = false;
    const csrt_MethodTable** interfaces = synthesized_array_interfaces(element_info, false, &interface_count, &interfaces_exact);
    pthread_mutex_lock(&s_synth_arrays_mu);
    existing = synthesized_array_of_locked(element, rank);
    if (existing) { pthread_mutex_unlock(&s_synth_arrays_mu); free(interfaces); return existing; }

    const char* ename = csrt_mt_name(element);
    if (!ename) ename = "?";
    size_t n = strlen(ename);
    // "Name[" + (rank - 1) commas + "]" + NUL
    char* name = malloc(n + (size_t)rank + 2);
    if (!name) { pthread_mutex_unlock(&s_synth_arrays_mu); free(interfaces); csrt_throw_out_of_memory(NULL); return NULL; }
    memcpy(name, ename, n);
    name[n] = '[';
    for (uint32_t i = 0; i < rank - 1; i++) name[n + 1 + i] = ',';
    name[n + rank] = ']';
    name[n + rank + 1] = 0;

    SynthesizedArray* syn = calloc(1, sizeof *syn);
    if (!syn) { free(name); pthread_mutex_unlock(&s_synth_arrays_mu); free(interfaces); csrt_throw_out_of_memory(NULL); return NULL; }
    size_t header_bytes = sizeof(csrt_Array) + (size_t)rank * sizeof(int64_t);
    syn->name = name;
    syn->array_mt.header.base = &csrt_Array_MT.header;
    syn->array_mt.header.name = name;
    syn->array_mt.header.instance_size = (uint32_t)sizeof(void*);
    syn->array_mt.header.flags = CSRT_MT_MDARRAY | CSRT_MT_REFERENCE_ELEMENTS | CSRT_MT_SYNTHESIZED_ARRAY;
    syn->array_mt.element = NULL;
    syn->array_mt.header.interfaces = NULL;
    syn->array_mt.header.interface_count = 0;
    syn->array_mt.header.reserved = rank | ((uint32_t)header_bytes << 16);
    syn->array_mt.vtable[0] = (void*)csrt_object_to_string_default;
    syn->array_mt.vtable[1] = (void*)csrt_object_equals_default;
    syn->array_mt.vtable[2] = (void*)csrt_object_get_hash_code_default;
    syn->info.mt = &syn->array_mt.header;
    syn->info.base = &csrt_Array_MT.header;
    syn->info.element = element;
    syn->info.assembly = element_info->assembly;
    syn->info.interfaces = interfaces;
    syn->info.interface_count = interface_count;
    syn->info.flags = CSRT_TI_CLASS | CSRT_TI_PUBLIC | CSRT_TI_SEALED | CSRT_TI_ARRAY | CSRT_TI_HAS_ELEMENT_TYPE
        | CSRT_TI_VARIABLE_BOUND_ARRAY | CSRT_TI_REFERENCE_TYPE | CSRT_TI_SERIALIZABLE | CSRT_TI_METADATA_SERIALIZABLE
        | (element_info->flags & CSRT_TI_VISIBLE) | (interfaces_exact ? 0 : CSRT_TI_INTERFACES_INEXACT);
    syn->info.rank = rank;

    if (s_synth_arrays_count == s_synth_arrays_cap) {
        size_t ncap = s_synth_arrays_cap ? s_synth_arrays_cap * 2 : 8;
        SynthesizedArray** grown = realloc(s_synth_arrays, ncap * sizeof *grown);
        if (!grown) {
            free(name); free(syn); free(interfaces);
            pthread_mutex_unlock(&s_synth_arrays_mu);
            csrt_throw_out_of_memory(NULL);
            return NULL;
        }
        s_synth_arrays = grown;
        s_synth_arrays_cap = ncap;
    }
    s_synth_arrays[s_synth_arrays_count++] = syn;
    csrt_synth_assignable_fn = csrt_type_mt_assignable;
    pthread_mutex_unlock(&s_synth_arrays_mu);
    return &syn->info;
}

/// Type.MakeArrayType().
TypeObject* csrt_type_make_array(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    // Value-type arrays need the element layout at allocation time; synthesizing only covers refs.
    if (!(info->flags & CSRT_TI_REFERENCE_TYPE)) {
        const csrt_TypeInfo* array = array_info_of(t->target, table);
        if (!array) { throw_formatted(&mt_not_supported, "MakeArrayType producing '%s[]' is not supported by csharpc yet: the program has no arrays of it.", full_name(t)); return NULL; }
        return csrt_type_from_mt(array->mt);
    }
    const csrt_TypeInfo* array = ensure_szarray(info, table);
    if (!array) return NULL;
    return csrt_type_from_mt(array->mt);
}

void* csrt_array_new_of_type(void* type, int32_t length);  // csrt.c

/// Array.CreateInstance(elementType, length) once the corelib checked the arguments: arrays of reference
/// types (their elements are pointers), and of value types the program has a T[] of (its method table
/// knows the element size).
csrt_Array* csrt_array_create_instance(TypeObject* element, int64_t length, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(element, table);
    if (!info) return NULL;
    if (!(info->flags & CSRT_TI_REFERENCE_TYPE)) {
        const csrt_TypeInfo* array = array_info_of(element->target, table);
        if (!array || (array->flags & CSRT_TI_NO_EETYPE) || array->mt->base != &csrt_Array_MT.header || array->mt->reserved == 0) {
            throw_formatted(&mt_not_supported, "Array.CreateInstance of the value-type array '%s[]' is not supported by csharpc yet.", full_name(element));
            return NULL;
        }
        return csrt_array_new_of_type(csrt_type_from_mt(array->mt), (int32_t)length);
    }
    const csrt_TypeInfo* array = ensure_szarray(info, table);
    if (!array) return NULL;
    csrt_Array* result = csrt_new_array(sizeof(void*), length);
    if (!result) return NULL;
    result->mt = array->mt;
    return result;
}

/// Array.CreateInstance(elementType, lengths) of rank >= 2 (the corelib checked the arguments): a zeroed rectangular array of the
/// program's own element[,...] type (csharpc creates no method table at run time), laid out as FunctionCodeGen.NewMdArray lays it out.
csrt_Array* csrt_mdarray_create_instance(TypeObject* element, csrt_Array* lengths, const csrt_TypeInfoTable* table) {
    if (!element || !lengths) { csrt_throw_null_reference(); return NULL; }
    const csrt_TypeInfo* elem_info = info_of(element, table);
    if (!elem_info) return NULL;
    int64_t rank = lengths->length;
    const csrt_MethodTable* array_mt = NULL;
    size_t total = table ? (size_t)table->type_count : 0;
    for (size_t i = 0; i < total && !array_mt; i++) {
        const csrt_MethodTable* mt = table->types[i];
        if (!mt || !(mt->flags & CSRT_MT_MDARRAY) || (int64_t)CSRT_MDARRAY_RANK(mt) != rank) continue;
        const csrt_TypeInfo* info = lookup_info(mt);
        if (info && info->element == element->target) array_mt = mt;
    }
    if (!array_mt && (elem_info->flags & CSRT_TI_REFERENCE_TYPE) && rank >= 2 && rank <= 32) {
        const csrt_TypeInfo* synth = synthesize_mdarray(elem_info, (uint32_t)rank);
        if (!synth) return NULL;
        array_mt = synth->mt;
    }
    if (!array_mt) {
        char message[640];
        snprintf(message, sizeof message, "Array.CreateInstance of a rectangular array ('%s', rank %lld) is not supported by csharpc yet.",
                 full_name(element), (long long)rank);
        throw_utf8(&mt_not_supported, message);
        return NULL;
    }
    // As .NET 11 (verified: (100000,100000,0) throws OOM while (100000,0,100000) returns 0; negative dims
    // are checked upfront by TypeExtras.CreateArrayInstance): check overflow per dimension in order.
    const int32_t* dims = (const int32_t*)lengths->data;
    int64_t count = 1;
    for (int64_t d = 0; d < rank; d++) {
        if (dims[d] < 0) { csrt_throw_overflow(); return NULL; }
        count *= dims[d];
        if (count > CSRT_MAX_ARRAY_LENGTH) { csrt_throw_out_of_memory("Array dimensions exceeded supported range."); return NULL; }
    }
    size_t header = CSRT_MDARRAY_HEADER(array_mt);
    size_t element_size = array_mt->instance_size;
    size_t max_bytes = sizeof(size_t) == 4 ? (size_t)INT32_MAX : (size_t)INT64_MAX;
    if (header > max_bytes || (element_size && (size_t)count > (max_bytes - header) / element_size)) {
        csrt_throw_out_of_memory("Array dimensions exceeded supported range.");
        return NULL;
    }
    csrt_MdArray* array = csrt_alloc(array_mt, (int64_t)(header + (size_t)count * element_size));
    if (!array) return NULL;
    array->length = count;
    for (int64_t d = 0; d < rank; d++) array->lengths[d] = dims[d];
    return (csrt_Array*)array;
}

/// Array.SetValue(value, flatIndex) on a 1-D or rectangular array (the corelib checks rank and computes flatIndex).
void csrt_array_set_value(csrt_Array* array, void* value, int64_t index, const csrt_TypeInfoTable* table) {
    if (!array) { csrt_throw_null_reference(); return; }
    if (!__atomic_load_n(&s_table, __ATOMIC_ACQUIRE)) __atomic_store_n(&s_table, table, __ATOMIC_RELEASE);
    const csrt_TypeInfo* info = info_for(array->mt);
    if (!info) return;
    if (!(info->flags & CSRT_TI_ARRAY)) { throw_utf8(&mt_argument, "Only single dimension arrays are supported here."); return; }
    const csrt_TypeInfo* element = info_for(info->element);
    if (!element) return;
    uint8_t* data = (uint8_t*)csrt_array_data(array);
    if (!(element->flags & CSRT_TI_REFERENCE_TYPE)) {
        // A value-type element: the value must be a box of exactly that type (null stores the default).
        uint32_t size = (array->mt->flags & CSRT_MT_MDARRAY)
            ? (info->element->instance_size > 8 ? (uint32_t)(info->element->instance_size - 8) : 0)
            : array->mt->reserved;
        if ((element->flags & CSRT_TI_NULLABLE) || size == 0 || size != info->element->instance_size - 8) {
            throw_formatted(&mt_not_supported, "Array.SetValue on an array of value type '%s' is not supported by csharpc yet.", csrt_mt_name(info->element));
            return;
        }
        if ((uint64_t)index >= (uint64_t)array->length) { throw_utf8(&mt_index_out_of_range, "Index was outside the bounds of the array."); return; }
        if (value && ((csrt_Object*)value)->mt != info->element) {
            // .NET's InternalSetValue: an enum stores into an array of exactly its underlying type (the same bits, so the
            // sizes agree); nothing but the enum itself stores into an enum array.
            const csrt_TypeInfo* from = lookup_info(((csrt_Object*)value)->mt);
            const csrt_MethodTable* underlying = from && (from->flags & CSRT_TI_ENUM) ? from->element : NULL;
            if ((element->flags & CSRT_TI_ENUM) || !underlying || underlying != info->element) {
                throw_utf8(&mt_invalid_cast, "Object cannot be stored in an array of this type.");
                return;
            }
        }
        if (value) {
            void* dst = data + (size_t)index * size;
            CSRT_DIRTY_BEFORE(dst, size);  // the struct may hold references
            memcpy(dst, (char*)value + 8, size);
            CSRT_DIRTY_AFTER(dst, size);
        }
        else memset(data + (size_t)index * size, 0, size);
        return;
    }
    if ((uint64_t)index >= (uint64_t)array->length) { throw_utf8(&mt_index_out_of_range, "Index was outside the bounds of the array."); return; }
    if (value) {
        const csrt_TypeInfo* from = info_for(((csrt_Object*)value)->mt);
        if (!from) return;
        if (!assignable(element, from)) { throw_utf8(&mt_invalid_cast, "Object cannot be stored in an array of this type."); return; }
    }
    CSRT_STORE_REF(((void**)data)[index], value);
}

/// Array.GetValue(flatIndex) on a 1-D or rectangular array (synthesized T[] included).
void* csrt_array_get_value(csrt_Array* array, int64_t index, const csrt_TypeInfoTable* table) {
    if (!array) { csrt_throw_null_reference(); return NULL; }
    if (!__atomic_load_n(&s_table, __ATOMIC_ACQUIRE)) __atomic_store_n(&s_table, table, __ATOMIC_RELEASE);
    const csrt_TypeInfo* info = info_for(array->mt);
    if (!info) return NULL;
    if (!(info->flags & CSRT_TI_ARRAY)) { throw_utf8(&mt_argument, "Only single dimension arrays are supported here."); return NULL; }
    const csrt_TypeInfo* element = info_for(info->element);
    if (!element) return NULL;
    uint8_t* data = (uint8_t*)csrt_array_data(array);
    if (!(element->flags & CSRT_TI_REFERENCE_TYPE)) {
        // A value-type element: a new box of it.
        uint32_t size = (array->mt->flags & CSRT_MT_MDARRAY)
            ? (info->element->instance_size > 8 ? (uint32_t)(info->element->instance_size - 8) : 0)
            : array->mt->reserved;
        if ((element->flags & CSRT_TI_NULLABLE) || size == 0 || size != info->element->instance_size - 8) {
            throw_formatted(&mt_not_supported, "Array.GetValue on an array of value type '%s' is not supported by csharpc yet.", csrt_mt_name(info->element));
            return NULL;
        }
        if ((uint64_t)index >= (uint64_t)array->length) { throw_utf8(&mt_index_out_of_range, "Index was outside the bounds of the array."); return NULL; }
        void* box = csrt_alloc(info->element, 8 + (int64_t)size);
        bool has_refs = !(info->element->flags & CSRT_MT_NO_REFERENCES);
        if (has_refs) CSRT_DIRTY_BEFORE((char*)box + 8, size);
        memcpy((char*)box + 8, data + (size_t)index * size, size);
        if (has_refs) CSRT_DIRTY_AFTER((char*)box + 8, size);
        return box;
    }
    if ((uint64_t)index >= (uint64_t)array->length) { throw_utf8(&mt_index_out_of_range, "Index was outside the bounds of the array."); return NULL; }
    return ((void**)data)[index];
}

/// Type.GenericParameterAttributes (kept in the variance field of a generic parameter's entry).
int32_t csrt_type_generic_parameter_attributes(TypeObject* t, const csrt_TypeInfoTable* table) {
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return 0;
    if (!(info->flags & CSRT_TI_GENERIC_PARAMETER)) {
        throw_utf8(&mt_invalid_operation, "Method may only be called on a Type for which Type.IsGenericParameter is true.");
        return 0;
    }
    return (int32_t)info->variance;
}

/// Payload width of an enum or primitive integral (element class, csrt.h); 0 if not integral.
static size_t integral_width(uint32_t element_class) {
    switch (element_class) { case 1: return 1; case 2: return 2; case 3: return 4; case 4: return 8; case 5: return sizeof(void*); default: return 0; }
}

/// Enum.ToObject(enumType, value): a box of the enum holding the integral (or enum) value, truncated
/// to the enum's width as .NET does.
void* csrt_enum_to_object(TypeObject* t, void* value, const csrt_TypeInfoTable* table) {
    if (!t) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'enumType')"); return NULL; }
    const csrt_TypeInfo* target = info_of(t, table);
    if (!target) return NULL;
    if (!(target->flags & CSRT_TI_ENUM)) { throw_utf8(&mt_argument, "Type provided must be an Enum. (Parameter 'enumType')"); return NULL; }
    if (!value) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'value')"); return NULL; }
    const csrt_TypeInfo* source = info_for(((csrt_Object*)value)->mt);
    if (!source) return NULL;
    size_t from = integral_width(element_class(source)), to = integral_width(element_class(target));
    if (!from || !(source->flags & (CSRT_TI_PRIMITIVE | CSRT_TI_ENUM)) || ((source->flags & CSRT_TI_PRIMITIVE) && ((csrt_Object*)value)->mt == &csrt_Boxed_Char_MT.header)) {
        throw_utf8(&mt_argument, "The value passed in must be an enum base or an underlying type for an enum, such as an Int32. (Parameter 'value')");
        return NULL;
    }
    uint64_t bits = 0;
    memcpy(&bits, (char*)value + 8, from);  // little-endian targets: the low bytes
    // Sign-extend a signed source (boxed Int*/SByte, or a signed enum's underlying CorElementType in reserved) before truncating.
    const csrt_MethodTable* smt = ((csrt_Object*)value)->mt;
    uint32_t ekind = (smt->flags & CSRT_MT_ENUM) ? smt->reserved : 0;
    bool signed_source = smt == &csrt_Boxed_SByte_MT.header || smt == &csrt_Boxed_Int16_MT.header || smt == &csrt_Boxed_Int32_MT.header
        || smt == &csrt_Boxed_Int64_MT.header || smt == &csrt_Boxed_IntPtr_MT.header
        || ekind == 4 || ekind == 6 || ekind == 8 || ekind == 10 || ekind == 0x18;
    if (signed_source && from < 8 && (bits >> (8 * from - 1)) & 1) bits |= ~0ull << (8 * from);
    void* box = csrt_alloc(t->target, (int64_t)(8 + to));
    memcpy((char*)box + 8, &bits, to);
    return box;
}

/// RuntimeHelpers.GetUninitializedObject(type): a zeroed instance (or box) without running a constructor.
/// The corelib (ReflectionRuntime.GetUninitializedObject) has made .NET's checks; these are a backstop.
void* csrt_type_uninitialized_object(TypeObject* t, const csrt_TypeInfoTable* table) {
    if (!t) { throw_utf8(&mt_argument_null, "Value cannot be null. (Parameter 'type')"); return NULL; }
    const csrt_TypeInfo* info = info_of(t, table);
    if (!info) return NULL;
    if (info->flags & (CSRT_TI_ARRAY | CSRT_TI_POINTER | CSRT_TI_BYREF_LIKE | CSRT_TI_CONTAINS_GENERIC_PARAMETERS | CSRT_TI_ABSTRACT
                       | CSRT_TI_INTERFACE | CSRT_TI_NULLABLE) || t->target == &csrt_String_MT.header) {
        throw_formatted(&mt_not_supported, "RuntimeHelpers.GetUninitializedObject of '%s' is not supported by csharpc yet.", full_name(t));
        return NULL;
    }
    if (t->target->instance_size == 0) {
        throw_formatted(&mt_not_supported, "RuntimeHelpers.GetUninitializedObject of '%s' is not supported by csharpc yet: the program has no instances of it.", full_name(t));
        return NULL;
    }
    return csrt_alloc(t->target, t->target->instance_size);
}

static Index s_reflection_index;
static Index s_delegate_index;

static const csrt_ReflectionInfo* s_inflated_refl;
static const csrt_ReflectionInfo* (*s_refl_inflater)(const csrt_ReflectionTable* table);
static const csrt_DelegateMethodEntry* s_inflated_del;
static const csrt_DelegateMethodEntry* (*s_del_inflater)(const csrt_DelegateMethodTable* table);
static const csrt_VirtualDelegateMethodEntry* s_inflated_vdel;
static const csrt_VirtualDelegateMethodEntry* (*s_vdel_inflater)(const csrt_VirtualDelegateMethodTable* table);

static inline size_t refl_align8(size_t n) { return (n + 7u) & ~(size_t)7u; }

static inline const void* refl_ptr(const void* const* ptrs, uint32_t ptr_count, uint32_t idx) {
    if (!idx) return NULL;
    if (idx > ptr_count) abort();
    return ptrs[idx - 1u];
}

static inline const char* refl_str(const char* names, uint32_t names_bytes, uint32_t off) {
    if (!off) return NULL;
    if (off > names_bytes) abort();
    return names + (off - 1u);
}

#define REFL_SLICE(T, base, count, idx) ((idx) == 0u ? (const T*)NULL : ((idx) <= (count) ? &(base)[(idx) - 1u] : (abort(), (const T*)NULL)))
#define REFL_SLICE_N(T, base, total, idx, slice_len) \
    ((idx) == 0u ? ((slice_len) == 0u ? (const T*)NULL : (abort(), (const T*)NULL)) \
                 : (((uint64_t)(idx) - 1u + (uint64_t)(slice_len) <= (uint64_t)(total)) ? &(base)[(idx) - 1u] : (abort(), (const T*)NULL)))
// AttributeCountValue (ModuleCodeGen.SourceAttributes.cs) packs pseudo count (bits 24..29),
// AttributesUnknown (bit 30), and NullableExplicit (bit 31) into attribute_count/return_attribute_count.
#define REFL_ATTR_COUNT_MASK 0x00FFFFFFu

static bool refl_add_size(size_t* acc, size_t n, size_t elem) {
    if (elem && n > SIZE_MAX / elem) return false;
    size_t bytes = refl_align8(n * elem);
    if (bytes < n * elem || bytes > SIZE_MAX - *acc) return false;
    *acc += bytes;
    return true;
}

CSRT_COLD static void refl_decode_attrs_params_methods(
    const void* const* ptrs, uint32_t pc, const char* names, uint32_t names_bytes,
    const uint8_t* raw_attrs, uint32_t attr_count, csrt_AttributeRecord* attrs,
    const uint8_t* raw_params, uint32_t param_count, csrt_ParameterRecord* params,
    const uint8_t* raw_methods, uint32_t method_count, csrt_MethodRecord* methods) {
    size_t s_attr = (size_t)attr_count * 4u;
    for (uint32_t i = 0; i < attr_count; i++) {
        size_t o = (size_t)i * 4u;
        attrs[i].type   = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_attrs + 0u * s_attr + o));
        attrs[i].create = (void* (*)(void))refl_ptr(ptrs, pc, ti_read_le32(raw_attrs + 1u * s_attr + o));
        attrs[i].data   = (const csrt_AttributeData*)refl_ptr(ptrs, pc, ti_read_le32(raw_attrs + 2u * s_attr + o));
    }

    size_t s_param = (size_t)param_count * 4u;
    for (uint32_t i = 0; i < param_count; i++) {
        size_t o = (size_t)i * 4u;
        params[i].name            = refl_str(names, names_bytes, ti_read_le32(raw_params + 0u * s_param + o));
        params[i].type            = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_params + 1u * s_param + o));
        params[i].default_value   = (void* (*)(void))refl_ptr(ptrs, pc, ti_read_le32(raw_params + 2u * s_param + o));
        params[i].attribute_count = ti_read_le32(raw_params + 4u * s_param + o);
        params[i].attributes      = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_params + 3u * s_param + o), params[i].attribute_count & REFL_ATTR_COUNT_MASK);
        params[i].flags           = ti_read_le32(raw_params + 5u * s_param + o);
    }

    size_t s_method = (size_t)method_count * 4u;
    for (uint32_t i = 0; i < method_count; i++) {
        size_t o = (size_t)i * 4u;
        methods[i].name                   = refl_str(names, names_bytes, ti_read_le32(raw_methods + 0u * s_method + o));
        methods[i].declaring              = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_methods + 1u * s_method + o));
        methods[i].return_type            = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_methods + 2u * s_method + o));
        methods[i].invoke                 = (void* (*)(void*, void*))refl_ptr(ptrs, pc, ti_read_le32(raw_methods + 3u * s_method + o));
        methods[i].parameter_count        = ti_read_le32(raw_methods + 6u * s_method + o);
        methods[i].attribute_count        = ti_read_le32(raw_methods + 7u * s_method + o);
        methods[i].parameters             = REFL_SLICE_N(csrt_ParameterRecord, params, param_count, ti_read_le32(raw_methods + 4u * s_method + o), methods[i].parameter_count);
        methods[i].attributes             = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_methods + 5u * s_method + o), methods[i].attribute_count & REFL_ATTR_COUNT_MASK);
        methods[i].method_attributes      = ti_read_le32(raw_methods + 8u * s_method + o);
        methods[i].flags                  = ti_read_le32(raw_methods + 9u * s_method + o);
        methods[i].function               = refl_ptr(ptrs, pc, ti_read_le32(raw_methods + 10u * s_method + o));
        uint32_t mid                      = ti_read_le32(raw_methods + 11u * s_method + o);
        methods[i].identity               = mid ? (const void*)(((uintptr_t)mid << 1) | 1u) : NULL;
        methods[i].open_function          = refl_ptr(ptrs, pc, ti_read_le32(raw_methods + 12u * s_method + o));
        methods[i].return_attribute_count = ti_read_le32(raw_methods + 14u * s_method + o);
        methods[i].return_attributes      = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_methods + 13u * s_method + o), methods[i].return_attribute_count & REFL_ATTR_COUNT_MASK);
        methods[i].impl_attributes        = ti_read_le32(raw_methods + 15u * s_method + o);
    }
}

CSRT_COLD static uint8_t* inflate_compressed_refl_blob(
    const void* entries, int64_t count, uint32_t min_header, const char* table_name,
    const csrt_CompressedReflection** comp_out, uint64_t* expected_out) {
    const csrt_CompressedReflection* comp = (const csrt_CompressedReflection*)entries;
    if (!comp || !comp->blob || comp->raw_size < min_header || count >= 0) {
        fflush(stdout);
        fprintf(stderr, "csharpc: the %s is corrupt" CSRT_NEWLINE, table_name);
        abort();
    }
    uint8_t* raw = type_os_alloc(comp->raw_size);
    if (!raw) abort();
    if (!csrt_inflate(comp->blob, comp->comp_size, raw, comp->raw_size)) {
        type_os_free(raw, comp->raw_size);
        fflush(stdout);
        fprintf(stderr, "csharpc: the %s is corrupt" CSRT_NEWLINE, table_name);
        abort();
    }
    *comp_out = comp;
    *expected_out = (uint64_t)(-(count + 1)) + 1u;
    return raw;
}

CSRT_COLD static void refl_table_corrupt(uint8_t* raw, size_t raw_size, const char* table_name) {
    type_os_free(raw, raw_size);
    fflush(stdout);
    fprintf(stderr, "csharpc: the %s is corrupt" CSRT_NEWLINE, table_name);
    abort();
}

CSRT_COLD static const csrt_ReflectionInfo* inflate_reflection_table(const csrt_ReflectionTable* table) {
    const csrt_ReflectionInfo* cached = __atomic_load_n(&s_inflated_refl, __ATOMIC_ACQUIRE);
    if (cached) return cached;
    const csrt_CompressedReflection* comp;
    uint64_t expected_entries;
    uint8_t* raw = inflate_compressed_refl_blob(table->entries, table->count, 32u, "reflection table", &comp, &expected_entries);
    uint32_t entry_count  = ti_read_le32(raw + 0u);
    uint32_t method_count = ti_read_le32(raw + 4u);
    uint32_t param_count  = ti_read_le32(raw + 8u);
    uint32_t prop_count   = ti_read_le32(raw + 12u);
    uint32_t field_count  = ti_read_le32(raw + 16u);
    uint32_t event_count  = ti_read_le32(raw + 20u);
    uint32_t attr_count   = ti_read_le32(raw + 24u);
    uint32_t names_bytes  = ti_read_le32(raw + 28u);
    uint64_t words = (uint64_t)entry_count * 17u
        + (uint64_t)method_count * 16u
        + (uint64_t)param_count * 6u
        + (uint64_t)prop_count * 7u
        + (uint64_t)field_count * 8u
        + (uint64_t)event_count * 10u
        + (uint64_t)attr_count * 3u;
    if ((uint64_t)entry_count != expected_entries
        || words > (SIZE_MAX - 32u) / 4u
        || 32u + words * 4u + (uint64_t)names_bytes != (uint64_t)comp->raw_size) {
        refl_table_corrupt(raw, comp->raw_size, "reflection table");
    }
    const uint8_t* p = raw + 32u;
    const uint8_t* raw_entries = p; p += (size_t)entry_count * 17u * 4u;
    const uint8_t* raw_methods = p; p += (size_t)method_count * 16u * 4u;
    const uint8_t* raw_params  = p; p += (size_t)param_count * 6u * 4u;
    const uint8_t* raw_props   = p; p += (size_t)prop_count * 7u * 4u;
    const uint8_t* raw_fields  = p; p += (size_t)field_count * 8u * 4u;
    const uint8_t* raw_events  = p; p += (size_t)event_count * 10u * 4u;
    const uint8_t* raw_attrs   = p; p += (size_t)attr_count * 3u * 4u;
    const uint8_t* raw_names   = p;
    if (names_bytes && raw_names[names_bytes - 1u] != '\0') {
        type_os_free(raw, comp->raw_size);
        fflush(stdout);
        fputs("csharpc: the reflection table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }

    size_t total = 0;
    size_t off_entries = total; if (!refl_add_size(&total, entry_count, sizeof(csrt_ReflectionInfo))) abort();
    size_t off_methods = total; if (!refl_add_size(&total, method_count, sizeof(csrt_MethodRecord))) abort();
    size_t off_params  = total; if (!refl_add_size(&total, param_count, sizeof(csrt_ParameterRecord))) abort();
    size_t off_props   = total; if (!refl_add_size(&total, prop_count, sizeof(csrt_PropertyRecord))) abort();
    size_t off_fields  = total; if (!refl_add_size(&total, field_count, sizeof(csrt_FieldRecord))) abort();
    size_t off_events  = total; if (!refl_add_size(&total, event_count, sizeof(csrt_EventRecord))) abort();
    size_t off_attrs   = total; if (!refl_add_size(&total, attr_count, sizeof(csrt_AttributeRecord))) abort();
    size_t off_names   = total; if (!refl_add_size(&total, names_bytes, 1u)) abort();
    uint8_t* mem = calloc(1, total ? total : 1u);
    if (!mem) { type_os_free(raw, comp->raw_size); abort(); }

    csrt_ReflectionInfo*  entries = (csrt_ReflectionInfo*)(mem + off_entries);
    csrt_MethodRecord*    methods = (csrt_MethodRecord*)(mem + off_methods);
    csrt_ParameterRecord* params  = (csrt_ParameterRecord*)(mem + off_params);
    csrt_PropertyRecord*  props   = (csrt_PropertyRecord*)(mem + off_props);
    csrt_FieldRecord*     fields  = (csrt_FieldRecord*)(mem + off_fields);
    csrt_EventRecord*     events  = (csrt_EventRecord*)(mem + off_events);
    csrt_AttributeRecord* attrs   = (csrt_AttributeRecord*)(mem + off_attrs);
    char*                 names   = (char*)(mem + off_names);
    if (names_bytes) memcpy(names, raw_names, names_bytes);

    const void* const* ptrs = comp->ptrs;
    uint32_t pc = comp->ptr_count;
    refl_decode_attrs_params_methods(ptrs, pc, names, names_bytes,
        raw_attrs, attr_count, attrs, raw_params, param_count, params, raw_methods, method_count, methods);

    size_t s_prop = (size_t)prop_count * 4u;
    for (uint32_t i = 0; i < prop_count; i++) {
        size_t o = (size_t)i * 4u;
        props[i].name            = refl_str(names, names_bytes, ti_read_le32(raw_props + 0u * s_prop + o));
        props[i].type            = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_props + 1u * s_prop + o));
        props[i].getter          = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_props + 2u * s_prop + o));
        props[i].setter          = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_props + 3u * s_prop + o));
        props[i].attribute_count = ti_read_le32(raw_props + 5u * s_prop + o);
        props[i].attributes      = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_props + 4u * s_prop + o), props[i].attribute_count & REFL_ATTR_COUNT_MASK);
        props[i].flags           = ti_read_le32(raw_props + 6u * s_prop + o);
    }

    size_t s_field = (size_t)field_count * 4u;
    for (uint32_t i = 0; i < field_count; i++) {
        size_t o = (size_t)i * 4u;
        fields[i].name             = refl_str(names, names_bytes, ti_read_le32(raw_fields + 0u * s_field + o));
        fields[i].declaring        = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_fields + 1u * s_field + o));
        fields[i].type             = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_fields + 2u * s_field + o));
        fields[i].get              = (void* (*)(void*))refl_ptr(ptrs, pc, ti_read_le32(raw_fields + 3u * s_field + o));
        fields[i].set              = (void (*)(void*, void*))refl_ptr(ptrs, pc, ti_read_le32(raw_fields + 4u * s_field + o));
        fields[i].attribute_count  = ti_read_le32(raw_fields + 6u * s_field + o);
        fields[i].attributes       = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_fields + 5u * s_field + o), fields[i].attribute_count & REFL_ATTR_COUNT_MASK);
        fields[i].field_attributes = ti_read_le32(raw_fields + 7u * s_field + o);
    }

    size_t s_event = (size_t)event_count * 4u;
    for (uint32_t i = 0; i < event_count; i++) {
        size_t o = (size_t)i * 4u;
        events[i].name             = refl_str(names, names_bytes, ti_read_le32(raw_events + 0u * s_event + o));
        events[i].declaring        = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_events + 1u * s_event + o));
        events[i].type             = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_events + 2u * s_event + o));
        events[i].add              = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_events + 3u * s_event + o));
        events[i].remove           = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_events + 4u * s_event + o));
        events[i].raise            = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_events + 5u * s_event + o));
        events[i].attribute_count  = ti_read_le32(raw_events + 7u * s_event + o);
        events[i].attributes       = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_events + 6u * s_event + o), events[i].attribute_count & REFL_ATTR_COUNT_MASK);
        events[i].flags            = ti_read_le32(raw_events + 8u * s_event + o);
        events[i].event_attributes = ti_read_le32(raw_events + 9u * s_event + o);
    }

    size_t s_entry = (size_t)entry_count * 4u;
    for (uint32_t i = 0; i < entry_count; i++) {
        size_t o = (size_t)i * 4u;
        entries[i].mt                        = (const csrt_MethodTable*)refl_ptr(ptrs, pc, ti_read_le32(raw_entries + 0u * s_entry + o));
        entries[i].constructor_count         = ti_read_le32(raw_entries + 5u * s_entry + o);
        entries[i].method_count              = ti_read_le32(raw_entries + 6u * s_entry + o);
        entries[i].attribute_count           = ti_read_le32(raw_entries + 7u * s_entry + o);
        entries[i].described                 = ti_read_le32(raw_entries + 8u * s_entry + o);
        entries[i].property_count            = ti_read_le32(raw_entries + 9u * s_entry + o);
        entries[i].field_count               = ti_read_le32(raw_entries + 10u * s_entry + o);
        entries[i].event_count               = ti_read_le32(raw_entries + 13u * s_entry + o);
        entries[i].inherited_attribute_count = ti_read_le32(raw_entries + 15u * s_entry + o);
        entries[i].inherited_known           = ti_read_le32(raw_entries + 16u * s_entry + o);
        entries[i].constructors              = REFL_SLICE_N(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_entries + 1u * s_entry + o), entries[i].constructor_count);
        entries[i].methods                   = REFL_SLICE_N(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_entries + 2u * s_entry + o), entries[i].method_count);
        entries[i].attributes                = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_entries + 3u * s_entry + o), entries[i].attribute_count & REFL_ATTR_COUNT_MASK);
        entries[i].properties                = REFL_SLICE_N(csrt_PropertyRecord, props, prop_count, ti_read_le32(raw_entries + 4u * s_entry + o), entries[i].property_count);
        entries[i].fields                    = REFL_SLICE_N(csrt_FieldRecord, fields, field_count, ti_read_le32(raw_entries + 11u * s_entry + o), entries[i].field_count);
        entries[i].events                    = REFL_SLICE_N(csrt_EventRecord, events, event_count, ti_read_le32(raw_entries + 12u * s_entry + o), entries[i].event_count);
        entries[i].inherited_attributes      = REFL_SLICE_N(csrt_AttributeRecord, attrs, attr_count, ti_read_le32(raw_entries + 14u * s_entry + o), entries[i].inherited_attribute_count);
    }

    type_os_free(raw, comp->raw_size);
    const csrt_ReflectionInfo* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_inflated_refl, &expected, entries, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(mem);
        return expected;
    }
    return entries;
}

CSRT_COLD static const csrt_DelegateMethodEntry* inflate_delegate_method_table(const csrt_DelegateMethodTable* table) {
    const csrt_DelegateMethodEntry* cached = __atomic_load_n(&s_inflated_del, __ATOMIC_ACQUIRE);
    if (cached) return cached;
    const csrt_CompressedReflection* comp;
    uint64_t expected_entries;
    uint8_t* raw = inflate_compressed_refl_blob(table->entries, table->count, 20u, "delegate method table", &comp, &expected_entries);
    uint32_t entry_count  = ti_read_le32(raw + 0u);
    uint32_t method_count = ti_read_le32(raw + 4u);
    uint32_t param_count  = ti_read_le32(raw + 8u);
    uint32_t attr_count   = ti_read_le32(raw + 12u);
    uint32_t names_bytes  = ti_read_le32(raw + 16u);
    uint64_t words = (uint64_t)entry_count * 2u
        + (uint64_t)method_count * 16u
        + (uint64_t)param_count * 6u
        + (uint64_t)attr_count * 3u;
    if ((uint64_t)entry_count != expected_entries
        || words > (SIZE_MAX - 20u) / 4u
        || 20u + words * 4u + (uint64_t)names_bytes != (uint64_t)comp->raw_size) {
        refl_table_corrupt(raw, comp->raw_size, "delegate method table");
    }
    const uint8_t* p = raw + 20u;
    const uint8_t* raw_entries = p; p += (size_t)entry_count * 2u * 4u;
    const uint8_t* raw_methods = p; p += (size_t)method_count * 16u * 4u;
    const uint8_t* raw_params  = p; p += (size_t)param_count * 6u * 4u;
    const uint8_t* raw_attrs   = p; p += (size_t)attr_count * 3u * 4u;
    const uint8_t* raw_names   = p;
    if (names_bytes && raw_names[names_bytes - 1u] != '\0') { type_os_free(raw, comp->raw_size); abort(); }

    size_t total = 0;
    size_t off_entries = total; if (!refl_add_size(&total, entry_count, sizeof(csrt_DelegateMethodEntry))) abort();
    size_t off_methods = total; if (!refl_add_size(&total, method_count, sizeof(csrt_MethodRecord))) abort();
    size_t off_params  = total; if (!refl_add_size(&total, param_count, sizeof(csrt_ParameterRecord))) abort();
    size_t off_attrs   = total; if (!refl_add_size(&total, attr_count, sizeof(csrt_AttributeRecord))) abort();
    size_t off_names   = total; if (!refl_add_size(&total, names_bytes, 1u)) abort();
    uint8_t* mem = calloc(1, total ? total : 1u);
    if (!mem) { type_os_free(raw, comp->raw_size); abort(); }

    csrt_DelegateMethodEntry* entries = (csrt_DelegateMethodEntry*)(mem + off_entries);
    csrt_MethodRecord*        methods = (csrt_MethodRecord*)(mem + off_methods);
    csrt_ParameterRecord*     params  = (csrt_ParameterRecord*)(mem + off_params);
    csrt_AttributeRecord*     attrs   = (csrt_AttributeRecord*)(mem + off_attrs);
    char*                     names   = (char*)(mem + off_names);
    if (names_bytes) memcpy(names, raw_names, names_bytes);

    refl_decode_attrs_params_methods(comp->ptrs, comp->ptr_count, names, names_bytes,
        raw_attrs, attr_count, attrs, raw_params, param_count, params, raw_methods, method_count, methods);

    size_t s_entry = (size_t)entry_count * 4u;
    for (uint32_t i = 0; i < entry_count; i++) {
        size_t o = (size_t)i * 4u;
        entries[i].fn     = refl_ptr(comp->ptrs, comp->ptr_count, ti_read_le32(raw_entries + 0u * s_entry + o));
        entries[i].method = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_entries + 1u * s_entry + o));
    }
    type_os_free(raw, comp->raw_size);
    const csrt_DelegateMethodEntry* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_inflated_del, &expected, entries, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(mem);
        return expected;
    }
    return entries;
}

CSRT_COLD static const csrt_VirtualDelegateMethodEntry* inflate_virtual_delegate_method_table(const csrt_VirtualDelegateMethodTable* table) {
    const csrt_VirtualDelegateMethodEntry* cached = __atomic_load_n(&s_inflated_vdel, __ATOMIC_ACQUIRE);
    if (cached) return cached;
    const csrt_CompressedReflection* comp;
    uint64_t expected_entries;
    uint8_t* raw = inflate_compressed_refl_blob(table->entries, table->count, 20u, "virtual delegate method table", &comp, &expected_entries);
    uint32_t entry_count  = ti_read_le32(raw + 0u);
    uint32_t method_count = ti_read_le32(raw + 4u);
    uint32_t param_count  = ti_read_le32(raw + 8u);
    uint32_t attr_count   = ti_read_le32(raw + 12u);
    uint32_t names_bytes  = ti_read_le32(raw + 16u);
    uint64_t words = (uint64_t)entry_count * 3u
        + (uint64_t)method_count * 16u
        + (uint64_t)param_count * 6u
        + (uint64_t)attr_count * 3u;
    if ((uint64_t)entry_count != expected_entries
        || words > (SIZE_MAX - 20u) / 4u
        || 20u + words * 4u + (uint64_t)names_bytes != (uint64_t)comp->raw_size) {
        refl_table_corrupt(raw, comp->raw_size, "virtual delegate method table");
    }
    const uint8_t* p = raw + 20u;
    const uint8_t* raw_entries = p; p += (size_t)entry_count * 3u * 4u;
    const uint8_t* raw_methods = p; p += (size_t)method_count * 16u * 4u;
    const uint8_t* raw_params  = p; p += (size_t)param_count * 6u * 4u;
    const uint8_t* raw_attrs   = p; p += (size_t)attr_count * 3u * 4u;
    const uint8_t* raw_names   = p;
    if (names_bytes && raw_names[names_bytes - 1u] != '\0') { type_os_free(raw, comp->raw_size); abort(); }

    size_t total = 0;
    size_t off_entries = total; if (!refl_add_size(&total, entry_count, sizeof(csrt_VirtualDelegateMethodEntry))) abort();
    size_t off_methods = total; if (!refl_add_size(&total, method_count, sizeof(csrt_MethodRecord))) abort();
    size_t off_params  = total; if (!refl_add_size(&total, param_count, sizeof(csrt_ParameterRecord))) abort();
    size_t off_attrs   = total; if (!refl_add_size(&total, attr_count, sizeof(csrt_AttributeRecord))) abort();
    size_t off_names   = total; if (!refl_add_size(&total, names_bytes, 1u)) abort();
    uint8_t* mem = calloc(1, total ? total : 1u);
    if (!mem) { type_os_free(raw, comp->raw_size); abort(); }

    csrt_VirtualDelegateMethodEntry* entries = (csrt_VirtualDelegateMethodEntry*)(mem + off_entries);
    csrt_MethodRecord*               methods = (csrt_MethodRecord*)(mem + off_methods);
    csrt_ParameterRecord*            params  = (csrt_ParameterRecord*)(mem + off_params);
    csrt_AttributeRecord*            attrs   = (csrt_AttributeRecord*)(mem + off_attrs);
    char*                            names   = (char*)(mem + off_names);
    if (names_bytes) memcpy(names, raw_names, names_bytes);

    refl_decode_attrs_params_methods(comp->ptrs, comp->ptr_count, names, names_bytes,
        raw_attrs, attr_count, attrs, raw_params, param_count, params, raw_methods, method_count, methods);

    size_t s_entry = (size_t)entry_count * 4u;
    for (uint32_t i = 0; i < entry_count; i++) {
        size_t o = (size_t)i * 4u;
        entries[i].target_mt = (const csrt_MethodTable*)refl_ptr(comp->ptrs, comp->ptr_count, ti_read_le32(raw_entries + 0u * s_entry + o));
        entries[i].fn        = refl_ptr(comp->ptrs, comp->ptr_count, ti_read_le32(raw_entries + 1u * s_entry + o));
        entries[i].method    = REFL_SLICE(csrt_MethodRecord, methods, method_count, ti_read_le32(raw_entries + 2u * s_entry + o));
    }
    type_os_free(raw, comp->raw_size);
    const csrt_VirtualDelegateMethodEntry* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_inflated_vdel, &expected, entries, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(mem);
        return expected;
    }
    return entries;
}

void csrt_reflection_enable_compression(void) {
    s_refl_inflater = inflate_reflection_table;
    s_del_inflater = inflate_delegate_method_table;
    s_vdel_inflater = inflate_virtual_delegate_method_table;
}

/// The member metadata of a type (NULL: none was generated).
const csrt_ReflectionInfo* csrt_reflection_info(TypeObject* t, const csrt_ReflectionTable* table) {
    if (!t) { csrt_throw_null_reference(); return NULL; }
    const csrt_ReflectionInfo* entries = table->entries;
    int64_t count = table->count;
    size_t n;
    if (count < 0) {
        entries = __atomic_load_n(&s_inflated_refl, __ATOMIC_ACQUIRE);
        if (__builtin_expect(!entries, 0)) {
            if (!s_refl_inflater) abort();
            entries = s_refl_inflater(table);
        }
        n = (size_t)((uint64_t)(-(count + 1)) + 1u);
    } else {
        n = (size_t)count;
    }
    build_index(&s_reflection_index, entries, n, sizeof(csrt_ReflectionInfo));
    return index_find(&s_reflection_index, t->target);
}

/// The method record of a delegate's function (NULL: not described).
const csrt_MethodRecord* csrt_reflection_delegate_method(const void* fn, const csrt_DelegateMethodTable* table) {
    if (!table || table->count == 0) return NULL;
    const csrt_DelegateMethodEntry* entries = table->entries;
    int64_t count = table->count;
    size_t n;
    if (count < 0) {
        entries = __atomic_load_n(&s_inflated_del, __ATOMIC_ACQUIRE);
        if (__builtin_expect(!entries, 0)) {
            if (!s_del_inflater) abort();
            entries = s_del_inflater(table);
        }
        n = (size_t)((uint64_t)(-(count + 1)) + 1u);
    } else {
        n = (size_t)count;
    }
    build_index(&s_delegate_index, entries, n, sizeof(csrt_DelegateMethodEntry));
    const csrt_DelegateMethodEntry* entry = index_find(&s_delegate_index, (const csrt_MethodTable*)fn);
    return entry ? entry->method : NULL;
}

typedef struct { const csrt_VirtualDelegateMethodEntry** slots; size_t mask; } VirtualDelegateIndex;
static VirtualDelegateIndex s_virtual_delegate_index;

static inline size_t vdel_hash(const csrt_MethodTable* mt, const void* fn) {
    uint64_t h = ((uint64_t)(uintptr_t)mt * 0x9E3779B97F4A7C15ull) ^ ((uint64_t)(uintptr_t)fn * 0xBF58476D1CE4E5B9ull);
    return (size_t)(h >> 32);
}

CSRT_ONCE_PER_TYPE static void build_virtual_delegate_index_slow(const csrt_VirtualDelegateMethodTable* table) {
    if (__atomic_load_n(&s_virtual_delegate_index.slots, __ATOMIC_ACQUIRE)) return;
    const csrt_VirtualDelegateMethodEntry* entries = table->entries;
    int64_t count = table->count;
    size_t n;
    if (count < 0) {
        entries = __atomic_load_n(&s_inflated_vdel, __ATOMIC_ACQUIRE);
        if (__builtin_expect(!entries, 0)) {
            if (!s_vdel_inflater) abort();
            entries = s_vdel_inflater(table);
        }
        n = (size_t)((uint64_t)(-(count + 1)) + 1u);
    } else {
        n = (size_t)count;
    }
    size_t size = 16;
    while (size < n * 2) size <<= 1;
    const csrt_VirtualDelegateMethodEntry** slots = calloc(size, sizeof *slots);
    if (!slots) { csrt_throw_out_of_memory(NULL); return; }
    for (size_t i = 0; i < n; i++) {
        const csrt_VirtualDelegateMethodEntry* entry = &entries[i];
        size_t h = vdel_hash(entry->target_mt, entry->fn) & (size - 1);
        while (slots[h]) h = (h + 1) & (size - 1);
        slots[h] = entry;
    }
    __atomic_store_n(&s_virtual_delegate_index.mask, size - 1, __ATOMIC_RELAXED);
    const csrt_VirtualDelegateMethodEntry** expected = NULL;
    if (!__atomic_compare_exchange_n(&s_virtual_delegate_index.slots, &expected, slots, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
        free(slots);
}

/// The method record of a virtual/interface delegate, keyed by (target->mt, fn) (NULL: not described).
const csrt_MethodRecord* csrt_reflection_virtual_delegate_method(const void* target, const void* fn, const csrt_VirtualDelegateMethodTable* table) {
    if (!target || !table || table->count == 0) return NULL;
    if (__builtin_expect(!__atomic_load_n(&s_virtual_delegate_index.slots, __ATOMIC_ACQUIRE), 0))
        build_virtual_delegate_index_slow(table);
    const csrt_VirtualDelegateMethodEntry* const* slots = __atomic_load_n(&s_virtual_delegate_index.slots, __ATOMIC_ACQUIRE);
    if (!slots) return NULL;
    const csrt_MethodTable* mt = ((const csrt_Object*)target)->mt;
    size_t mask = __atomic_load_n(&s_virtual_delegate_index.mask, __ATOMIC_RELAXED);
    for (size_t h = vdel_hash(mt, fn) & mask;; h = (h + 1) & mask) {
        const csrt_VirtualDelegateMethodEntry* entry = __atomic_load_n(&slots[h], __ATOMIC_ACQUIRE);
        if (!entry) return NULL;
        if (entry->target_mt == mt && entry->fn == fn) return entry->method;
    }
}

// ============================================================================================
// IDynamicInterfaceCastable (runtime interface cast & dispatch lookup)
// ============================================================================================

__attribute__((weak)) bool csrt_dic_is_implemented(void* obj, const csrt_MethodTable* itf, bool throw_if_not_implemented) {
    (void)obj;
    (void)itf;
    (void)throw_if_not_implemented;
    return false;
}

__attribute__((weak)) const csrt_MethodTable* csrt_dic_get_impl(void* obj, const csrt_MethodTable* itf) {
    (void)obj;
    (void)itf;
    return NULL;
}

bool csrt_dynamic_is_implemented(void* obj, const csrt_MethodTable* interface_type, bool throw_if_not_implemented) {
    if (!obj || !interface_type) return false;
    if (!(((csrt_Object*)obj)->mt->flags & CSRT_MT_DYNAMIC_CASTABLE) || !(interface_type->flags & CSRT_MT_INTERFACE))
        return false;
    return csrt_dic_is_implemented(obj, interface_type, throw_if_not_implemented);
}

void* const* csrt_dynamic_interface_slots(void* obj, const csrt_MethodTable* interface_type) {
    const csrt_MethodTable* objmt = ((csrt_Object*)obj)->mt;
    const csrt_MethodTable* impl_mt = csrt_dic_get_impl(obj, interface_type);
#if defined(__wasm__) && !defined(CSRT_WASM_EXNREF)
    extern void* csrt_pending_exception;
    if (csrt_pending_exception) return NULL;
#endif
    if (!impl_mt) {
        csrt_throw_invalid_cast_from(objmt, interface_type);
        return NULL;
    }
    if ((impl_mt->flags & (CSRT_MT_INTERFACE | CSRT_MT_DYNAMIC_CASTABLE)) != (CSRT_MT_INTERFACE | CSRT_MT_DYNAMIC_CASTABLE)) {
        char message[768];
        if (!(impl_mt->flags & CSRT_MT_INTERFACE))
            snprintf(message, sizeof message, "Type '%s' returned by IDynamicInterfaceCastable is not an interface.", csrt_mt_name(impl_mt));
        else
            snprintf(message, sizeof message, "Type '%s' returned by IDynamicInterfaceCastable does not have DynamicInterfaceCastableImplementationAttribute.", csrt_mt_name(impl_mt));
        throw_utf8(&mt_invalid_operation, message);
        return NULL;
    }
    for (uint32_t i = 0; i < impl_mt->interface_count; i++)
        if (impl_mt->interfaces[i].interface_type == interface_type) return impl_mt->interfaces[i].slots;
    void* const* slots = csrt_variant_interface_slots(impl_mt, interface_type);
    if (slots) return slots;
    csrt_throw_invalid_cast_from(objmt, interface_type);
    return NULL;
}
