// csrt bclmisc: System.Array helpers, System.Convert, Environment extras, StringBuilder
// Insert/Remove/Replace, more string.Split overloads. Element kinds (sorting/searching) are
// assigned by the compiler (BclValueTypes.ElementKind):
//   1 sbyte 2 short 3 int 4 long 5 byte/bool 6 ushort/char 7 uint 8 ulong 9 float 10 double
//   11 string (ordinal) 12 reference (virtual Equals) 0 other value type (bytewise)
#define _DEFAULT_SOURCE
#include "csrt.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#ifdef _WIN32
#include "csrt_pthread.h"
#endif

static const csrt_MethodTable mt_argument = { NULL, "System.ArgumentException", 0, 0 };
static const csrt_MethodTable mt_argument_null = { NULL, "System.ArgumentNullException", 0, 0 };
static const csrt_MethodTable mt_range = { NULL, "System.ArgumentOutOfRangeException", 0, 0 };
static const csrt_MethodTable mt_format = { NULL, "System.FormatException", 0, 0 };
static const csrt_MethodTable mt_index = { NULL, "System.IndexOutOfRangeException", 0, 0 };
static const csrt_MethodTable mt_rank = { NULL, "System.RankException", 0, 0 };

static csrt_String* ascii(const char* text) {
    int32_t n = (int32_t)strlen(text);
    csrt_String* s = csrt_string_alloc_zeroed((int64_t)n);
    s->length = n;
    for (int32_t i = 0; i < n; i++) s->chars[i] = (uint8_t)text[i];
    return s;
}

static void need_array(csrt_Array* a, const char* param) {
    if (!a) {
        char msg[96];
        snprintf(msg, sizeof msg, "Value cannot be null. (Parameter '%s')", param);
        csrt_throw(&mt_argument_null, ascii(msg));
    }
}

// ---------------------------------------------------------------------------------------------
// System.Array
// ---------------------------------------------------------------------------------------------
static bool range_check(csrt_Array* a, int64_t index, int64_t* length) {
    if (index < 0) {
        csrt_throw(&mt_range, ascii("Non-negative number required. (Parameter 'index')"));
        return false;
    }
    if (*length == INT64_MIN) {
        if (index > a->length) {
            csrt_throw(&mt_argument, ascii("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection."));
            return false;
        }
        *length = a->length - index;
        return true;
    }
    if (*length < 0) {
        csrt_throw(&mt_range, ascii("Non-negative number required. (Parameter 'length')"));
        return false;
    }
    if ((uint64_t)index > (uint64_t)a->length || (uint64_t)*length > (uint64_t)(a->length - index)) {
        csrt_throw(&mt_argument, ascii("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection."));
        return false;
    }
    return true;
}

static void check_1d_array(csrt_Array* a) {
    need_array(a, "array");
    if (a && (a->mt->flags & CSRT_MT_MDARRAY))
        csrt_throw(&mt_rank, ascii("Only single dimension arrays are supported here."));
}

void csrt_array_reverse(csrt_Array* a, int64_t index, int64_t length, int64_t elem) {
    check_1d_array(a);
    if (!a || (a->mt->flags & CSRT_MT_MDARRAY)) return;
    if (!range_check(a, index, &length)) return;
    uint8_t tmp[64];
    uint8_t* base = a->data + index * elem;
    size_t bytes = (size_t)(length * elem);
    bool has_refs = !(a->mt->flags & CSRT_MT_NO_REFERENCES);
    // Multi-card old arrays may move young references from dirty cards into clean cards; dirty
    // before the reverse under --gc-nursery and log after under --gc-concurrent.
    if (has_refs) CSRT_DIRTY_BEFORE(base, bytes);
    for (int64_t i = 0, j = length - 1; i < j; i++, j--) {
        uint8_t* x = base + i * elem;
        uint8_t* y = base + j * elem;
        for (int64_t off = 0; off < elem; off += (int64_t)sizeof tmp) {
            size_t n = (size_t)(elem - off < (int64_t)sizeof tmp ? elem - off : (int64_t)sizeof tmp);
            memcpy(tmp, x + off, n); memcpy(x + off, y + off, n); memcpy(y + off, tmp, n);
        }
    }
    if (has_refs) CSRT_DIRTY_AFTER(base, bytes);
}

/// Array.Reverse(Array, index, length) on an array whose element type is known only at run time (ICollection.CopyTo(Array, int) of a
/// framework collection): the element size is in the array type's method table.
void csrt_array_reverse_untyped(csrt_Array* a, int64_t index, int64_t length) {
    check_1d_array(a);
    if (!a || (a->mt->flags & CSRT_MT_MDARRAY)) return;
    csrt_array_reverse(a, index, length, (int64_t)a->mt->reserved);
}

