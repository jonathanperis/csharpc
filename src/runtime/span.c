// csrt spans: helpers behind Span<T> / ReadOnlySpan<T> / MemoryExtensions (FunctionCodeGen.Spans.cs).
// Spans are { T* ref, int32 length } aggregates in compiled code; here they arrive as (ptr, len).
// Element equality is bitwise over the element's storage size (what IEquatable<T> gives for
// integral primitives and chars; doubles compare bitwise, so NaN finds NaN as in .NET).
#include "csrt.h"

#include <stdlib.h>
#include <string.h>

/// new string(ReadOnlySpan<char>) and Span<char>.ToString(): string.Empty for no characters, as .NET's (#492).
csrt_String* csrt_string_from_chars(const uint16_t* chars, int32_t length) {
    if (length == 0) return csrt_string_empty_object();
    csrt_String* s = csrt_string_alloc_checked((int64_t)length);
    if (!s) return NULL;
    memcpy(s->chars, chars, 2 * (size_t)length);
    return s;
}

csrt_Array* csrt_span_to_array(const void* data, int32_t length, int64_t element_size) {
    csrt_Array* a = csrt_new_array(element_size, length);
    if (!a) return NULL;  // wasm32: OOM throw returns (CSRT_THROWS)
    if (length > 0 && element_size > 0) {
        size_t bytes = (size_t)element_size * (size_t)length;
        CSRT_DIRTY_BEFORE(a->data, bytes);
        memcpy(a->data, data, bytes);
        CSRT_DIRTY_AFTER(a->data, bytes);
    }
    return a;
}

__attribute__((noinline)) csrt_Array* csrt_span_to_array_primitive(const void* data, int32_t length, int64_t element_size) {
    csrt_Array* a = csrt_new_array_primitive_noclear(element_size, length);
    if (!a) return NULL;
    if (length) memcpy(a->data, data, (size_t)(element_size * length));
    return a;
}

// Searches over bytes and chars, 16 bytes at a time with portable vector extensions (SSE2 / NEON /
// wasm simd128 when enabled, scalar code otherwise): Kestrel's HTTP parser looks for CR, LF, ':' and
// friends in every header with MemoryExtensions.IndexOf/IndexOfAny. `except` finds the first element
// that is none of the values. Values a, b, c may repeat (IndexOfAny with two values passes b twice).
//
// Most searches are over a few dozen bytes, so there is no scalar head or tail: every load is an
// aligned 16-byte block, the first and last ones masked to the span. An aligned block never crosses a
// page boundary, so reading the bytes around the span can't fault (as libc's memchr does); the
// sanitizers are told so.
typedef uint8_t u8x16 __attribute__((vector_size(16), aligned(16)));
typedef uint16_t u16x8 __attribute__((vector_size(16), aligned(16)));
typedef bool b16 __attribute__((ext_vector_type(16)));
typedef bool b8 __attribute__((ext_vector_type(8)));

// Each block's hits as a bit mask, (1 << LANE_BITS_LOG2) bits per lane. NEON has no movemask: there the lane mask is narrowed
// to 64 bits (xtn, or shrn #4 for bytes: a nibble per lane), where LLVM's lowering of the i1-vector bitcast weights the lanes
// and adds them across the vector (addv), a long-latency step on every block (Guid parsing 1.23x NativeAOT on Neoverse-N2).
#if defined(__aarch64__)
typedef uint8_t u8x8 __attribute__((vector_size(8)));
static inline uint64_t hit_bits_u8(u8x16 hit) {
    u8x8 narrow = __builtin_convertvector((u16x8)hit >> 4, u8x8);
    return __builtin_bit_cast(uint64_t, narrow);
}
static inline uint64_t hit_bits_u16(u16x8 hit) {
    return __builtin_bit_cast(uint64_t, __builtin_convertvector(hit, u8x8));
}
#define LANE_BITS_LOG2_U8 2
#define LANE_BITS_LOG2_U16 3
#else
static inline uint64_t hit_bits_u8(u8x16 hit) { return __builtin_bit_cast(uint16_t, __builtin_convertvector(hit, b16)); }
static inline uint64_t hit_bits_u16(u16x8 hit) { return __builtin_bit_cast(uint8_t, __builtin_convertvector(hit, b8)); }
#define LANE_BITS_LOG2_U8 0
#define LANE_BITS_LOG2_U16 0
#endif

#if defined(__has_feature)
#if __has_feature(address_sanitizer)
#define CSRT_NO_ASAN __attribute__((no_sanitize("address")))
#endif
#endif
#ifndef CSRT_NO_ASAN
#define CSRT_NO_ASAN
#endif

#if defined(__x86_64__)
typedef uint8_t u8x32 __attribute__((vector_size(32), aligned(32)));
typedef uint16_t u16x16 __attribute__((vector_size(32), aligned(32)));
typedef uint32_t u32x8u __attribute__((vector_size(32)));
typedef uint64_t u64x4u __attribute__((vector_size(32)));
typedef uint8_t u8x64 __attribute__((vector_size(64), aligned(64)));
typedef uint16_t u16x32 __attribute__((vector_size(64), aligned(64)));
typedef uint32_t u32x16u __attribute__((vector_size(64)));
typedef uint64_t u64x8u __attribute__((vector_size(64)));
typedef bool b32 __attribute__((ext_vector_type(32)));
typedef bool b64 __attribute__((ext_vector_type(64)));

#define hit_bits_u8_32(hit) ((uint64_t)__builtin_bit_cast(uint32_t, __builtin_convertvector((hit), b32)))
#define hit_bits_u16_16(hit) ((uint64_t)__builtin_bit_cast(uint16_t, __builtin_convertvector((hit), b16)))
#define hit_bits_u8_64(hit) ((uint64_t)__builtin_bit_cast(uint64_t, __builtin_convertvector((hit), b64)))
#define hit_bits_u16_32(hit) ((uint64_t)__builtin_bit_cast(uint32_t, __builtin_convertvector((hit), b32)))

__attribute__((target("avx2"), noinline)) CSRT_NO_ASAN
static int32_t index_of_any_u8_avx2(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    const uint8_t* block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)31);
    uint32_t first = (uint32_t)(p - block);
    for (const uint8_t* end = p + length; block < end; block += 32) {
        u8x32 v = *(const u8x32*)block;
        u8x32 hit = (u8x32)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        uint64_t mask = (hit_bits_u8_32(hit) >> first) << first;
        first = 0;
        if (mask) {
            int64_t index = block - p + __builtin_ctzll(mask);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline)) CSRT_NO_ASAN