/// Array.Clear(array, index, length) on a T[] of `elem`-byte elements: every argument as given, no sentinel (an
/// explicit Array.Clear(a, 0, -1) throws like .NET's, rather than clearing the whole array).
void csrt_array_clear_range(csrt_Array* a, int64_t index, int64_t length, int64_t elem) {
    need_array(a, "array");
    if (!a) return;
    // .NET: IndexOutOfRangeException, not an ArgumentException.
    if (index < 0 || length < 0 || length > a->length - index) {
        csrt_throw(&mt_index, ascii("Index was outside the bounds of the array."));
        return;
    }
    memset(a->data + index * elem, 0, (size_t)(length * elem));
}

/// The whole T[] (Array.Clear(array), the corelib's ClearTaggedArray): (index 0, length -1) stands for it. Only
/// whole-array callers use this entry; Array.Clear(array, index, length) goes to csrt_array_clear_range.
void csrt_array_clear(csrt_Array* a, int64_t index, int64_t length, int64_t elem) {
    if (a && index == 0 && length == -1) length = a->length;
    csrt_array_clear_range(a, index, length, elem);
}

void csrt_array_clear_untyped(csrt_Array* a, int64_t index, int64_t length) {
    need_array(a, "array");
    if (!a) return;
    int64_t elem;
    uint8_t* data;
    if (a->mt->flags & CSRT_MT_MDARRAY) {
        elem = (int64_t)a->mt->instance_size;
        data = (uint8_t*)a + CSRT_MDARRAY_HEADER(a->mt);
    } else {
        elem = (int64_t)a->mt->reserved;
        data = a->data;
    }
    if (length == INT64_MIN) length = a->length;
    if (index < 0 || length < 0 || length > a->length - index) {
        csrt_throw(&mt_index, ascii("Index was outside the bounds of the array."));
        return;
    }
    if (length > 0 && elem > 0) memset(data + index * elem, 0, (size_t)(length * elem));
}

void csrt_array_copy(csrt_Array* src, int64_t si, csrt_Array* dst, int64_t di, int64_t length, int64_t elem) {
    need_array(src, "sourceArray");
    if (!src) return;
    need_array(dst, "destinationArray");
    if (!dst) return;
    if (length < 0) { csrt_throw(&mt_range, ascii("Non-negative number required. (Parameter 'length')")); return; }
    // .NET checks the source window first, then the destination (and blames the right array).
    if (si < 0) { csrt_throw(&mt_range, ascii("Number was less than the array's lower bound in the first dimension. (Parameter 'sourceIndex')")); return; }
    if (di < 0) { csrt_throw(&mt_range, ascii("Number was less than the array's lower bound in the first dimension. (Parameter 'destinationIndex')")); return; }
    if (si > src->length - length) {
        csrt_throw(&mt_argument, ascii("Source array was not long enough. Check the source index, length, and the array's lower bounds. (Parameter 'sourceArray')"));
        return;
    }
    if (di > dst->length - length) {
        csrt_throw(&mt_argument, ascii("Destination array was not long enough. Check the destination index, length, and the array's lower bounds. (Parameter 'destinationArray')"));
        return;
    }
    void* dest = dst->data + di * elem;
    size_t bytes = (size_t)(length * elem);
    bool has_refs = !(dst->mt->flags & CSRT_MT_NO_REFERENCES);
    // Any element size: structs that hold references (KeyValuePair<string, T>[]) are copied here too.
    // Nursery dirties before the copy so a suspend cannot hide old→young edges; concurrent marking
    // logs after the copy so the marker scans the newly written references rather than old bytes.
    if (has_refs) CSRT_DIRTY_BEFORE(dest, bytes);
    memmove(dest, src->data + si * elem, bytes);
    if (has_refs) CSRT_DIRTY_AFTER(dest, bytes);
}

void csrt_array_fill(csrt_Array* a, const void* value, int64_t elem) {
    need_array(a, "array");
    if (!a) return;
    bool has_refs = !(a->mt->flags & CSRT_MT_NO_REFERENCES);
    size_t bytes = (size_t)(a->length * elem);
    if (has_refs) CSRT_DIRTY_BEFORE(a->data, bytes);
    for (int64_t i = 0; i < a->length; i++) memcpy(a->data + i * elem, value, (size_t)elem);
    if (has_refs) CSRT_DIRTY_AFTER(a->data, bytes);
}

csrt_Array* csrt_array_resize(csrt_Array* a, int64_t length, int64_t elem) {
    if (length < 0) { csrt_throw(&mt_range, ascii("Non-negative number required. (Parameter 'newSize')")); return NULL; }
    csrt_Array* r = csrt_new_array(elem, length);
    if (!r) return NULL;
    if (a) {
        size_t bytes = (size_t)((a->length < length ? a->length : length) * elem);
        if (bytes > 0) {
            bool has_refs = !(a->mt->flags & CSRT_MT_NO_REFERENCES);
            if (has_refs) CSRT_DIRTY_BEFORE(r->data, bytes);
            memcpy(r->data, a->data, bytes);
            if (has_refs) CSRT_DIRTY_AFTER(r->data, bytes);
        }
    }
    return r;
}

typedef bool (*EqualsFn)(void*, void*);

static bool element_equals(const uint8_t* p, const void* value, int64_t elem, int32_t kind) {
    switch (kind) {
        case 9: { float x, y; memcpy(&x, p, 4); memcpy(&y, value, 4); return x == y || (isnan(x) && isnan(y)); }
        case 10: { double x, y; memcpy(&x, p, 8); memcpy(&y, value, 8); return x == y || (isnan(x) && isnan(y)); }
        case 11: return csrt_string_equals(*(csrt_String**)p, *(csrt_String**)value);
        case 12: {
            void* x = *(void**)p;
            void* y = *(void**)value;
            if (!x) return y == NULL;
            const void* const* vtable = (const void* const*)(((csrt_Object*)x)->mt + 1);
            return ((EqualsFn)vtable[CSRT_SLOT_EQUALS])(x, y);
        }
        default: return memcmp(p, value, (size_t)elem) == 0;
    }
}

int64_t csrt_array_index_of(csrt_Array* a, const void* value, int64_t elem, int32_t kind) {
    need_array(a, "array");
    if (!a) return -1;
    for (int64_t i = 0; i < a->length; i++)
        if (element_equals(a->data + i * elem, value, elem, kind)) return i;
    return -1;
}

static int64_t elem_size(int32_t kind) {
    static const int64_t sizes[] = { 0, 1, 2, 4, 8, 1, 2, 4, 8, 4, 8, (int64_t)sizeof(csrt_String*) };
    if ((uint32_t)kind >= sizeof(sizes) / sizeof(sizes[0])) {
        csrt_throw(&mt_argument, ascii("Invalid array element kind."));
        return 0;
    }
    return sizes[kind];
}

#define CMP(T) static int cmp_##T(const void* a, const void* b) { T x = *(const T*)a, y = *(const T*)b; return (x > y) - (x < y); }
CMP(int8_t) CMP(int16_t) CMP(int32_t) CMP(int64_t) CMP(uint8_t) CMP(uint16_t) CMP(uint32_t) CMP(uint64_t)
// float/double: NaN sorts first (double.CompareTo)
static int cmp_float(const void* a, const void* b) {
    float x = *(const float*)a, y = *(const float*)b;
    if (isnan(x)) return isnan(y) ? 0 : -1;
    if (isnan(y)) return 1;
    return (x > y) - (x < y);
}
static int cmp_double(const void* a, const void* b) {
    double x = *(const double*)a, y = *(const double*)b;
    if (isnan(x)) return isnan(y) ? 0 : -1;
    if (isnan(y)) return 1;
    return (x > y) - (x < y);
}
int32_t csrt_string_compare_ordinal(csrt_String* a, csrt_String* b);
int32_t csrt_string_compare_culture(csrt_String* a, csrt_String* b, bool ignore_case);
static int cmp_string(const void* a, const void* b) {  // Comparer<string>.Default: culture-sensitive
    int32_t c = csrt_string_compare_culture(*(csrt_String* const*)a, *(csrt_String* const*)b, false);
    return (c > 0) - (c < 0);
}

typedef int (*CmpFn)(const void*, const void*);
static CmpFn comparer(int32_t kind) {
    static const CmpFn fns[] = { NULL, cmp_int8_t, cmp_int16_t, cmp_int32_t, cmp_int64_t, cmp_uint8_t, cmp_uint16_t,
                                 cmp_uint32_t, cmp_uint64_t, cmp_float, cmp_double, cmp_string };
    if ((uint32_t)kind >= sizeof(fns) / sizeof(fns[0])) {
        csrt_throw(&mt_argument, ascii("Invalid array element kind."));
        return NULL;
    }
    return fns[kind];
}

static int32_t kind_cmp(void* ctx, const void* a, const void* b);
void csrt_array_introsort(csrt_Array* a, int64_t index, int64_t length, int64_t elem,
                          int32_t (*cmp)(void*, const void*, const void*), void* ctx);

void csrt_array_sort(csrt_Array* a, int32_t kind) {
    need_array(a, "array");
    if (!a) return;
    int64_t size = elem_size(kind);
    if (!size) return;
    CmpFn cmp = comparer(kind);
    if (!cmp) return;
    csrt_array_introsort(a, 0, a->length, size, kind_cmp, (void*)cmp);
}

/// Array.BinarySearch: index, or the bitwise complement of the insertion point.
int32_t csrt_array_binary_search(csrt_Array* a, const void* value, int32_t kind) {
    need_array(a, "array");
    if (!a) return -1;
    CmpFn cmp = comparer(kind);
    if (!cmp) return -1;
    int64_t size = elem_size(kind);
    if (!size) return -1;
    int64_t lo = 0, hi = a->length - 1;
    while (lo <= hi) {
        int64_t mid = lo + ((hi - lo) >> 1);
        int c = cmp(a->data + mid * size, value);
        if (c == 0) return (int32_t)mid;
        if (c < 0) lo = mid + 1; else hi = mid - 1;
    }
    return (int32_t)~lo;
}