static int32_t index_of_any_u8_avx512(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    const uint8_t* block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)63);
    uint32_t first = (uint32_t)(p - block);
    for (const uint8_t* end = p + length; block < end; block += 64) {
        u8x64 v = *(const u8x64*)block;
        u8x64 hit = (u8x64)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        uint64_t mask = (hit_bits_u8_64(hit) >> first) << first;
        first = 0;
        if (mask) {
            int64_t index = block - p + __builtin_ctzll(mask);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx2"), noinline)) CSRT_NO_ASAN
static int32_t index_of_any_u16_avx2(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    const uint16_t* block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)31);
    uint32_t first = (uint32_t)(p - block);
    for (const uint16_t* end = p + length; block < end; block += 16) {
        u16x16 v = *(const u16x16*)block;
        u16x16 hit = (u16x16)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        uint64_t mask = (hit_bits_u16_16(hit) >> first) << first;
        first = 0;
        if (mask) {
            int64_t index = block - p + __builtin_ctzll(mask);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline)) CSRT_NO_ASAN
static int32_t index_of_any_u16_avx512(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    const uint16_t* block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)63);
    uint32_t first = (uint32_t)(p - block);
    for (const uint16_t* end = p + length; block < end; block += 32) {
        u16x32 v = *(const u16x32*)block;
        u16x32 hit = (u16x32)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        uint64_t mask = (hit_bits_u16_32(hit) >> first) << first;
        first = 0;
        if (mask) {
            int64_t index = block - p + __builtin_ctzll(mask);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx2"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_any_u8_avx2(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    const uint8_t* p_block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)31);
    const uint8_t* block = (const uint8_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)31);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u8x32 v = *(const u8x32*)block;
    u8x32 hit = (u8x32)((v == a) | (v == b) | (v == c));
    if (except) hit = ~hit;
    uint64_t mask = hit_bits_u8_32(hit) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 32;
        v = *(const u8x32*)block;
        hit = (u8x32)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        mask = hit_bits_u8_32(hit);
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_any_u8_avx512(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    const uint8_t* p_block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)63);
    const uint8_t* block = (const uint8_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)63);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u8x64 v = *(const u8x64*)block;
    u8x64 hit = (u8x64)((v == a) | (v == b) | (v == c));
    if (except) hit = ~hit;
    uint64_t mask = hit_bits_u8_64(hit) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 64;
        v = *(const u8x64*)block;
        hit = (u8x64)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        mask = hit_bits_u8_64(hit);
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx2"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_any_u16_avx2(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    const uint16_t* p_block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)31);
    const uint16_t* block = (const uint16_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)31);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u16x16 v = *(const u16x16*)block;
    u16x16 hit = (u16x16)((v == a) | (v == b) | (v == c));
    if (except) hit = ~hit;
    uint64_t mask = hit_bits_u16_16(hit) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 16;
        v = *(const u16x16*)block;
        hit = (u16x16)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        mask = hit_bits_u16_16(hit);
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_any_u16_avx512(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    const uint16_t* p_block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)63);
    const uint16_t* block = (const uint16_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)63);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u16x32 v = *(const u16x32*)block;
    u16x32 hit = (u16x32)((v == a) | (v == b) | (v == c));
    if (except) hit = ~hit;
    uint64_t mask = hit_bits_u16_32(hit) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 32;
        v = *(const u16x32*)block;
        hit = (u16x32)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        mask = hit_bits_u16_32(hit);
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx2"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_u8_avx2(const uint8_t* p, int32_t length, uint8_t val) {
    const uint8_t* p_block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)31);
    const uint8_t* block = (const uint8_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)31);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u8x32 v = *(const u8x32*)block;
    uint64_t mask = hit_bits_u8_32((u8x32)(v == val)) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 32;
        v = *(const u8x32*)block;
        mask = hit_bits_u8_32((u8x32)(v == val));
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_u8_avx512(const uint8_t* p, int32_t length, uint8_t val) {
    const uint8_t* p_block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)63);
    const uint8_t* block = (const uint8_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)63);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u8x64 v = *(const u8x64*)block;
    uint64_t mask = hit_bits_u8_64((u8x64)(v == val)) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while ((size_t)(block - p_block) >= 128) {
        block -= 128;
        u8x64 h1 = (u8x64)(*(const u8x64*)(block + 64) == val);
        u8x64 h0 = (u8x64)(*(const u8x64*)block == val);
        if (hit_bits_u8_64(h1 | h0)) {
            uint64_t m = hit_bits_u8_64(h1);
            if (m) return (int32_t)((block + 64) - p + (63 - __builtin_clzll(m)));
            m = hit_bits_u8_64(h0);
            int64_t index = block - p + (63 - __builtin_clzll(m));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    while (block != p_block) {
        block -= 64;
        v = *(const u8x64*)block;
        mask = hit_bits_u8_64((u8x64)(v == val));
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx2"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_u16_avx2(const uint16_t* p, int32_t length, uint16_t val) {
    const uint16_t* p_block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)31);
    const uint16_t* block = (const uint16_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)31);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u16x16 v = *(const u16x16*)block;
    uint64_t mask = hit_bits_u16_16((u16x16)(v == val)) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 16;
        v = *(const u16x16*)block;
        mask = hit_bits_u16_16((u16x16)(v == val));
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline)) CSRT_NO_ASAN
static int32_t last_index_of_u16_avx512(const uint16_t* p, int32_t length, uint16_t val) {
    const uint16_t* p_block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)63);
    const uint16_t* block = (const uint16_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)63);
    uint64_t hi_mask = ~0ULL >> (64 - (uint32_t)((p + length) - block));
    u16x32 v = *(const u16x32*)block;
    uint64_t mask = hit_bits_u16_32((u16x32)(v == val)) & hi_mask;
    if (mask) {
        int64_t index = block - p + (63 - __builtin_clzll(mask));
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 32;
        v = *(const u16x32*)block;
        mask = hit_bits_u16_32((u16x32)(v == val));
        if (mask) {
            int64_t index = block - p + (63 - __builtin_clzll(mask));
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
}

__attribute__((target("avx2"), noinline))
static int32_t index_of_u32_avx2(const uint8_t* p, int32_t length, uint32_t v) {
    int32_t i = 0;
    for (; i <= length - 16; i += 16) {
        u32x8u x, y;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        memcpy(&y, p + 4 * (size_t)i + 32, sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
    for (; i < length; i++) {
        uint32_t x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t index_of_u32_avx512(const uint8_t* p, int32_t length, uint32_t v) {
    int32_t i = 0;
    for (; i <= length - 16; i += 16) {
        u32x16u x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (__builtin_reduce_or(x == v)) break;
    }
    for (; i < length; i++) {
        uint32_t x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx2"), noinline))
static int32_t index_of_u64_avx2(const uint8_t* p, int32_t length, uint64_t v) {
    int32_t i = 0;
    for (; i <= length - 8; i += 8) {
        u64x4u x, y;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        memcpy(&y, p + 8 * (size_t)i + 32, sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
    for (; i < length; i++) {
        uint64_t x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t index_of_u64_avx512(const uint8_t* p, int32_t length, uint64_t v) {
    int32_t i = 0;
    for (; i <= length - 8; i += 8) {
        u64x8u x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (__builtin_reduce_or(x == v)) break;
    }
    for (; i < length; i++) {
        uint64_t x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx2"), noinline))
static int32_t last_index_of_u32_avx2(const uint8_t* p, int32_t length, uint32_t v) {
    int32_t i = length;
    for (; i >= 16; i -= 16) {
        u32x8u x, y;
        memcpy(&x, p + 4 * (size_t)(i - 16), sizeof x);
        memcpy(&y, p + 4 * (size_t)(i - 8), sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
    for (i--; i >= 0; i--) {
        uint32_t x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t last_index_of_u32_avx512(const uint8_t* p, int32_t length, uint32_t v) {
    int32_t i = length;
    for (; i >= 16; i -= 16) {
        u32x16u x;
        memcpy(&x, p + 4 * (size_t)(i - 16), sizeof x);
        if (__builtin_reduce_or(x == v)) break;
    }
    for (i--; i >= 0; i--) {
        uint32_t x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx2"), noinline))
static int32_t last_index_of_u64_avx2(const uint8_t* p, int32_t length, uint64_t v) {
    int32_t i = length;
    for (; i >= 8; i -= 8) {
        u64x4u x, y;
        memcpy(&x, p + 8 * (size_t)(i - 8), sizeof x);
        memcpy(&y, p + 8 * (size_t)(i - 4), sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
    for (i--; i >= 0; i--) {
        uint64_t x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t last_index_of_u64_avx512(const uint8_t* p, int32_t length, uint64_t v) {
    int32_t i = length;
    for (; i >= 8; i -= 8) {
        u64x8u x;
        memcpy(&x, p + 8 * (size_t)(i - 8), sizeof x);
        if (__builtin_reduce_or(x == v)) break;
    }
    for (i--; i >= 0; i--) {
        uint64_t x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}
#endif

static inline CSRT_NO_ASAN int32_t index_of_any_u8_base(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    const uint8_t* block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)15);
    uint32_t first = (uint32_t)(p - block);  // lanes of the first block before the span
    for (const uint8_t* end = p + length; block < end; block += 16) {
        u8x16 v = *(const u8x16*)block;
        u8x16 hit = (u8x16)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        uint64_t mask = hit_bits_u8(hit) >> (first << LANE_BITS_LOG2_U8) << (first << LANE_BITS_LOG2_U8);
        first = 0;
        if (mask) {
            int64_t index = block - p + (__builtin_ctzll(mask) >> LANE_BITS_LOG2_U8);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline)) CSRT_NO_ASAN
static int32_t index_of_any_u8_wide(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return index_of_any_u8_avx512(p, length, a, b, c, except);
    if (isa & CSRT_X86_ISA_AVX2) return index_of_any_u8_avx2(p, length, a, b, c, except);
    return index_of_any_u8_base(p, length, a, b, c, except);
}
#endif

CSRT_NO_ASAN int32_t csrt_span_index_of_any_u8(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 127u, 0))
        return index_of_any_u8_wide(p, length, a, b, c, except);
#else
    if (length <= 0) return -1;
#endif
    return index_of_any_u8_base(p, length, a, b, c, except);
}

static inline CSRT_NO_ASAN int32_t index_of_any_u16_base(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    const uint16_t* block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)15);
    uint32_t first = (uint32_t)(p - block);
    for (const uint16_t* end = p + length; block < end; block += 8) {
        u16x8 v = *(const u16x8*)block;
        u16x8 hit = (u16x8)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        uint64_t mask = hit_bits_u16(hit) >> (first << LANE_BITS_LOG2_U16) << (first << LANE_BITS_LOG2_U16);
        first = 0;
        if (mask) {
            int64_t index = block - p + (__builtin_ctzll(mask) >> LANE_BITS_LOG2_U16);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline)) CSRT_NO_ASAN
static int32_t index_of_any_u16_wide(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    if (length <= 0) return -1;
    if ((uintptr_t)p & 1) {  // not char-aligned (a span over unaligned memory): plain loop
        for (int32_t i = 0; i < length; i++) {
            uint16_t x;
            memcpy(&x, (const uint8_t*)p + 2 * (size_t)i, 2);
            if ((x == a || x == b || x == c) != (except != 0)) return i;
        }
        return -1;
    }
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return index_of_any_u16_avx512(p, length, a, b, c, except);
    if (isa & CSRT_X86_ISA_AVX2) return index_of_any_u16_avx2(p, length, a, b, c, except);
    return index_of_any_u16_base(p, length, a, b, c, except);
}
#endif

CSRT_NO_ASAN int32_t csrt_span_index_of_any_u16(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
#if defined(__x86_64__)
    if (__builtin_expect((((uint32_t)length - 1u) >= 63u) | ((uintptr_t)p & 1u), 0))
        return index_of_any_u16_wide(p, length, a, b, c, except);
#else
    if (length <= 0) return -1;
    if ((uintptr_t)p & 1) {  // not char-aligned (a span over unaligned memory): plain loop
        for (int32_t i = 0; i < length; i++) {
            uint16_t x;
            memcpy(&x, (const uint8_t*)p + 2 * (size_t)i, 2);
            if ((x == a || x == b || x == c) != (except != 0)) return i;
        }
        return -1;
    }
#endif
    return index_of_any_u16_base(p, length, a, b, c, except);
}

static inline CSRT_NO_ASAN int32_t last_index_of_any_u8_base(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
#if defined(__wasm__) && !defined(__wasm_simd128__)
    for (int32_t i = length - 1; i >= 0; i--) {
        uint8_t x = p[i];
        if ((x == a || x == b || x == c) != (except != 0)) return i;
    }
    return -1;
#else
    const uint8_t* p_block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)15);
    const uint8_t* block = (const uint8_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)15);
    uint64_t hi_mask = ~0ULL >> (64 - ((uint32_t)((p + length) - block) << LANE_BITS_LOG2_U8));
    u8x16 v = *(const u8x16*)block;
    u8x16 hit = (u8x16)((v == a) | (v == b) | (v == c));
    if (except) hit = ~hit;
    uint64_t mask = hit_bits_u8(hit) & hi_mask;
    if (mask) {
        int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U8);
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 16;
        v = *(const u8x16*)block;
        hit = (u8x16)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        mask = hit_bits_u8(hit);
        if (mask) {
            int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U8);
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
#endif
}

#if defined(__x86_64__)
__attribute__((noinline)) CSRT_NO_ASAN
static int32_t last_index_of_any_u8_wide(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return last_index_of_any_u8_avx512(p, length, a, b, c, except);
    if (isa & CSRT_X86_ISA_AVX2) return last_index_of_any_u8_avx2(p, length, a, b, c, except);
    return last_index_of_any_u8_base(p, length, a, b, c, except);
}
#endif

CSRT_NO_ASAN int32_t csrt_span_last_index_of_any_u8(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except) {
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 127u, 0))
        return last_index_of_any_u8_wide(p, length, a, b, c, except);
#else
    if (length <= 0) return -1;
#endif
    return last_index_of_any_u8_base(p, length, a, b, c, except);
}

static inline CSRT_NO_ASAN int32_t last_index_of_any_u16_base(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
#if defined(__wasm__) && !defined(__wasm_simd128__)
    for (int32_t i = length - 1; i >= 0; i--) {
        uint16_t x = p[i];
        if ((x == a || x == b || x == c) != (except != 0)) return i;
    }
    return -1;
#else
    const uint16_t* p_block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)15);
    const uint16_t* block = (const uint16_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)15);
    uint64_t hi_mask = ~0ULL >> (64 - ((uint32_t)((p + length) - block) << LANE_BITS_LOG2_U16));
    u16x8 v = *(const u16x8*)block;
    u16x8 hit = (u16x8)((v == a) | (v == b) | (v == c));
    if (except) hit = ~hit;
    uint64_t mask = hit_bits_u16(hit) & hi_mask;
    if (mask) {
        int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U16);
        return index >= 0 ? (int32_t)index : -1;
    }
    while (block != p_block) {
        block -= 8;
        v = *(const u16x8*)block;
        hit = (u16x8)((v == a) | (v == b) | (v == c));
        if (except) hit = ~hit;
        mask = hit_bits_u16(hit);
        if (mask) {
            int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U16);
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
#endif
}

static int32_t last_index_of_any_u16_unaligned(const void* data, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    const uint8_t* raw = (const uint8_t*)data;
    for (int32_t i = length - 1; i >= 0; i--) {
        uint16_t x;
        memcpy(&x, raw + 2 * (size_t)i, 2);
        if ((x == a || x == b || x == c) != (except != 0)) return i;
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline)) CSRT_NO_ASAN
static int32_t last_index_of_any_u16_wide(const void* data, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
    if (length <= 0) return -1;
    if ((uintptr_t)data & 1u) return last_index_of_any_u16_unaligned(data, length, a, b, c, except);
    const uint16_t* p = (const uint16_t*)data;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return last_index_of_any_u16_avx512(p, length, a, b, c, except);
    if (isa & CSRT_X86_ISA_AVX2) return last_index_of_any_u16_avx2(p, length, a, b, c, except);
    return last_index_of_any_u16_base(p, length, a, b, c, except);
}
#endif

CSRT_NO_ASAN int32_t csrt_span_last_index_of_any_u16(const void* data, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except) {
#if defined(__x86_64__)
    if (__builtin_expect((((uint32_t)length - 1u) >= 63u) | ((uintptr_t)data & 1u), 0))
        return last_index_of_any_u16_wide(data, length, a, b, c, except);
#else
    if (length <= 0) return -1;
    if ((uintptr_t)data & 1u) return last_index_of_any_u16_unaligned(data, length, a, b, c, except);
#endif
    return last_index_of_any_u16_base((const uint16_t*)data, length, a, b, c, except);
}

// 4- and 8-byte elements (int, uint, float bits, long, ...: MemoryExtensions.IndexOf/Contains, Enumerable.Contains
// over arrays and lists), 16 bytes at a time through unaligned loads, then the tail one element at a time.
typedef uint32_t u32x4u __attribute__((vector_size(16)));
typedef uint64_t u64x2u __attribute__((vector_size(16)));

static inline int32_t index_of_u32_base(const uint8_t* p, int32_t length, uint32_t v) {
    int32_t i = 0;
    for (; i + 8 <= length; i += 8) {
        u32x4u x, y;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        memcpy(&y, p + 4 * (size_t)i + 16, sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
    for (; i < length; i++) {
        uint32_t x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t index_of_u32_wide(const uint8_t* p, int32_t length, uint32_t v) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return index_of_u32_avx512(p, length, v);
    if (isa & CSRT_X86_ISA_AVX2) return index_of_u32_avx2(p, length, v);
    return index_of_u32_base(p, length, v);
}
#endif

static int32_t index_of_u32(const void* data, int32_t length, uint32_t v) {
    const uint8_t* p = data;
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 31u, 0))
        return index_of_u32_wide(p, length, v);
#endif
    return index_of_u32_base(p, length, v);
}

static inline int32_t index_of_u64_base(const uint8_t* p, int32_t length, uint64_t v) {
    int32_t i = 0;
    for (; i + 4 <= length; i += 4) {
        u64x2u x, y;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        memcpy(&y, p + 8 * (size_t)i + 16, sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
    for (; i < length; i++) {
        uint64_t x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t index_of_u64_wide(const uint8_t* p, int32_t length, uint64_t v) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return index_of_u64_avx512(p, length, v);
    if (isa & CSRT_X86_ISA_AVX2) return index_of_u64_avx2(p, length, v);
    return index_of_u64_base(p, length, v);
}
#endif

static int32_t index_of_u64(const void* data, int32_t length, uint64_t v) {
    const uint8_t* p = data;
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 31u, 0))
        return index_of_u64_wide(p, length, v);
#endif
    return index_of_u64_base(p, length, v);
}

__attribute__((noinline))
static int32_t index_of_generic(const void* data, int32_t length, int64_t element_size, const void* value) {
    const char* p = data;
    for (int32_t i = 0; i < length; i++)
        if (memcmp(p + (size_t)i * (size_t)element_size, value, (size_t)element_size) == 0) return i;
    return -1;
}

#if defined(__wasm_simd128__)
static inline CSRT_NO_ASAN int32_t index_of_u8_wasm(const uint8_t* p, int32_t length, uint8_t val) {
    if (length <= 0) return -1;
    const uint8_t* block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)15);
    uint32_t first = (uint32_t)(p - block);
    for (const uint8_t* end = p + length; block < end; block += 16) {
        u8x16 v = *(const u8x16*)block;
        uint64_t mask = (hit_bits_u8((u8x16)(v == val)) >> first) << first;
        first = 0;
        if (mask) {
            int64_t index = block - p + __builtin_ctzll(mask);
            return index < length ? (int32_t)index : -1;
        }
    }
    return -1;
}
#endif

static inline int32_t count_u8_base(const uint8_t* p, int32_t length, uint8_t val) {
    size_t i = 0, n = (size_t)length;
    int32_t count = 0;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    for (; n - i >= 16; i += 16) {
        u8x16 v;
        memcpy(&v, p + i, sizeof v);
        uint64_t mask = hit_bits_u8((u8x16)(v == val));
        count += __builtin_popcountll(mask) >> LANE_BITS_LOG2_U8;
    }
#endif
    for (; i < n; i++)
        count += (p[i] == val);
    return count;
}

static inline int32_t count_u16_base(const uint8_t* p, int32_t length, uint16_t val) {
    size_t i = 0, n = (size_t)length;
    int32_t count = 0;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    for (; n - i >= 8; i += 8) {
        u16x8 v;
        memcpy(&v, p + 2 * i, sizeof v);
        uint64_t mask = hit_bits_u16((u16x8)(v == val));
        count += __builtin_popcountll(mask) >> LANE_BITS_LOG2_U16;
    }
#endif
    for (; i < n; i++) {
        uint16_t x;
        memcpy(&x, p + 2 * i, sizeof x);
        count += (x == val);
    }
    return count;
}

static inline int32_t count_u32_base(const uint8_t* p, int32_t length, uint32_t val) {
    size_t i = 0, n = (size_t)length;
    uint32_t count = 0;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    u32x4u acc0 = {0}, acc1 = {0};
    for (; n - i >= 8; i += 8) {
        u32x4u v0, v1;
        memcpy(&v0, p + 4 * i, sizeof v0);
        memcpy(&v1, p + 4 * i + 16, sizeof v1);
        acc0 -= (u32x4u)(v0 == val);
        acc1 -= (u32x4u)(v1 == val);
    }
    if (n - i >= 4) {
        u32x4u v0;
        memcpy(&v0, p + 4 * i, sizeof v0);
        acc0 -= (u32x4u)(v0 == val);
        i += 4;
    }
    acc0 += acc1;
    count = acc0[0] + acc0[1] + acc0[2] + acc0[3];
#endif
    for (; i < n; i++) {
        uint32_t x;
        memcpy(&x, p + 4 * i, sizeof x);
        count += (x == val);
    }
    return (int32_t)count;
}

#if defined(__x86_64__)
__attribute__((target("avx2,popcnt"), noinline))
static int32_t count_u8_avx2(const uint8_t* p, int32_t length, uint8_t val) {
    size_t i = 0, n = (size_t)length;
    int32_t count = 0;
    for (; n - i >= 32; i += 32) {
        u8x32 v;
        memcpy(&v, p + i, sizeof v);
        count += __builtin_popcountll(hit_bits_u8_32((u8x32)(v == val)));
    }
    if (n - i >= 16) {
        u8x16 v;
        memcpy(&v, p + i, sizeof v);
        count += __builtin_popcountll(hit_bits_u8((u8x16)(v == val)));
        i += 16;
    }
    for (; i < n; i++) count += (p[i] == val);
    return count;
}

__attribute__((target("avx512f,avx512bw,popcnt"), noinline))
static int32_t count_u8_avx512(const uint8_t* p, int32_t length, uint8_t val) {
    size_t i = 0, n = (size_t)length;
    int32_t count = 0;
    for (; n - i >= 64; i += 64) {
        u8x64 v;
        memcpy(&v, p + i, sizeof v);
        count += __builtin_popcountll(hit_bits_u8_64((u8x64)(v == val)));
    }
    if (n - i >= 32) {
        u8x32 v;
        memcpy(&v, p + i, sizeof v);
        count += __builtin_popcountll(hit_bits_u8_32((u8x32)(v == val)));
        i += 32;
    }
    if (n - i >= 16) {
        u8x16 v;
        memcpy(&v, p + i, sizeof v);
        count += __builtin_popcountll(hit_bits_u8((u8x16)(v == val)));
        i += 16;
    }
    for (; i < n; i++) count += (p[i] == val);
    return count;
}

__attribute__((target("avx2,popcnt"), noinline))
static int32_t count_u16_avx2(const uint8_t* p, int32_t length, uint16_t val) {
    size_t i = 0, n = (size_t)length;
    int32_t count = 0;
    for (; n - i >= 16; i += 16) {
        u16x16 v;
        memcpy(&v, p + 2 * i, sizeof v);
        count += __builtin_popcountll(hit_bits_u16_16((u16x16)(v == val)));
    }
    if (n - i >= 8) {
        u16x8 v;
        memcpy(&v, p + 2 * i, sizeof v);
        count += __builtin_popcountll(hit_bits_u16((u16x8)(v == val)));
        i += 8;
    }
    for (; i < n; i++) {
        uint16_t x;
        memcpy(&x, p + 2 * i, sizeof x);
        count += (x == val);
    }
    return count;
}

__attribute__((target("avx512f,avx512bw,popcnt"), noinline))
static int32_t count_u16_avx512(const uint8_t* p, int32_t length, uint16_t val) {
    size_t i = 0, n = (size_t)length;
    int32_t count = 0;
    for (; n - i >= 32; i += 32) {
        u16x32 v;
        memcpy(&v, p + 2 * i, sizeof v);
        count += __builtin_popcountll(hit_bits_u16_32((u16x32)(v == val)));
    }
    if (n - i >= 16) {
        u16x16 v;
        memcpy(&v, p + 2 * i, sizeof v);
        count += __builtin_popcountll(hit_bits_u16_16((u16x16)(v == val)));
        i += 16;
    }
    if (n - i >= 8) {
        u16x8 v;
        memcpy(&v, p + 2 * i, sizeof v);
        count += __builtin_popcountll(hit_bits_u16((u16x8)(v == val)));
        i += 8;
    }
    for (; i < n; i++) {
        uint16_t x;
        memcpy(&x, p + 2 * i, sizeof x);
        count += (x == val);
    }
    return count;
}

__attribute__((target("avx2"), noinline))
static int32_t count_u32_avx2(const uint8_t* p, int32_t length, uint32_t val) {
    size_t i = 0, n = (size_t)length;
    uint32_t count = 0;
    if (n >= 32 && ((uintptr_t)p & 3) == 0) {
        while (i < n && (((uintptr_t)(p + 4 * i)) & 31) != 0) {
            uint32_t x;
            memcpy(&x, p + 4 * i, sizeof x);
            count += (x == val);
            i++;
        }
    }
    u32x8u a0 = {0}, a1 = {0}, a2 = {0}, a3 = {0};
    for (; n - i >= 32; i += 32) {
        u32x8u v0, v1, v2, v3;
        memcpy(&v0, p + 4 * i, sizeof v0);
        memcpy(&v1, p + 4 * i + 32, sizeof v1);
        memcpy(&v2, p + 4 * i + 64, sizeof v2);
        memcpy(&v3, p + 4 * i + 96, sizeof v3);
        a0 -= (u32x8u)(v0 == val);
        a1 -= (u32x8u)(v1 == val);
        a2 -= (u32x8u)(v2 == val);
        a3 -= (u32x8u)(v3 == val);
    }
    for (; n - i >= 8; i += 8) {
        u32x8u v0;
        memcpy(&v0, p + 4 * i, sizeof v0);
        a0 -= (u32x8u)(v0 == val);
    }
    a0 = (a0 + a1) + (a2 + a3);
    for (int k = 0; k < 8; k++) count += a0[k];
    for (; i < n; i++) {
        uint32_t x;
        memcpy(&x, p + 4 * i, sizeof x);
        count += (x == val);
    }
    return (int32_t)count;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t count_u32_avx512(const uint8_t* p, int32_t length, uint32_t val) {
    size_t i = 0, n = (size_t)length;
    uint32_t count = 0;
    if (n >= 64 && ((uintptr_t)p & 3) == 0) {
        while (i < n && (((uintptr_t)(p + 4 * i)) & 63) != 0) {
            uint32_t x;
            memcpy(&x, p + 4 * i, sizeof x);
            count += (x == val);
            i++;
        }
    }
    u32x16u a0 = {0}, a1 = {0}, a2 = {0}, a3 = {0};
    for (; n - i >= 64; i += 64) {
        u32x16u v0, v1, v2, v3;
        memcpy(&v0, p + 4 * i, sizeof v0);
        memcpy(&v1, p + 4 * i + 64, sizeof v1);
        memcpy(&v2, p + 4 * i + 128, sizeof v2);
        memcpy(&v3, p + 4 * i + 192, sizeof v3);
        a0 -= (u32x16u)(v0 == val);
        a1 -= (u32x16u)(v1 == val);
        a2 -= (u32x16u)(v2 == val);
        a3 -= (u32x16u)(v3 == val);
    }
    for (; n - i >= 16; i += 16) {
        u32x16u v0;
        memcpy(&v0, p + 4 * i, sizeof v0);
        a0 -= (u32x16u)(v0 == val);
    }
    a0 = (a0 + a1) + (a2 + a3);
    for (int k = 0; k < 16; k++) count += a0[k];
    for (; i < n; i++) {
        uint32_t x;
        memcpy(&x, p + 4 * i, sizeof x);
        count += (x == val);
    }
    return (int32_t)count;
}
#endif

int32_t csrt_span_count_u8(const uint8_t* p, int32_t length, uint8_t val) {
    if (length <= 0) return 0;
#if defined(__x86_64__)
    if (length >= 64) {
        int32_t isa = csrt_x86_isa_fast();
        if (isa & CSRT_X86_ISA_AVX512) return count_u8_avx512(p, length, val);
        if (isa & CSRT_X86_ISA_AVX2) return count_u8_avx2(p, length, val);
    }
#endif
    return count_u8_base(p, length, val);
}

int32_t csrt_span_count_u16(const void* data, int32_t length, uint16_t val) {
    if (length <= 0) return 0;
    const uint8_t* p = (const uint8_t*)data;
#if defined(__x86_64__)
    if (length >= 32) {
        int32_t isa = csrt_x86_isa_fast();
        if (isa & CSRT_X86_ISA_AVX512) return count_u16_avx512(p, length, val);
        if (isa & CSRT_X86_ISA_AVX2) return count_u16_avx2(p, length, val);
    }
#endif
    return count_u16_base(p, length, val);
}

int32_t csrt_span_count_u32(const void* data, int32_t length, uint32_t val) {
    if (length <= 0) return 0;
    const uint8_t* p = (const uint8_t*)data;
#if defined(__x86_64__)
    if (length >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (isa & CSRT_X86_ISA_AVX512) return count_u32_avx512(p, length, val);
        if (isa & CSRT_X86_ISA_AVX2) return count_u32_avx2(p, length, val);
    }
#endif
    return count_u32_base(p, length, val);
}

int32_t csrt_span_index_of(const void* data, int32_t length, int64_t element_size, const void* value) {
    if (element_size == 1) {
#if defined(__wasm_simd128__)
        return index_of_u8_wasm((const uint8_t*)data, length, *(const uint8_t*)value);
#else
        const void* hit = length > 0 ? memchr(data, *(const uint8_t*)value, (size_t)length) : NULL;
        return hit ? (int32_t)((const uint8_t*)hit - (const uint8_t*)data) : -1;
#endif
    }
    if (element_size == 2) {
        uint16_t v;
        memcpy(&v, value, sizeof v);
        return csrt_span_index_of_any_u16(data, length, v, v, v, 0);
    }
    if (element_size == 4) {
        uint32_t v;
        memcpy(&v, value, sizeof v);
        return index_of_u32(data, length, v);
    }
    if (element_size == 8) {
        uint64_t v;
        memcpy(&v, value, sizeof v);
        return index_of_u64(data, length, v);
    }
    return index_of_generic(data, length, element_size, value);
}

static inline int32_t last_index_of_u32_base(const uint8_t* p, int32_t length, uint32_t v) {
    int32_t i = length;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    for (; i >= 8; i -= 8) {
        u32x4u x, y;
        memcpy(&x, p + 4 * (size_t)(i - 8), sizeof x);
        memcpy(&y, p + 4 * (size_t)(i - 4), sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
#endif
    for (i--; i >= 0; i--) {
        uint32_t x;
        memcpy(&x, p + 4 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t last_index_of_u32_wide(const uint8_t* p, int32_t length, uint32_t v) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return last_index_of_u32_avx512(p, length, v);
    if (isa & CSRT_X86_ISA_AVX2) return last_index_of_u32_avx2(p, length, v);
    return last_index_of_u32_base(p, length, v);
}
#endif

static int32_t last_index_of_u32(const void* data, int32_t length, uint32_t v) {
    const uint8_t* p = data;
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 31u, 0))
        return last_index_of_u32_wide(p, length, v);
#endif
    return last_index_of_u32_base(p, length, v);
}

static inline int32_t last_index_of_u64_base(const uint8_t* p, int32_t length, uint64_t v) {
    int32_t i = length;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    for (; i >= 4; i -= 4) {
        u64x2u x, y;
        memcpy(&x, p + 8 * (size_t)(i - 4), sizeof x);
        memcpy(&y, p + 8 * (size_t)(i - 2), sizeof y);
        if (__builtin_reduce_or((x == v) | (y == v))) break;
    }
#endif
    for (i--; i >= 0; i--) {
        uint64_t x;
        memcpy(&x, p + 8 * (size_t)i, sizeof x);
        if (x == v) return i;
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t last_index_of_u64_wide(const uint8_t* p, int32_t length, uint64_t v) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return last_index_of_u64_avx512(p, length, v);
    if (isa & CSRT_X86_ISA_AVX2) return last_index_of_u64_avx2(p, length, v);
    return last_index_of_u64_base(p, length, v);
}
#endif

static int32_t last_index_of_u64(const void* data, int32_t length, uint64_t v) {
    const uint8_t* p = data;
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 31u, 0))
        return last_index_of_u64_wide(p, length, v);
#endif
    return last_index_of_u64_base(p, length, v);
}

static inline CSRT_NO_ASAN int32_t last_index_of_u8_base(const uint8_t* p, int32_t length, uint8_t val) {
#if defined(__wasm__) && !defined(__wasm_simd128__)
    for (int32_t i = length - 1; i >= 0; i--)
        if (p[i] == val) return i;
    return -1;
#else
    const uint8_t* p_block = (const uint8_t*)((uintptr_t)p & ~(uintptr_t)15);
    const uint8_t* block = (const uint8_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)15);
    uint64_t hi_mask = ~0ULL >> (64 - ((uint32_t)((p + length) - block) << LANE_BITS_LOG2_U8));
    u8x16 v = *(const u8x16*)block;
    uint64_t mask = hit_bits_u8((u8x16)(v == val)) & hi_mask;
    if (mask) {
        int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U8);
        return index >= 0 ? (int32_t)index : -1;
    }
    while ((size_t)(block - p_block) >= 64) {
        block -= 64;
        u8x16 h3 = (u8x16)(*(const u8x16*)(block + 48) == val);
        u8x16 h2 = (u8x16)(*(const u8x16*)(block + 32) == val);
        u8x16 h1 = (u8x16)(*(const u8x16*)(block + 16) == val);
        u8x16 h0 = (u8x16)(*(const u8x16*)block == val);
        if (hit_bits_u8(h3 | h2 | h1 | h0)) {
            uint64_t m;
            if ((m = hit_bits_u8(h3))) return (int32_t)((block + 48) - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U8));
            if ((m = hit_bits_u8(h2))) return (int32_t)((block + 32) - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U8));
            if ((m = hit_bits_u8(h1))) return (int32_t)((block + 16) - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U8));
            m = hit_bits_u8(h0);
            int64_t index = block - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U8);
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    while (block != p_block) {
        block -= 16;
        v = *(const u8x16*)block;
        mask = hit_bits_u8((u8x16)(v == val));
        if (mask) {
            int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U8);
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
#endif
}

#if defined(__x86_64__)
__attribute__((noinline)) CSRT_NO_ASAN
static int32_t last_index_of_u8_wide(const uint8_t* p, int32_t length, uint8_t val) {
    if (length <= 0) return -1;
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return last_index_of_u8_avx512(p, length, val);
    if (isa & CSRT_X86_ISA_AVX2) return last_index_of_u8_avx2(p, length, val);
    return last_index_of_u8_base(p, length, val);
}
#endif

static CSRT_NO_ASAN int32_t last_index_of_u8(const uint8_t* p, int32_t length, uint8_t val) {
#if defined(__x86_64__)
    if (__builtin_expect(((uint32_t)length - 1u) >= 127u, 0))
        return last_index_of_u8_wide(p, length, val);
#else
    if (length <= 0) return -1;
#endif
    return last_index_of_u8_base(p, length, val);
}

static inline CSRT_NO_ASAN int32_t last_index_of_u16_base(const uint16_t* p, int32_t length, uint16_t val) {
#if defined(__wasm__) && !defined(__wasm_simd128__)
    for (int32_t i = length - 1; i >= 0; i--)
        if (p[i] == val) return i;
    return -1;
#else
    const uint16_t* p_block = (const uint16_t*)((uintptr_t)p & ~(uintptr_t)15);
    const uint16_t* block = (const uint16_t*)((uintptr_t)(p + length - 1) & ~(uintptr_t)15);
    uint64_t hi_mask = ~0ULL >> (64 - ((uint32_t)((p + length) - block) << LANE_BITS_LOG2_U16));
    u16x8 v = *(const u16x8*)block;
    uint64_t mask = hit_bits_u16((u16x8)(v == val)) & hi_mask;
    if (mask) {
        int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U16);
        return index >= 0 ? (int32_t)index : -1;
    }
    while ((size_t)(block - p_block) >= 32) {
        block -= 32;
        u16x8 h3 = (u16x8)(*(const u16x8*)(block + 24) == val);
        u16x8 h2 = (u16x8)(*(const u16x8*)(block + 16) == val);
        u16x8 h1 = (u16x8)(*(const u16x8*)(block + 8) == val);
        u16x8 h0 = (u16x8)(*(const u16x8*)block == val);
        if (hit_bits_u16(h3 | h2 | h1 | h0)) {
            uint64_t m;
            if ((m = hit_bits_u16(h3))) return (int32_t)((block + 24) - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U16));
            if ((m = hit_bits_u16(h2))) return (int32_t)((block + 16) - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U16));
            if ((m = hit_bits_u16(h1))) return (int32_t)((block + 8) - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U16));
            m = hit_bits_u16(h0);
            int64_t index = block - p + ((63 - __builtin_clzll(m)) >> LANE_BITS_LOG2_U16);
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    while (block != p_block) {
        block -= 8;
        v = *(const u16x8*)block;
        mask = hit_bits_u16((u16x8)(v == val));
        if (mask) {
            int64_t index = block - p + ((63 - __builtin_clzll(mask)) >> LANE_BITS_LOG2_U16);
            return index >= 0 ? (int32_t)index : -1;
        }
    }
    return -1;
#endif
}

#if defined(__x86_64__)
__attribute__((noinline)) CSRT_NO_ASAN
static int32_t last_index_of_u16_wide(const uint16_t* p, int32_t length, uint16_t val) {
    if (length <= 0) return -1;
    if ((uintptr_t)p & 1) {  // not char-aligned (a span over unaligned memory): plain loop
        for (int32_t i = length - 1; i >= 0; i--) {
            uint16_t x;
            memcpy(&x, (const uint8_t*)p + 2 * (size_t)i, 2);
            if (x == val) return i;
        }
        return -1;
    }
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return last_index_of_u16_avx512(p, length, val);
    if (isa & CSRT_X86_ISA_AVX2) return last_index_of_u16_avx2(p, length, val);
    return last_index_of_u16_base(p, length, val);
}
#endif

static CSRT_NO_ASAN int32_t last_index_of_u16(const uint16_t* p, int32_t length, uint16_t val) {
#if defined(__x86_64__)
    if (__builtin_expect((((uint32_t)length - 1u) >= 63u) | ((uintptr_t)p & 1u), 0))
        return last_index_of_u16_wide(p, length, val);
#else
    if (length <= 0) return -1;
    if ((uintptr_t)p & 1) {  // not char-aligned (a span over unaligned memory): plain loop
        for (int32_t i = length - 1; i >= 0; i--) {
            uint16_t x;
            memcpy(&x, (const uint8_t*)p + 2 * (size_t)i, 2);
            if (x == val) return i;
        }
        return -1;
    }
#endif
    return last_index_of_u16_base(p, length, val);
}

__attribute__((noinline))
static int32_t last_index_of_generic(const void* data, int32_t length, int64_t element_size, const void* value) {
    const char* p = data;
    for (int32_t i = length - 1; i >= 0; i--)
        if (memcmp(p + (size_t)i * (size_t)element_size, value, (size_t)element_size) == 0) return i;
    return -1;
}

int32_t csrt_span_last_index_of(const void* data, int32_t length, int64_t element_size, const void* value) {
    if (length <= 0) return -1;
    if (element_size == 1) return last_index_of_u8(data, length, *(const uint8_t*)value);
    if (element_size == 2) {
        uint16_t v;
        memcpy(&v, value, sizeof v);
        return last_index_of_u16(data, length, v);
    }
    if (element_size == 4) {
        uint32_t v;
        memcpy(&v, value, sizeof v);
        return last_index_of_u32(data, length, v);
    }
    if (element_size == 8) {
        uint64_t v;
        memcpy(&v, value, sizeof v);
        return last_index_of_u64(data, length, v);
    }
    return last_index_of_generic(data, length, element_size, value);
}

#if !defined(__wasm__) || defined(__wasm_simd128__)
// Keep memcmp verification out-of-line so the needle-endpoint broadcasts stay pinned in SIMD registers across the fast scan.
__attribute__((noinline))
static int32_t match_span_u8_mask(const uint8_t* p, const uint8_t* n, int32_t needle_length, size_t i, uint64_t mask) {
    size_t mid_bytes = (size_t)(needle_length - 2);
    while (mask) {
        uint32_t lane = (uint32_t)(__builtin_ctzll(mask) >> LANE_BITS_LOG2_U8);
        size_t pos = i + lane;
        if (needle_length == 2 || memcmp(p + pos + 1, n + 1, mid_bytes) == 0) return (int32_t)pos;
        mask &= ~(((1ULL << (1U << LANE_BITS_LOG2_U8)) - 1) << (lane << LANE_BITS_LOG2_U8));
    }
    return -1;
}

__attribute__((noinline))
static int32_t match_span_u16_mask(const uint8_t* p, const uint8_t* n, int32_t needle_length, size_t i, uint64_t mask) {
    size_t mid_bytes = 2 * (size_t)(needle_length - 2);
    while (mask) {
        uint32_t lane = (uint32_t)(__builtin_ctzll(mask) >> LANE_BITS_LOG2_U16);
        size_t pos = i + lane;
        if (needle_length == 2 || memcmp(p + 2 * (pos + 1), n + 2, mid_bytes) == 0) return (int32_t)pos;
        mask &= ~(((1ULL << (1U << LANE_BITS_LOG2_U16)) - 1) << (lane << LANE_BITS_LOG2_U16));
    }
    return -1;
}
#endif

#if defined(__x86_64__)
__attribute__((target("avx2"), noinline))
static int32_t index_of_span_u8_avx2(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    uint8_t n0 = n[0];
    uint8_t n_last = n[needle_length - 1];
    size_t tail_off = (size_t)(needle_length - 1);
    size_t limit = (size_t)(length - needle_length) + 1;
    size_t i = 0;
    for (; i + 32 <= limit; i += 32) {
        u8x32 v0, v1;
        memcpy(&v0, p + i, sizeof v0);
        memcpy(&v1, p + i + tail_off, sizeof v1);
        uint64_t mask = hit_bits_u8_32((u8x32)((v0 == n0) & (v1 == n_last)));
        if (__builtin_expect(mask != 0, 0)) {
            int32_t hit = match_span_u8_mask(p, n, needle_length, i, mask);
            if (hit >= 0) return hit;
        }
    }
    size_t rem_bytes = (size_t)(needle_length - 1);
    while (i < limit) {
        const uint8_t* hit = memchr(p + i, n0, limit - i);
        if (!hit) return -1;
        size_t pos = (size_t)(hit - p);
        if (memcmp(hit + 1, n + 1, rem_bytes) == 0) return (int32_t)pos;
        i = pos + 1;
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t index_of_span_u8_avx512(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    uint8_t n0 = n[0];
    uint8_t n_last = n[needle_length - 1];
    size_t tail_off = (size_t)(needle_length - 1);
    size_t limit = (size_t)(length - needle_length) + 1;
    size_t i = 0;
    for (; i + 64 <= limit; i += 64) {
        u8x64 v0, v1;
        memcpy(&v0, p + i, sizeof v0);
        memcpy(&v1, p + i + tail_off, sizeof v1);
        uint64_t mask = hit_bits_u8_64((u8x64)((v0 == n0) & (v1 == n_last)));
        if (__builtin_expect(mask != 0, 0)) {
            int32_t hit = match_span_u8_mask(p, n, needle_length, i, mask);
            if (hit >= 0) return hit;
        }
    }
    size_t rem_bytes = (size_t)(needle_length - 1);
    while (i < limit) {
        const uint8_t* hit = memchr(p + i, n0, limit - i);
        if (!hit) return -1;
        size_t pos = (size_t)(hit - p);
        if (memcmp(hit + 1, n + 1, rem_bytes) == 0) return (int32_t)pos;
        i = pos + 1;
    }
    return -1;
}

__attribute__((target("avx2"), noinline))
static int32_t index_of_span_u16_avx2(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    uint16_t n0, n_last;
    size_t tail_off = 2 * (size_t)(needle_length - 1);
    memcpy(&n0, n, sizeof n0);
    memcpy(&n_last, n + tail_off, sizeof n_last);
    size_t limit = (size_t)(length - needle_length) + 1;
    size_t i = 0;
    for (; i + 16 <= limit; i += 16) {
        u16x16 v0, v1;
        memcpy(&v0, p + 2 * i, sizeof v0);
        memcpy(&v1, p + 2 * i + tail_off, sizeof v1);
        uint64_t mask = hit_bits_u16_16((u16x16)((v0 == n0) & (v1 == n_last)));
        if (__builtin_expect(mask != 0, 0)) {
            int32_t hit = match_span_u16_mask(p, n, needle_length, i, mask);
            if (hit >= 0) return hit;
        }
    }
    size_t rem_bytes = 2 * (size_t)(needle_length - 1);
    for (; i < limit; i++) {
        uint16_t x;
        memcpy(&x, p + 2 * i, sizeof x);
        if (x == n0 && memcmp(p + 2 * (i + 1), n + 2, rem_bytes) == 0) return (int32_t)i;
    }
    return -1;
}

__attribute__((target("avx512f,avx512bw"), noinline))
static int32_t index_of_span_u16_avx512(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    uint16_t n0, n_last;
    size_t tail_off = 2 * (size_t)(needle_length - 1);
    memcpy(&n0, n, sizeof n0);
    memcpy(&n_last, n + tail_off, sizeof n_last);
    size_t limit = (size_t)(length - needle_length) + 1;
    size_t i = 0;
    for (; i + 32 <= limit; i += 32) {
        u16x32 v0, v1;
        memcpy(&v0, p + 2 * i, sizeof v0);
        memcpy(&v1, p + 2 * i + tail_off, sizeof v1);
        uint64_t mask = hit_bits_u16_32((u16x32)((v0 == n0) & (v1 == n_last)));
        if (__builtin_expect(mask != 0, 0)) {
            int32_t hit = match_span_u16_mask(p, n, needle_length, i, mask);
            if (hit >= 0) return hit;
        }
    }
    size_t rem_bytes = 2 * (size_t)(needle_length - 1);
    for (; i < limit; i++) {
        uint16_t x;
        memcpy(&x, p + 2 * i, sizeof x);
        if (x == n0 && memcmp(p + 2 * (i + 1), n + 2, rem_bytes) == 0) return (int32_t)i;
    }
    return -1;
}
#endif

static inline int32_t index_of_span_u8_base(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    size_t limit = (size_t)(length - needle_length) + 1;
    uint8_t n0 = n[0];
    size_t i = 0;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    uint8_t n_last = n[needle_length - 1];
    size_t tail_off = (size_t)(needle_length - 1);
    for (; i + 32 <= limit; i += 32) {
        u8x16 v0, v1, v2, v3;
        memcpy(&v0, p + i, sizeof v0);
        memcpy(&v1, p + i + tail_off, sizeof v1);
        memcpy(&v2, p + i + 16, sizeof v2);
        memcpy(&v3, p + i + 16 + tail_off, sizeof v3);
        u8x16 h0 = (u8x16)((v0 == n0) & (v1 == n_last));
        u8x16 h1 = (u8x16)((v2 == n0) & (v3 == n_last));
        if (__builtin_expect(hit_bits_u8(h0 | h1) != 0, 0)) {
            uint64_t m0 = hit_bits_u8(h0);
            if (m0) {
                int32_t hit = match_span_u8_mask(p, n, needle_length, i, m0);
                if (hit >= 0) return hit;
            }
            uint64_t m1 = hit_bits_u8(h1);
            if (m1) {
                int32_t hit = match_span_u8_mask(p, n, needle_length, i + 16, m1);
                if (hit >= 0) return hit;
            }
        }
    }
    for (; i + 16 <= limit; i += 16) {
        u8x16 v0, v1;
        memcpy(&v0, p + i, sizeof v0);
        memcpy(&v1, p + i + tail_off, sizeof v1);
        uint64_t mask = hit_bits_u8((u8x16)((v0 == n0) & (v1 == n_last)));
        if (__builtin_expect(mask != 0, 0)) {
            int32_t hit = match_span_u8_mask(p, n, needle_length, i, mask);
            if (hit >= 0) return hit;
        }
    }
#endif
    size_t rem_bytes = (size_t)(needle_length - 1);
    while (i < limit) {
#if defined(__wasm_simd128__)
        int32_t rel = index_of_u8_wasm(p + i, (int32_t)(limit - i), n0);
        if (rel < 0) return -1;
        size_t pos = i + (size_t)rel;
        if (memcmp(p + pos + 1, n + 1, rem_bytes) == 0) return (int32_t)pos;
        i = pos + 1;
#else
        const uint8_t* hit = memchr(p + i, n0, limit - i);
        if (!hit) return -1;
        size_t pos = (size_t)(hit - p);
        if (memcmp(hit + 1, n + 1, rem_bytes) == 0) return (int32_t)pos;
        i = pos + 1;
#endif
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t index_of_span_u8_wide(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return index_of_span_u8_avx512(p, length, n, needle_length);
    if (isa & CSRT_X86_ISA_AVX2) return index_of_span_u8_avx2(p, length, n, needle_length);
    return index_of_span_u8_base(p, length, n, needle_length);
}
#endif

static int32_t index_of_span_u8(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
#if defined(__x86_64__)
    size_t limit = (size_t)(length - needle_length) + 1;
    if (__builtin_expect(limit >= 128, 0))
        return index_of_span_u8_wide(p, length, n, needle_length);
#endif
    return index_of_span_u8_base(p, length, n, needle_length);
}

static inline int32_t index_of_span_u16_base(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    size_t limit = (size_t)(length - needle_length) + 1;
    uint16_t n0;
    memcpy(&n0, n, sizeof n0);
    size_t i = 0;
#if !defined(__wasm__) || defined(__wasm_simd128__)
    uint16_t n_last;
    size_t tail_off = 2 * (size_t)(needle_length - 1);
    memcpy(&n_last, n + tail_off, sizeof n_last);
    for (; i + 16 <= limit; i += 16) {
        u16x8 v0, v1, v2, v3;
        memcpy(&v0, p + 2 * i, sizeof v0);
        memcpy(&v1, p + 2 * i + tail_off, sizeof v1);
        memcpy(&v2, p + 2 * (i + 8), sizeof v2);
        memcpy(&v3, p + 2 * (i + 8) + tail_off, sizeof v3);
        u16x8 h0 = (u16x8)((v0 == n0) & (v1 == n_last));
        u16x8 h1 = (u16x8)((v2 == n0) & (v3 == n_last));
        if (__builtin_expect(hit_bits_u16(h0 | h1) != 0, 0)) {
            uint64_t m0 = hit_bits_u16(h0);
            if (m0) {
                int32_t hit = match_span_u16_mask(p, n, needle_length, i, m0);
                if (hit >= 0) return hit;
            }
            uint64_t m1 = hit_bits_u16(h1);
            if (m1) {
                int32_t hit = match_span_u16_mask(p, n, needle_length, i + 8, m1);
                if (hit >= 0) return hit;
            }
        }
    }
    for (; i + 8 <= limit; i += 8) {
        u16x8 v0, v1;
        memcpy(&v0, p + 2 * i, sizeof v0);
        memcpy(&v1, p + 2 * i + tail_off, sizeof v1);
        uint64_t mask = hit_bits_u16((u16x8)((v0 == n0) & (v1 == n_last)));
        if (__builtin_expect(mask != 0, 0)) {
            int32_t hit = match_span_u16_mask(p, n, needle_length, i, mask);
            if (hit >= 0) return hit;
        }
    }
#endif
    size_t rem_bytes = 2 * (size_t)(needle_length - 1);
    for (; i < limit; i++) {
        uint16_t x;
        memcpy(&x, p + 2 * i, sizeof x);
        if (x == n0 && memcmp(p + 2 * (i + 1), n + 2, rem_bytes) == 0) return (int32_t)i;
    }
    return -1;
}

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t index_of_span_u16_wide(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return index_of_span_u16_avx512(p, length, n, needle_length);
    if (isa & CSRT_X86_ISA_AVX2) return index_of_span_u16_avx2(p, length, n, needle_length);
    return index_of_span_u16_base(p, length, n, needle_length);
}
#endif

static int32_t index_of_span_u16(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
#if defined(__x86_64__)
    size_t limit = (size_t)(length - needle_length) + 1;
    if (__builtin_expect(limit >= 64, 0))
        return index_of_span_u16_wide(p, length, n, needle_length);
#endif
    return index_of_span_u16_base(p, length, n, needle_length);
}

__attribute__((noinline))
static int32_t index_of_span_u32(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    uint32_t n0;
    memcpy(&n0, n, sizeof n0);
    int32_t last_start = length - needle_length;
    size_t rem_bytes = 4 * (size_t)(needle_length - 1);
    for (int32_t i = 0; i <= last_start;) {
        int32_t hit = index_of_u32(p + 4 * (size_t)i, last_start - i + 1, n0);
        if (hit < 0) return -1;
        int32_t pos = i + hit;
        if (memcmp(p + 4 * (size_t)(pos + 1), n + 4, rem_bytes) == 0) return pos;
        i = pos + 1;
    }
    return -1;
}

__attribute__((noinline))
static int32_t index_of_span_u64(const uint8_t* p, int32_t length, const uint8_t* n, int32_t needle_length) {
    uint64_t n0;
    memcpy(&n0, n, sizeof n0);
    int32_t last_start = length - needle_length;
    size_t rem_bytes = 8 * (size_t)(needle_length - 1);
    for (int32_t i = 0; i <= last_start;) {
        int32_t hit = index_of_u64(p + 8 * (size_t)i, last_start - i + 1, n0);
        if (hit < 0) return -1;
        int32_t pos = i + hit;
        if (memcmp(p + 8 * (size_t)(pos + 1), n + 8, rem_bytes) == 0) return pos;
        i = pos + 1;
    }
    return -1;
}

__attribute__((noinline))
static int32_t index_of_span_generic(const void* data, int32_t length, const void* needle, int32_t needle_length, int64_t element_size) {
    const char* p = data;
    size_t bytes = (size_t)needle_length * (size_t)element_size;
    for (int32_t i = 0; i <= length - needle_length; i++)
        if (memcmp(p + (size_t)i * (size_t)element_size, needle, bytes) == 0) return i;
    return -1;
}

int32_t csrt_span_index_of_span(const void* data, int32_t length, const void* needle, int32_t needle_length, int64_t element_size) {
    if (needle_length <= 0) return 0;
    if (needle_length > length) return -1;
    if (needle_length == 1) return csrt_span_index_of(data, length, element_size, needle);
    if (element_size == 1) return index_of_span_u8(data, length, needle, needle_length);
    if (element_size == 2) return index_of_span_u16(data, length, needle, needle_length);
    if (element_size == 4) return index_of_span_u32(data, length, needle, needle_length);
    if (element_size == 8) return index_of_span_u64(data, length, needle, needle_length);
    return index_of_span_generic(data, length, needle, needle_length, element_size);
}

/// mode 0: SequenceEqual, 1: StartsWith, 2: EndsWith
bool csrt_span_compare_mode(const void* a, int32_t a_length, const void* b, int32_t b_length, int64_t element_size, int32_t mode) {
    if (mode == 0 && a_length != b_length) return false;
    if (b_length > a_length) return false;
    if (b_length == 0 || element_size == 0) return true;
    const char* start = (const char*)a + (mode == 2 ? (size_t)(a_length - b_length) * (size_t)element_size : 0);
    size_t bytes = (size_t)b_length * (size_t)element_size;
#if defined(__wasm_simd128__)
    // wasi-libc's memcmp is scalar even under -msimd128; compare 16 bytes at a time directly.
    if (bytes >= 16) {
        const uint8_t* pa = (const uint8_t*)start;
        const uint8_t* pb = (const uint8_t*)b;
        size_t i = 0;
        for (; bytes - i >= 16; i += 16) {
            u8x16 va, vb;
            memcpy(&va, pa + i, sizeof va);
            memcpy(&vb, pb + i, sizeof vb);
            if (hit_bits_u8((u8x16)(va != vb)) != 0) return false;
        }
        if (i < bytes) {
            u8x16 va, vb;
            memcpy(&va, pa + bytes - 16, sizeof va);
            memcpy(&vb, pb + bytes - 16, sizeof vb);
            if (hit_bits_u8((u8x16)(va != vb)) != 0) return false;
        }
        return true;
    }
#endif
    return memcmp(start, b, bytes) == 0;
}

#define CSRT_REV_SCALAR(name, T)                                                                               \
    static inline void name(uint8_t* p, size_t count) {                                                        \
        if (count < 2) return;                                                                                 \
        size_t i = 0, j = count - 1;                                                                           \
        while (i < j) {                                                                                        \
            T a, b;                                                                                            \
            memcpy(&a, p + i * sizeof(T), sizeof(T));                                                          \
            memcpy(&b, p + j * sizeof(T), sizeof(T));                                                          \
            memcpy(p + i * sizeof(T), &b, sizeof(T));                                                          \
            memcpy(p + j * sizeof(T), &a, sizeof(T));                                                          \
            i++;                                                                                               \
            j--;                                                                                               \
        }                                                                                                      \
    }

CSRT_REV_SCALAR(rev_scalar_u8, uint8_t)
CSRT_REV_SCALAR(rev_scalar_u16, uint16_t)
CSRT_REV_SCALAR(rev_scalar_u32, uint32_t)
CSRT_REV_SCALAR(rev_scalar_u64, uint64_t)
#undef CSRT_REV_SCALAR

#define CSRT_REV_VEC16(v) __builtin_shufflevector((v), (v), 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0)
#define CSRT_REV_VEC8(v) __builtin_shufflevector((v), (v), 7, 6, 5, 4, 3, 2, 1, 0)
#define CSRT_REV_VEC4(v) __builtin_shufflevector((v), (v), 3, 2, 1, 0)
#define CSRT_REV_VEC2(v) __builtin_shufflevector((v), (v), 1, 0)
#define CSRT_REV_VEC32(v)                                                                                      \
    __builtin_shufflevector((v), (v), 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17, 16,         \
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0)
#define CSRT_REV_VEC16H(v)                                                                                     \
    __builtin_shufflevector((v), (v), 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0)
#define CSRT_REV_VEC64(v)                                                                                      \
    __builtin_shufflevector((v), (v), 63, 62, 61, 60, 59, 58, 57, 56, 55, 54, 53, 52, 51, 50, 49, 48,         \
        47, 46, 45, 44, 43, 42, 41, 40, 39, 38, 37, 36, 35, 34, 33, 32,                                        \
        31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17, 16,                                        \
        15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0)

#define CSRT_REV_SIMD_LOOP(attr, name, T, LANES, REVMAC, SCALAR_TAIL)                                          \
    attr void name(uint8_t* p, size_t count) {                                                                 \
        typedef T vec __attribute__((vector_size(LANES * sizeof(T))));                                         \
        const size_t vbytes = sizeof(vec);                                                                     \
        size_t lo = 0, hi = count * sizeof(T);                                                                 \
        while (hi - lo >= 2 * vbytes) {                                                                        \
            hi -= vbytes;                                                                                      \
            vec a, b;                                                                                          \
            memcpy(&a, p + lo, vbytes);                                                                        \
            memcpy(&b, p + hi, vbytes);                                                                        \
            a = REVMAC(a);                                                                                     \
            b = REVMAC(b);                                                                                     \
            memcpy(p + lo, &b, vbytes);                                                                        \
            memcpy(p + hi, &a, vbytes);                                                                        \
            lo += vbytes;                                                                                      \
        }                                                                                                      \
        SCALAR_TAIL(p + lo, (hi - lo) / sizeof(T));                                                            \
    }

#if defined(__SSE2__) || defined(__aarch64__) || defined(__wasm_simd128__)
CSRT_REV_SIMD_LOOP(static inline, rev_sse_u8, uint8_t, 16, CSRT_REV_VEC16, rev_scalar_u8)
CSRT_REV_SIMD_LOOP(static inline, rev_sse_u16, uint16_t, 8, CSRT_REV_VEC8, rev_scalar_u16)
CSRT_REV_SIMD_LOOP(static inline, rev_sse_u32, uint32_t, 4, CSRT_REV_VEC4, rev_scalar_u32)
CSRT_REV_SIMD_LOOP(static inline, rev_sse_u64, uint64_t, 2, CSRT_REV_VEC2, rev_scalar_u64)
#endif

#if defined(__x86_64__)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx2"), noinline)) static, rev_avx2_u8, uint8_t, 32, CSRT_REV_VEC32, rev_sse_u8)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx2"), noinline)) static, rev_avx2_u16, uint16_t, 16, CSRT_REV_VEC16H, rev_sse_u16)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx2"), noinline)) static, rev_avx2_u32, uint32_t, 8, CSRT_REV_VEC8, rev_sse_u32)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx2"), noinline)) static, rev_avx2_u64, uint64_t, 4, CSRT_REV_VEC4, rev_sse_u64)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx512f,avx512bw"), noinline)) static, rev_avx512_u8, uint8_t, 64, CSRT_REV_VEC64, rev_avx2_u8)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx512f,avx512bw"), noinline)) static, rev_avx512_u16, uint16_t, 32, CSRT_REV_VEC32, rev_avx2_u16)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx512f,avx512bw"), noinline)) static, rev_avx512_u32, uint32_t, 16, CSRT_REV_VEC16H, rev_avx2_u32)
CSRT_REV_SIMD_LOOP(__attribute__((target("avx512f,avx512bw"), noinline)) static, rev_avx512_u64, uint64_t, 8, CSRT_REV_VEC8, rev_avx2_u64)

__attribute__((noinline))
static void rev_wide_u8(uint8_t* p, size_t n) {
    int32_t isa = csrt_x86_isa_fast();
    if ((isa & CSRT_X86_ISA_AVX512) && n >= 128) rev_avx512_u8(p, n);
    else if (isa & CSRT_X86_ISA_AVX2) rev_avx2_u8(p, n);
    else rev_sse_u8(p, n);
}

__attribute__((noinline))
static void rev_wide_u16(uint8_t* p, size_t n) {
    int32_t isa = csrt_x86_isa_fast();
    if ((isa & CSRT_X86_ISA_AVX512) && n >= 64) rev_avx512_u16(p, n);
    else if (isa & CSRT_X86_ISA_AVX2) rev_avx2_u16(p, n);
    else rev_sse_u16(p, n);
}

__attribute__((noinline))
static void rev_wide_u32(uint8_t* p, size_t n) {
    int32_t isa = csrt_x86_isa_fast();
    if ((isa & CSRT_X86_ISA_AVX512) && n >= 32) rev_avx512_u32(p, n);
    else if (isa & CSRT_X86_ISA_AVX2) rev_avx2_u32(p, n);
    else rev_sse_u32(p, n);
}

__attribute__((noinline))
static void rev_wide_u64(uint8_t* p, size_t n) {
    int32_t isa = csrt_x86_isa_fast();
    if ((isa & CSRT_X86_ISA_AVX512) && n >= 16) rev_avx512_u64(p, n);
    else if (isa & CSRT_X86_ISA_AVX2) rev_avx2_u64(p, n);
    else rev_sse_u64(p, n);
}
#endif

#undef CSRT_REV_SIMD_LOOP
#undef CSRT_REV_VEC64
#undef CSRT_REV_VEC32
#undef CSRT_REV_VEC16H
#undef CSRT_REV_VEC16
#undef CSRT_REV_VEC8
#undef CSRT_REV_VEC4
#undef CSRT_REV_VEC2

void csrt_span_reverse(void* data, int32_t length, int64_t element_size) {
    if (length < 2 || element_size <= 0) return;
    uint8_t* p = data;
    size_t n = (size_t)length;
    if (element_size == 1) {
#if defined(__x86_64__)
        if (__builtin_expect(n >= 64, 0)) { rev_wide_u8(p, n); return; }
        rev_sse_u8(p, n);
#elif defined(__aarch64__) || defined(__wasm_simd128__)
        rev_sse_u8(p, n);
#else
        rev_scalar_u8(p, n);
#endif
        return;
    }
    if (element_size == 2) {
#if defined(__x86_64__)
        if (__builtin_expect(n >= 32, 0)) { rev_wide_u16(p, n); return; }
        rev_sse_u16(p, n);
#elif defined(__aarch64__) || defined(__wasm_simd128__)
        rev_sse_u16(p, n);
#else
        rev_scalar_u16(p, n);
#endif
        return;
    }
    if (element_size == 4) {
#if defined(__x86_64__)
        if (__builtin_expect(n >= 16, 0)) { rev_wide_u32(p, n); return; }
        rev_sse_u32(p, n);
#elif defined(__aarch64__) || defined(__wasm_simd128__)
        rev_sse_u32(p, n);
#else
        rev_scalar_u32(p, n);
#endif
        return;
    }
    if (element_size == 8) {
#if defined(__x86_64__)
        if (__builtin_expect(n >= 8, 0)) { rev_wide_u64(p, n); return; }
        rev_sse_u64(p, n);
#elif defined(__aarch64__) || defined(__wasm_simd128__)
        rev_sse_u64(p, n);
#else
        rev_scalar_u64(p, n);
#endif
        return;
    }
    char tmp[64];
    for (int32_t i = 0, j = length - 1; i < j; i++, j--) {
        uint8_t* x = p + (size_t)i * (size_t)element_size;
        uint8_t* y = p + (size_t)j * (size_t)element_size;
        for (int64_t off = 0; off < element_size; off += (int64_t)sizeof tmp) {
            size_t chunk = (size_t)(element_size - off < (int64_t)sizeof tmp ? element_size - off : (int64_t)sizeof tmp);
            memcpy(tmp, x + off, chunk);
            memcpy(x + off, y + off, chunk);
            memcpy(y + off, tmp, chunk);
        }
    }
}

void csrt_span_reverse_refs(void* data, int32_t length, int64_t element_size) {
    if (length < 2 || element_size <= 0) return;
    if ((size_t)element_size > SIZE_MAX / (size_t)(uint32_t)length) return;
    size_t bytes = (size_t)(uint32_t)length * (size_t)element_size;
    // Multi-card old spans may move young/white references into clean cards/slots; dirty before
    // the reverse under --gc-nursery and log after under --gc-concurrent (matching csrt_array_reverse).
    CSRT_DIRTY_BEFORE(data, bytes);
    csrt_span_reverse(data, length, element_size);
    CSRT_DIRTY_AFTER(data, bytes);
}

static bool is_space(uint16_t c) { return csrt_char_is_whitespace(c); }

typedef struct { const uint16_t* ptr; int32_t length; } CharSpan;

/// ReadOnlySpan<char>.Trim/TrimStart/TrimEnd (mode bit 1: start, bit 2: end) — result written to *out.
void csrt_span_trim(const uint16_t* chars, int32_t length, int32_t mode, CharSpan* out) {
    int32_t start = 0, end = length;
    if (mode & 1) while (start < end && is_space(chars[start])) start++;
    if (mode & 2) while (end > start && is_space(chars[end - 1])) end--;
    out->ptr = chars + start;
    out->length = end - start;
}

// ---------------------------------------------------------------------------------------------
// Min / Max of a span of primitives (corelib/RuntimeSpans.cs): MemoryExtensions.Min/Max.
// ---------------------------------------------------------------------------------------------

/// Min (max = 0) or max (max = 1) of a non-empty span of ints or longs: plain reductions clang vectorizes.
#define LINQ_MIN_MAX_INT(attr, name, T)                                                                      \
    attr T name(const T* p, int32_t length, int32_t max) {                                                   \
        T m = p[0];                                                                                          \
        if (max) { for (int32_t i = 1; i < length; i++) m = p[i] > m ? p[i] : m; }                           \
        else { for (int32_t i = 1; i < length; i++) m = p[i] < m ? p[i] : m; }                               \
        return m;                                                                                            \
    }

#if defined(__x86_64__)
LINQ_MIN_MAX_INT(__attribute__((target("avx2"), noinline)) static, linq_min_max_i32_avx2, int32_t)
LINQ_MIN_MAX_INT(__attribute__((target("avx512f,avx512bw"), noinline)) static, linq_min_max_i32_avx512, int32_t)
LINQ_MIN_MAX_INT(__attribute__((target("avx2"), noinline)) static, linq_min_max_i64_avx2, int64_t)
LINQ_MIN_MAX_INT(__attribute__((target("avx512f,avx512bw"), noinline)) static, linq_min_max_i64_avx512, int64_t)
#endif

static inline LINQ_MIN_MAX_INT(, linq_min_max_i32_base, int32_t)
static inline LINQ_MIN_MAX_INT(, linq_min_max_i64_base, int64_t)

#if defined(__x86_64__)
__attribute__((noinline))
static int32_t linq_min_max_i32_wide(const int32_t* p, int32_t length, int32_t max) {
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return linq_min_max_i32_avx512(p, length, max);
    if (isa & CSRT_X86_ISA_AVX2) return linq_min_max_i32_avx2(p, length, max);
    return linq_min_max_i32_base(p, length, max);
}

__attribute__((noinline))
static int64_t linq_min_max_i64_wide(const int64_t* p, int32_t length, int32_t max) {
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return linq_min_max_i64_avx512(p, length, max);
    if (isa & CSRT_X86_ISA_AVX2) return linq_min_max_i64_avx2(p, length, max);
    return linq_min_max_i64_base(p, length, max);
}
#endif

int32_t csrt_linq_min_max_i32(const int32_t* p, int32_t length, int32_t max) {
#if defined(__x86_64__)
    if (__builtin_expect(length >= 128, 0))
        return linq_min_max_i32_wide(p, length, max);
#endif
    return linq_min_max_i32_base(p, length, max);
}

int64_t csrt_linq_min_max_i64(const int64_t* p, int32_t length, int32_t max) {
#if defined(__x86_64__)
    if (__builtin_expect(length >= 32, 0))
        return linq_min_max_i64_wide(p, length, max);
#endif
    return linq_min_max_i64_base(p, length, max);
}
#undef LINQ_MIN_MAX_INT

/// Enumerable.Min (max = 0) / Max (max = 1) over a non-empty span of doubles or floats, with .NET's span
/// MinFloat / MaxFloat results: Min returns the first NaN after the first element, else the first element
/// if it is NaN; Max skips NaNs (all NaN: the last element). With all_nan_first (MemoryExtensions.Min/Max,
/// which order by CompareTo), Min returns the first NaN and an all-NaN Max the first element. Otherwise the
/// extreme value, and of equal extremes the first, which only matters for -0.0 and 0.0 (equal, distinct bits):
/// a zero result is the first zero of the span.
///
/// `if (!max)` is hoisted outside the vector loops (at -O2 on AArch64, conditional min/max inside the loop
/// if-converts into both fmaxnm + fminnm + bif), Min tracks ordered elements in a single pass with no horizontal
/// reduction inside the loop, and four accumulators break the serial reduction dependency chain.
/// On x86-64, acc is guaranteed non-NaN so `(x > acc ? x : acc)` / `(x < acc ? x : acc)` emits a single
/// vmax/vmin instruction without vcmpunord/vblendv.
#if defined(__x86_64__)
#define CSRT_VMAX(acc, x) ((x) > (acc) ? (x) : (acc))
#define CSRT_VMIN(acc, x) ((x) < (acc) ? (x) : (acc))
#else
#define CSRT_VMAX(acc, x) __builtin_elementwise_max((acc), (x))
#define CSRT_VMIN(acc, x) __builtin_elementwise_min((acc), (x))
#endif

#define LINQ_MIN_MAX_FLOAT(name, T, IT, LANES)                                                               \
    T name(const T* p, int32_t length, int32_t max, int32_t all_nan_first) {                                 \
        typedef T vec __attribute__((ext_vector_type(LANES)));                                               \
        typedef IT ivec __attribute__((ext_vector_type(LANES)));                                             \
        size_t len = (size_t)length;                                                                         \
        if (!max) {                                                                                          \
            if (p[0] != p[0]) {                                                                              \
                if (all_nan_first) return p[0];                                                              \
                for (size_t k = 1; k < len; k++) if (p[k] != p[k]) return p[k];                              \
                return p[0];                                                                                 \
            }                                                                                                \
            T m = p[0];                                                                                      \
            vec acc0 = (vec)m, acc1 = acc0, acc2 = acc0, acc3 = acc0;                                        \
            ivec all_ord0 = (ivec)(IT)-1, all_ord1 = all_ord0;                                               \
            size_t i = 0;                                                                                    \
            for (; i + (size_t)(4 * LANES) <= len; i += (size_t)(4 * LANES)) {                               \
                vec x0, x1, x2, x3;                                                                          \
                memcpy(&x0, p + i, sizeof x0);                                                               \
                memcpy(&x1, p + i + LANES, sizeof x1);                                                       \
                memcpy(&x2, p + i + 2 * LANES, sizeof x2);                                                   \
                memcpy(&x3, p + i + 3 * LANES, sizeof x3);                                                   \
                all_ord0 &= (x0 == x0) & (x1 == x1);                                                         \
                all_ord1 &= (x2 == x2) & (x3 == x3);                                                         \
                acc0 = CSRT_VMIN(acc0, x0);                                                                  \
                acc1 = CSRT_VMIN(acc1, x1);                                                                  \
                acc2 = CSRT_VMIN(acc2, x2);                                                                  \
                acc3 = CSRT_VMIN(acc3, x3);                                                                  \
            }                                                                                                \
            all_ord0 &= all_ord1;                                                                            \
            for (; i + (size_t)LANES <= len; i += (size_t)LANES) {                                           \
                vec x;                                                                                       \
                memcpy(&x, p + i, sizeof x);                                                                 \
                all_ord0 &= (x == x);                                                                        \
                acc0 = CSRT_VMIN(acc0, x);                                                                   \
            }                                                                                                \
            if (__builtin_expect(__builtin_reduce_and(all_ord0) == 0, 0)) {                                  \
                for (size_t k = all_nan_first ? 0 : 1; k < len; k++)                                         \
                    if (p[k] != p[k]) return p[k];                                                           \
                return p[0];                                                                                 \
            }                                                                                                \
            acc0 = CSRT_VMIN(CSRT_VMIN(acc0, acc1), CSRT_VMIN(acc2, acc3));                                  \
            for (int32_t l = 0; l < LANES; l++) if (acc0[l] < m) m = acc0[l];                                \
            for (; i < len; i++) {                                                                           \
                T x = p[i];                                                                                  \
                if (x != x) return x;                                                                        \
                if (x < m) m = x;                                                                            \
            }                                                                                                \
            if (m == 0)                                                                                      \
                for (size_t k = 0; k < len; k++) if (p[k] == 0) return p[k];                                 \
            return m;                                                                                        \
        } else {                                                                                             \
            size_t start = 0;                                                                                \
            while (start < len && p[start] != p[start]) start++;                                             \
            if (start == len) return p[all_nan_first ? 0 : len - 1];                                         \
            T m = p[start];                                                                                  \
            vec acc0 = (vec)m, acc1 = acc0, acc2 = acc0, acc3 = acc0;                                        \
            size_t i = start;                                                                                \
            for (; i + (size_t)(4 * LANES) <= len; i += (size_t)(4 * LANES)) {                               \
                vec x0, x1, x2, x3;                                                                          \
                memcpy(&x0, p + i, sizeof x0);                                                               \
                memcpy(&x1, p + i + LANES, sizeof x1);                                                       \
                memcpy(&x2, p + i + 2 * LANES, sizeof x2);                                                   \
                memcpy(&x3, p + i + 3 * LANES, sizeof x3);                                                   \
                acc0 = CSRT_VMAX(acc0, x0);                                                                  \
                acc1 = CSRT_VMAX(acc1, x1);                                                                  \
                acc2 = CSRT_VMAX(acc2, x2);                                                                  \
                acc3 = CSRT_VMAX(acc3, x3);                                                                  \
            }                                                                                                \
            for (; i + (size_t)LANES <= len; i += (size_t)LANES) {                                           \
                vec x;                                                                                       \
                memcpy(&x, p + i, sizeof x);                                                                 \
                acc0 = CSRT_VMAX(acc0, x);                                                                   \
            }                                                                                                \
            acc0 = CSRT_VMAX(CSRT_VMAX(acc0, acc1), CSRT_VMAX(acc2, acc3));                                  \
            for (int32_t l = 0; l < LANES; l++) if (acc0[l] > m) m = acc0[l];                                \
            for (; i < len; i++) {                                                                           \
                T x = p[i];                                                                                  \
                if (x > m) m = x;                                                                            \
            }                                                                                                \
            if (m == 0)                                                                                      \
                for (size_t k = start; k < len; k++) if (p[k] == 0) return p[k];                             \
            return m;                                                                                        \
        }                                                                                                    \
    }

#if defined(__x86_64__)
__attribute__((target("avx2"), noinline)) static
LINQ_MIN_MAX_FLOAT(linq_min_max_f64_avx2, double, int64_t, 4)
__attribute__((target("avx512f,avx512bw"), noinline)) static
LINQ_MIN_MAX_FLOAT(linq_min_max_f64_avx512, double, int64_t, 8)
__attribute__((target("avx2"), noinline)) static
LINQ_MIN_MAX_FLOAT(linq_min_max_f32_avx2, float, int32_t, 8)
__attribute__((target("avx512f,avx512bw"), noinline)) static
LINQ_MIN_MAX_FLOAT(linq_min_max_f32_avx512, float, int32_t, 16)
#if defined(__AVX2__)
static inline LINQ_MIN_MAX_FLOAT(linq_min_max_f64_base, double, int64_t, 4)
static inline LINQ_MIN_MAX_FLOAT(linq_min_max_f32_base, float, int32_t, 8)
#else
static inline LINQ_MIN_MAX_FLOAT(linq_min_max_f64_base, double, int64_t, 2)
static inline LINQ_MIN_MAX_FLOAT(linq_min_max_f32_base, float, int32_t, 4)
#endif

__attribute__((noinline))
static double linq_min_max_f64_wide(const double* p, int32_t length, int32_t max, int32_t all_nan_first) {
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return linq_min_max_f64_avx512(p, length, max, all_nan_first);
    if (isa & CSRT_X86_ISA_AVX2) return linq_min_max_f64_avx2(p, length, max, all_nan_first);
    return linq_min_max_f64_base(p, length, max, all_nan_first);
}

__attribute__((noinline))
static float linq_min_max_f32_wide(const float* p, int32_t length, int32_t max, int32_t all_nan_first) {
    int32_t isa = csrt_x86_isa_fast();
    if (isa & CSRT_X86_ISA_AVX512) return linq_min_max_f32_avx512(p, length, max, all_nan_first);
    if (isa & CSRT_X86_ISA_AVX2) return linq_min_max_f32_avx2(p, length, max, all_nan_first);
    return linq_min_max_f32_base(p, length, max, all_nan_first);
}

double csrt_linq_min_max_f64(const double* p, int32_t length, int32_t max, int32_t all_nan_first) {
    if (__builtin_expect(length >= 32, 0))
        return linq_min_max_f64_wide(p, length, max, all_nan_first);
    return linq_min_max_f64_base(p, length, max, all_nan_first);
}

float csrt_linq_min_max_f32(const float* p, int32_t length, int32_t max, int32_t all_nan_first) {
    if (__builtin_expect(length >= 128, 0))
        return linq_min_max_f32_wide(p, length, max, all_nan_first);
    return linq_min_max_f32_base(p, length, max, all_nan_first);
}
#elif defined(__AVX__)
LINQ_MIN_MAX_FLOAT(csrt_linq_min_max_f64, double, int64_t, 4)
LINQ_MIN_MAX_FLOAT(csrt_linq_min_max_f32, float, int32_t, 8)
#else
LINQ_MIN_MAX_FLOAT(csrt_linq_min_max_f64, double, int64_t, 2)
LINQ_MIN_MAX_FLOAT(csrt_linq_min_max_f32, float, int32_t, 4)
#endif
#undef CSRT_VMAX
#undef CSRT_VMIN