// ---------------------------------------------------------------------------------------------
// System.Convert / bool.Parse
// ---------------------------------------------------------------------------------------------
static bool equals_ignore_case(csrt_String* s, int32_t start, int32_t end, const char* word) {
    int32_t n = (int32_t)strlen(word);
    if (end - start != n) return false;
    for (int32_t i = 0; i < n; i++) {
        uint16_t c = s->chars[start + i];
        if (c >= 'A' && c <= 'Z') c = (uint16_t)(c + 32);
        if (c != (uint16_t)word[i]) return false;
    }
    return true;
}

bool csrt_bool_parse(csrt_String* s) {
    if (!s) {
        csrt_throw(&mt_argument_null, ascii("Value cannot be null. (Parameter 'value')"));
        return false;
    }
    int32_t a = 0, b = s->length;
    while (a < b && (csrt_char_is_whitespace(s->chars[a]) || s->chars[a] == 0)) a++;
    while (b > a && (csrt_char_is_whitespace(s->chars[b - 1]) || s->chars[b - 1] == 0)) b--;
    if (equals_ignore_case(s, a, b, "true")) return true;
    if (equals_ignore_case(s, a, b, "false")) return false;
    csrt_String* msg = csrt_string_concat(csrt_string_from_utf8("String '"), s);
    msg = csrt_string_concat(msg, csrt_string_from_utf8("' was not recognized as a valid Boolean."));
    csrt_throw(&mt_format, msg);
    return false;  // wasm32: throwing returns (CSRT_THROWS)
}

// ---------------------------------------------------------------------------------------------
// System.Environment
// ---------------------------------------------------------------------------------------------
int32_t csrt_processor_count(void);

int32_t csrt_environment_processor_count(void) {
#ifdef __wasi__
    return 1;  // single-threaded WASI preview 1, matching csrt_processor_count (threads.c)
#else
    return csrt_processor_count();  // threads.c: the process's CPU affinity, as .NET
#endif
}

/// Environment.GetCommandLineArgs(): [executable path, args...] (read from /proc/self/cmdline;
/// on macOS from the process's argv).
#if defined(_WIN32) || defined(__wasi__)
// csrt.c (Windows: from the UTF-16 command line; WASI: argv)
#elif defined(__APPLE__)
#include <crt_externs.h>
extern bool csrt_runtime_hosted;
csrt_Array* csrt_hosted_command_line_args(void);
csrt_Array* csrt_environment_command_line_args(void) {
    if (csrt_runtime_hosted) return csrt_hosted_command_line_args();  // NativeLib / --splitinit: not the host's command line
    int argc = *_NSGetArgc();
    char** argv = *_NSGetArgv();
    csrt_Array* arr = csrt_new_array(sizeof(void*), argc);
    if (!arr) return NULL;
    for (int i = 0; i < argc; i++) CSRT_STORE_REF(((csrt_String**)arr->data)[i], csrt_string_from_utf8(argv[i]));
    return arr;
}
#else
extern bool csrt_runtime_hosted;
csrt_Array* csrt_hosted_command_line_args(void);
csrt_Array* csrt_environment_command_line_args(void) {
    if (csrt_runtime_hosted) return csrt_hosted_command_line_args();  // NativeLib / --splitinit: not the host's command line
    FILE* f = fopen("/proc/self/cmdline", "rb");
    size_t cap = 4096, n = 0;
    char* buf = malloc(cap);
    if (!buf) {
        if (f) fclose(f);
        csrt_throw_out_of_memory(NULL);
        return NULL;
    }
    if (f) {
        for (;;) {
            if (n + 1 >= cap) {
                if (cap > SIZE_MAX / 2) {
                    fclose(f);
                    free(buf);
                    csrt_throw_out_of_memory(NULL);
                    return NULL;
                }
                size_t grown = cap * 2;
                char* p = realloc(buf, grown);
                if (!p) {
                    fclose(f);
                    free(buf);
                    csrt_throw_out_of_memory(NULL);
                    return NULL;
                }
                buf = p;
                cap = grown;
            }
            size_t got = fread(buf + n, 1, cap - n - 1, f);
            n += got;
            if (got == 0) break;
        }
        fclose(f);
    }
    buf[n] = 0;
    int64_t count = 0;
    for (size_t i = 0; i < n; i++) if (buf[i] == 0) count++;
    if (n && buf[n - 1] != 0) count++;
    csrt_Array* arr = csrt_new_array(sizeof(void*), count);
    if (!arr) { free(buf); return NULL; }
    csrt_String** items = (csrt_String**)arr->data;
    size_t start = 0;
    for (int64_t k = 0; k < count; k++) {
        size_t len = strlen(buf + start);
        CSRT_STORE_REF(items[k], csrt_string_from_utf8(buf + start));
        start += len + 1;
    }
    free(buf);
    return arr;
}
#endif

// ---------------------------------------------------------------------------------------------
// Culture-sensitive string comparison is C# (corelib Globalization/CultureStrings.cs, over the port of
// .NET's CompareInfo and ICU). Array.Sort of strings calls it through the corelib's RuntimeExport;
// this weak definition only satisfies the linker in programs that never sort strings.
// ---------------------------------------------------------------------------------------------
__attribute__((weak)) int32_t csrt_string_compare_culture(csrt_String* a, csrt_String* b, bool ignore_case) {
    (void)ignore_case;
    return csrt_string_compare_ordinal(a, b);
}

#ifdef __wasi__
// ---------------------------------------------------------------------------------------------
// WASI has no ICU (nothing loads dynamically), so programs run in invariant globalization mode. Instead
// of the ordinal comparisons of .NET's invariant mode, culture comparisons there approximate ICU's root
// collation for Latin text (CompareInfo.cs): three levels, base letter (case/accent-insensitive) <
// accent < case (lowercase first); ASCII order whitespace < punctuation < symbols < digits < letters;
// control characters are ignorable; other characters sort after Latin letters by code point.
// ---------------------------------------------------------------------------------------------
static const char k_ascii_order[] = "\t\n\v\f\r _-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$0123456789abcdefghijklmnopqrstuvwxyz";

typedef struct { uint32_t primary; uint8_t secondary, tertiary; } Collation;

static Collation collate(uint16_t c) {
    Collation k = { 0, 0, 0 };
    if (c < 0x20 && c != '\t' && c != '\n' && c != '\v' && c != '\f' && c != '\r') return k;  // ignorable
    if (c == 0x7F) return k;
    uint16_t base = c;
    uint8_t accent = 0;
    // Latin-1 letters: fold to base letter + accent level
    static const char latin1_base[] = "AAAAAAACEEEEIIIIDNOOOOO*OUUUUYTsaaaaaaaceeeeiiiidnooooo/ouuuuyty";
    if (c >= 0xC0 && c <= 0xFF && latin1_base[c - 0xC0] != '*' && latin1_base[c - 0xC0] != '/') {
        base = (uint8_t)latin1_base[c - 0xC0];
        accent = (uint8_t)(1 + (c & 0x1F));
        if (c == 0xDF) { base = 's'; accent = 30; }   // ß ~ ss
    }
    bool upper = base >= 'A' && base <= 'Z';
    uint16_t lower = upper ? (uint16_t)(base + 32) : base;
    if (lower < 128) {
        const char* p = strchr(k_ascii_order, (char)lower);
        if (p && lower != 0) {
            k.primary = (uint32_t)(p - k_ascii_order) + 1;
            k.secondary = accent;
            k.tertiary = upper ? 1 : 0;
            return k;
        }
    }
    k.primary = 0x1000u + c;
    return k;
}

static int compare_level(csrt_String* a, csrt_String* b, int level, bool ignore_case) {
    int32_t i = 0, j = 0;
    for (;;) {
        Collation x = { 0, 0, 0 }, y = { 0, 0, 0 };
        while (i < a->length && (x = collate(a->chars[i])).primary == 0) i++;
        while (j < b->length && (y = collate(b->chars[j])).primary == 0) j++;
        bool ea = i >= a->length, eb = j >= b->length;
        if (ea || eb) return ea && eb ? 0 : ea ? -1 : 1;
        uint32_t vx = level == 1 ? x.primary : level == 2 ? x.secondary : (ignore_case ? 0 : x.tertiary);
        uint32_t vy = level == 1 ? y.primary : level == 2 ? y.secondary : (ignore_case ? 0 : y.tertiary);
        if (vx != vy) return vx < vy ? -1 : 1;
        i++; j++;
    }
}

int32_t csrt_root_collation_compare(csrt_String* a, csrt_String* b, int32_t ignore_case) {
    if (a == b) return 0;
    if (!a) return -1;
    if (!b) return 1;
    for (int level = 1; level <= 3; level++) {
        int c = compare_level(a, b, level, ignore_case != 0);
        if (c) return c;
    }
    return 0;
}
#endif

// static object.Equals(a, b) lives in src/runtime/records.c (csrt_object_equals_static).


// ---------------------------------------------------------------------------------------------
// Array.Sort: a port of .NET's ArraySortHelper<T>.IntrospectiveSort, so results (including the
// order of elements that compare equal) match the CLR exactly. Works on elements of any size;
// cmp(ctx, a, b) receives element addresses.
// ---------------------------------------------------------------------------------------------
typedef int32_t (*CtxCmp)(void* ctx, const void* a, const void* b);
typedef struct {
    uint8_t* base;
    int64_t elem;
    CtxCmp cmp;
    void* ctx;
    uint8_t* tmp;
    uint8_t* tmp2;
    csrt_Array* scratch;  // GC-managed backing when elem > 64 (kept rooted on the caller's stack)
    bool has_refs;
} Sorter;

#define AT(s, i) ((s)->base + (int64_t)(i) * (s)->elem)

static inline void write_array_elem(Sorter* s, void* dst, const void* src) {
    // Multi-card old arrays may move young references from dirty cards into clean cards under
    // --gc-nursery (dirty before write), and in-place permutations under --gc-concurrent may move
    // an unmarked reference into an already-scanned region (log after write).
    if (s->has_refs) CSRT_DIRTY_BEFORE(dst, (size_t)s->elem);
    memmove(dst, src, (size_t)s->elem);
    if (s->has_refs) CSRT_DIRTY_AFTER(dst, (size_t)s->elem);
}
static inline void write_scratch_elem(Sorter* s, void* dst, const void* src) {
    if (s->scratch && s->has_refs) CSRT_DIRTY_BEFORE(dst, (size_t)s->elem);
    memcpy(dst, src, (size_t)s->elem);
    if (s->scratch && s->has_refs) CSRT_DIRTY_AFTER(dst, (size_t)s->elem);
}
static void sw_swap(Sorter* s, int64_t i, int64_t j) {
    if (i == j) return;
    write_scratch_elem(s, s->tmp, AT(s, i));
    write_array_elem(s, AT(s, i), AT(s, j));
    write_array_elem(s, AT(s, j), s->tmp);
}
static void swap_if_greater(Sorter* s, int64_t i, int64_t j) {
    if (s->cmp(s->ctx, AT(s, i), AT(s, j)) > 0) sw_swap(s, i, j);
}
static void insertion_sort(Sorter* s, int64_t lo, int64_t n) {
    for (int64_t i = 0; i < n - 1; i++) {
        write_scratch_elem(s, s->tmp2, AT(s, lo + i + 1));
        int64_t j = i;
        while (j >= 0 && s->cmp(s->ctx, s->tmp2, AT(s, lo + j)) < 0) {
            write_array_elem(s, AT(s, lo + j + 1), AT(s, lo + j));
            j--;
        }
        write_array_elem(s, AT(s, lo + j + 1), s->tmp2);
    }
}
static void down_heap(Sorter* s, int64_t lo, int64_t i, int64_t n) {
    write_scratch_elem(s, s->tmp2, AT(s, lo + i - 1));
    while (i <= n >> 1) {
        int64_t child = 2 * i;
        if (child < n && s->cmp(s->ctx, AT(s, lo + child - 1), AT(s, lo + child)) < 0) child++;
        if (!(s->cmp(s->ctx, s->tmp2, AT(s, lo + child - 1)) < 0)) break;
        write_array_elem(s, AT(s, lo + i - 1), AT(s, lo + child - 1));
        i = child;
    }
    write_array_elem(s, AT(s, lo + i - 1), s->tmp2);
}
static void heap_sort(Sorter* s, int64_t lo, int64_t n) {
    for (int64_t i = n >> 1; i >= 1; i--) down_heap(s, lo, i, n);
    for (int64_t i = n; i > 1; i--) { sw_swap(s, lo, lo + i - 1); down_heap(s, lo, 1, i - 1); }
}
static CSRT_THROWS void throw_bad_comparer(void) {
    csrt_throw(&mt_argument, ascii("Unable to sort because the IComparer.Compare() method returns inconsistent results. Either a value does not compare equal to itself, or one value repeatedly compared to another value yields different results."));
}
static int64_t pick_pivot_and_partition(Sorter* s, int64_t lo, int64_t n) {
    int64_t hi = n - 1, middle = hi >> 1;
    swap_if_greater(s, lo, lo + middle);
    swap_if_greater(s, lo, lo + hi);
    swap_if_greater(s, lo + middle, lo + hi);
    write_scratch_elem(s, s->tmp2, AT(s, lo + middle));
    sw_swap(s, lo + middle, lo + hi - 1);
    int64_t left = 0, right = hi - 1;
    while (left < right) {
        for (;;) {
            left++;
            if (left >= n) { throw_bad_comparer(); return -1; }
            if (!(s->cmp(s->ctx, AT(s, lo + left), s->tmp2) < 0)) break;
        }
        for (;;) {
            right--;
            if (right < 0) { throw_bad_comparer(); return -1; }
            if (!(s->cmp(s->ctx, s->tmp2, AT(s, lo + right)) < 0)) break;
        }
        if (left >= right) break;
        sw_swap(s, lo + left, lo + right);
    }
    if (left != hi - 1) sw_swap(s, lo + left, lo + hi - 1);
    return left;
}
static void intro_sort(Sorter* s, int64_t lo, int64_t n, int depth) {
    while (n > 1) {
        if (n <= 16) {
            if (n == 2) { swap_if_greater(s, lo, lo + 1); return; }
            if (n == 3) { swap_if_greater(s, lo, lo + 1); swap_if_greater(s, lo, lo + 2); swap_if_greater(s, lo + 1, lo + 2); return; }
            insertion_sort(s, lo, n);
            return;
        }
        if (depth == 0) { heap_sort(s, lo, n); return; }
        depth--;
        int64_t p = pick_pivot_and_partition(s, lo, n);
        if (p < 0) return;  // wasm32: throwing returns (CSRT_THROWS)
        intro_sort(s, lo + p + 1, n - (p + 1), depth);
        n = p;
    }
}

void csrt_array_introsort(csrt_Array* a, int64_t index, int64_t length, int64_t elem, CtxCmp cmp, void* ctx) {
    need_array(a, "array");
    if (!a) return;
    if (index == 0 && length == -1) length = a->length;
    if (index < 0) { csrt_throw(&mt_range, ascii("Non-negative number required. (Parameter 'index')")); return; }
    if (length < 0) { csrt_throw(&mt_range, ascii("Non-negative number required. (Parameter 'length')")); return; }
    if (a->length - index < length) {
        csrt_throw(&mt_argument, ascii("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection."));
        return;
    }
    if (length < 2 || elem <= 0) return;
    // Scratch slots must be GC-scanned: insertion_sort / down_heap move an element's sole
    // reference into tmp2 and overwrite its array slot before invoking the user comparer, which
    // may trigger GC or throw an exception (a GC-managed buffer also avoids leaks on unwind).
    uint64_t stack_buf[16];
    csrt_Array* scratch = NULL;
    uint8_t* tmp;
    uint8_t* tmp2;
    if (elem <= 64) {
        memset(stack_buf, 0, sizeof stack_buf);
        tmp = (uint8_t*)stack_buf;
        tmp2 = (uint8_t*)stack_buf + 64;
    } else {
        scratch = csrt_new_array(elem, 2);
        if (!scratch) return;  // wasm32: OOM throw returns (CSRT_THROWS)
        tmp = scratch->data;
        tmp2 = scratch->data + elem;
    }
    Sorter s = { a->data, elem, cmp, ctx, tmp, tmp2, scratch, !(a->mt->flags & CSRT_MT_NO_REFERENCES) };
    int depth = 2 * ((63 - __builtin_clzll((uint64_t)length)) + 1);
    intro_sort(&s, index, length, depth);
}

static int32_t kind_cmp(void* ctx, const void* a, const void* b) { return ((CmpFn)ctx)(a, b); }

// x86 CPU identification: X86Base.CpuId, and the instruction sets NativeAOT's default x64 target tests at run time rather than
// assuming (its g_cpuFeatures bits): AES with PCLMULQDQ (one bit, as minipal's cpufeatures.c sets it), GFNI and SERIALIZE, plus
// OSXSAVE/XCR0-gated AVX/AVX2/FMA/AVX-512 and BMI1/BMI2/LZCNT bits used by runtime-dispatched kernels (span.c).
#if defined(__x86_64__) || defined(_M_X64)
#include <cpuid.h>

void csrt_x86_cpuid(int32_t leaf, int32_t subleaf, int32_t* out) {
    unsigned a, b, c, d;
    __cpuid_count((unsigned)leaf, (unsigned)subleaf, a, b, c, d);
    out[0] = (int32_t)a; out[1] = (int32_t)b; out[2] = (int32_t)c; out[3] = (int32_t)d;
}

static uint64_t read_xcr0(void) {
    uint32_t eax, edx;
    // Encode xgetbv directly so this builds without -mxsave (including MinGW targets).
    __asm__ __volatile__(".byte 0x0f, 0x01, 0xd0" : "=a"(eax), "=d"(edx) : "c"(0));
    return ((uint64_t)edx << 32) | eax;
}

// Bits defined in csrt.h (CSRT_X86_ISA_*); bit 31 marks the cached answer.
int32_t csrt_x86_isa_cache;

int32_t csrt_x86_isa(void) {
    int32_t isa = __atomic_load_n(&csrt_x86_isa_cache, __ATOMIC_ACQUIRE);
    if (isa) return isa;
    unsigned a, b, c, d, max, ext_max;
    __cpuid(0, max, b, c, d);
    isa = (int32_t)0x80000000u;
    __cpuid(1, a, b, c, d);
    unsigned l1c = c;
    if (l1c & (1u << 9)) isa |= CSRT_X86_ISA_SSSE3;
    if ((l1c & (1u << 25)) && (l1c & (1u << 1))) isa |= CSRT_X86_ISA_AES_PCLMUL;
    bool osxsave = (l1c & (1u << 27)) != 0;
    uint64_t xcr0 = osxsave ? read_xcr0() : 0;
    bool os_ymm = (xcr0 & 0x6u) == 0x6u;
    bool os_zmm = (xcr0 & 0xE6u) == 0xE6u;
    bool has_avx = os_ymm && (l1c & (1u << 28)) != 0;
    bool has_fma = os_ymm && (l1c & (1u << 12)) != 0;
    bool has_f16c = os_ymm && (l1c & (1u << 29)) != 0;
    if (has_avx) isa |= CSRT_X86_ISA_AVX;
    if (has_fma) isa |= CSRT_X86_ISA_FMA;
    if (max >= 7) {
        __cpuid_count(7, 0, a, b, c, d);
        if (c & (1u << 8)) isa |= CSRT_X86_ISA_GFNI;
        if (d & (1u << 14)) isa |= CSRT_X86_ISA_SERIALIZE;
        if (b & (1u << 3)) isa |= CSRT_X86_ISA_BMI1;
        if (b & (1u << 8)) isa |= CSRT_X86_ISA_BMI2;
        bool has_avx2 = has_avx && (b & (1u << 5)) != 0;
        if (has_avx2) isa |= CSRT_X86_ISA_AVX2;
        // AVX-512 baseline matches x86-64-v4: F(16), DQ(17), CD(28), BW(30), VL(31) plus AVX2/FMA/F16C and OS ZMM state.
        const unsigned avx512_base = (1u << 16) | (1u << 17) | (1u << 28) | (1u << 30) | (1u << 31);
        if (os_zmm && has_avx2 && has_fma && has_f16c && (b & avx512_base) == avx512_base) {
            isa |= CSRT_X86_ISA_AVX512;
            if (c & (1u << 1)) isa |= CSRT_X86_ISA_AVX512_VBMI;
        }
    }
    __cpuid(0x80000000u, ext_max, b, c, d);
    if (ext_max >= 0x80000001u) {
        __cpuid(0x80000001u, a, b, c, d);
        if (c & (1u << 5)) isa |= CSRT_X86_ISA_LZCNT;
    }
    __atomic_store_n(&csrt_x86_isa_cache, isa, __ATOMIC_RELEASE);
    return isa;
}
#endif

// arm64: the instruction sets NativeAOT's default arm64 target tests at run time, with the bits and the queries of its own
// minipal_getcpufeatures (cpufeatures.c). AdvSimd is every arm64's; on macOS NativeAOT also fixes Crc32, Dp and Rdm at compile time.
// Bit 0: Aes, 1: Crc32, 2: Dp, 3: Rdm, 4: Sha1, 5: Sha256, 6: Sha3, 7: Sm4; bit 31 marks the cached answer.
#if defined(__aarch64__)
#if defined(__linux__)
#include <sys/auxv.h>
#elif defined(_WIN32)
#include <windows.h>
#elif defined(__APPLE__)
int sysctlbyname(const char* name, void* old, size_t* old_size, void* new_value, size_t new_size); // <sys/sysctl.h>, without its BSD types

static int sysctl_flag(const char* name) {
    int64_t value = 0;
    size_t size = sizeof value;
    return sysctlbyname(name, &value, &size, NULL, 0) == 0 && value != 0;
}
#endif

static int32_t s_arm64_isa;

int32_t csrt_arm64_isa(void) {
    int32_t isa = __atomic_load_n(&s_arm64_isa, __ATOMIC_ACQUIRE);
    if (isa) return isa;
    isa = (int32_t)0x80000000u;
#if defined(__linux__)
    unsigned long caps = getauxval(AT_HWCAP); // the bits of <asm/hwcap.h>, part of the kernel's ABI
    if (caps & (1ul << 3)) isa |= 1;          // HWCAP_AES
    if (caps & (1ul << 7)) isa |= 2;          // HWCAP_CRC32
    if (caps & (1ul << 20)) isa |= 4;         // HWCAP_ASIMDDP
    if (caps & (1ul << 12)) isa |= 8;         // HWCAP_ASIMDRDM
    if (caps & (1ul << 5)) isa |= 16;         // HWCAP_SHA1
    if (caps & (1ul << 6)) isa |= 32;         // HWCAP_SHA2
    if (caps & (1ul << 17)) isa |= 64;        // HWCAP_SHA3
    if (caps & (1ul << 19)) isa |= 128;       // HWCAP_SM4
#elif defined(_WIN32)
#ifndef PF_ARM_SHA3_INSTRUCTIONS_AVAILABLE
#define PF_ARM_SHA3_INSTRUCTIONS_AVAILABLE 64
#endif
    if (IsProcessorFeaturePresent(PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE)) isa |= 1 | 16 | 32;
    if (IsProcessorFeaturePresent(PF_ARM_V8_CRC32_INSTRUCTIONS_AVAILABLE)) isa |= 2;
    // Windows has no separate RDM flag. NativeAOT infers it from DotProd (Armv8.1 or later).
    if (IsProcessorFeaturePresent(PF_ARM_V82_DP_INSTRUCTIONS_AVAILABLE)) isa |= 4 | 8;
    if (IsProcessorFeaturePresent(PF_ARM_SHA3_INSTRUCTIONS_AVAILABLE)) isa |= 64;
#elif defined(__APPLE__)
    if (sysctl_flag("hw.optional.arm.FEAT_AES")) isa |= 1;
    if (sysctl_flag("hw.optional.armv8_crc32")) isa |= 2;
    if (sysctl_flag("hw.optional.arm.FEAT_DotProd")) isa |= 4;
    if (sysctl_flag("hw.optional.arm.FEAT_RDM")) isa |= 8;
    if (sysctl_flag("hw.optional.arm.FEAT_SHA1")) isa |= 16;
    if (sysctl_flag("hw.optional.arm.FEAT_SHA256")) isa |= 32;
    if (sysctl_flag("hw.optional.arm.FEAT_SHA3")) isa |= 64;
    if (sysctl_flag("hw.optional.arm.FEAT_SM4")) isa |= 128;
#endif
    __atomic_store_n(&s_arm64_isa, isa, __ATOMIC_RELEASE);
    return isa;
}
#endif
