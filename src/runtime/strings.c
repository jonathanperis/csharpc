// csrt strings: the string primitives the C runtime itself needs (ordinal comparison for
// string.Compare(..., StringComparison.Ordinal) in bclmisc.c, hashing for records and dictionaries).
// The System.String / System.Char / StringBuilder library surface lives in the C# corelib and upstream IL.
#include "csrt.h"

#include <stdlib.h>
#include <string.h>

#if defined(__x86_64__) || defined(_M_X64)
#include <immintrin.h>
#elif defined(__aarch64__)
#include <arm_neon.h>
#elif defined(__wasm_simd128__)
#include <wasm_simd128.h>
#endif

#ifdef _WIN32
int rand_s(unsigned int* value);
#elif defined(__ANDROID__)
// bionic declares arc4random_buf() in <stdlib.h> on every Android API level (unlike getentropy, which requires API 28+).
#elif defined(__APPLE__) || defined(__linux__) || defined(__wasi__)
#include <sys/random.h>
#else
#include <unistd.h>
#endif

int32_t csrt_string_compare_ordinal(csrt_String* a, csrt_String* b) {
    if (a == b) return 0;
    if (!a) return -1;
    if (!b) return 1;
    int32_t n = a->length < b->length ? a->length : b->length;
    for (int32_t i = 0; i < n; i++)
        if (a->chars[i] != b->chars[i]) return (int32_t)a->chars[i] - (int32_t)b->chars[i];
    return a->length - b->length;
}

/// Bytes from the OS's cryptographically secure random number generator. A failing generator stops the program: carrying on with a predictable value would hand
/// an attacker the seed of every string hash (hash flooding).
void csrt_os_random(void* buffer, size_t count) {
    uint8_t* bytes = buffer;
#ifdef _WIN32
    for (size_t i = 0; i < count; ) {
        unsigned int value = 0;
        if (rand_s(&value) != 0) abort();
        size_t chunk = count - i < sizeof(value) ? count - i : sizeof(value);
        memcpy(bytes + i, &value, chunk);
        i += chunk;
    }
#elif defined(__APPLE__) || defined(__ANDROID__)
    // Apple (pal_random.c, HAVE_ARC4RANDOM_BUF) and Android bionic both provide arc4random_buf() backed by
    // kernel CSPRNG entropy across all API levels (avoiding bionic's API-28 floor on getentropy() and the
    // per-call syscall overhead on macOS).
    arc4random_buf(bytes, count);
#else
    while (count > 0) {
        size_t n = count > 256 ? 256 : count; // getentropy's limit
        if (getentropy(bytes, n) != 0) abort();
        bytes += n;
        count -= n;
    }
#endif
}

// ---- Marvin, as in .NET: string.GetHashCode is Marvin seeded with a per-process random value --------------------------------------------
// (Hash tables keyed by program input would otherwise be open to hash flooding. Dictionary<string, T> and HashSet<string> start with the
// corelib's fast non-randomized comparer, as in .NET, and switch to this hash after many collisions.) The seed is drawn once, in csrt_init.
static uint32_t s_marvin_p0, s_marvin_p1;

void csrt_string_hash_init(void) {
    uint32_t seed[2] = {0, 0};
    while (seed[0] == 0 && seed[1] == 0) csrt_os_random(seed, sizeof seed);
    s_marvin_p0 = seed[0];
    s_marvin_p1 = seed[1];
}

static inline uint32_t rotl32(uint32_t v, int n) { return (v << n) | (v >> (32 - n)); }

static inline void marvin_block(uint32_t* rp0, uint32_t* rp1) {
    uint32_t p0 = *rp0, p1 = *rp1;
    p1 ^= p0; p0 = rotl32(p0, 20);
    p0 += p1; p1 = rotl32(p1, 9);
    p1 ^= p0; p0 = rotl32(p0, 27);
    p0 += p1; p1 = rotl32(p1, 19);
    *rp0 = p0;
    *rp1 = p1;
}

uint64_t csrt_string_hash_seed(void) {
    return ((uint64_t)s_marvin_p1 << 32) | s_marvin_p0;
}

static inline int32_t marvin_hash_bytes(const uint8_t* p, uint32_t count) {
    uint32_t p0 = s_marvin_p0, p1 = s_marvin_p1;
    uint32_t v;
    while (count >= 8) {
        memcpy(&v, p, 4); p0 += v; marvin_block(&p0, &p1);
        memcpy(&v, p + 4, 4); p0 += v; marvin_block(&p0, &p1);
        p += 8;
        count -= 8;
    }
    if (count >= 4) {
        memcpy(&v, p, 4); p0 += v; marvin_block(&p0, &p1);
        p += 4;
        count -= 4;
    }
    uint32_t last = 0x80u; // the end marker, after the last char (if one is left)
    if (count == 2) {
        uint16_t two;
        memcpy(&two, p, 2);
        last = 0x80u << 16 | two;
    }
    p0 += last;
    marvin_block(&p0, &p1);
    marvin_block(&p0, &p1);
    return (int32_t)(p1 ^ p0);
}

int32_t csrt_string_hash_chars(const uint16_t* chars, int32_t length) {
    return marvin_hash_bytes((const uint8_t*)chars, length > 0 ? (uint32_t)length * 2u : 0u);
}

int32_t csrt_string_get_hash_code(csrt_String* s) {
    if (!s) { csrt_throw_null_reference(); return 0; }
    return marvin_hash_bytes((const uint8_t*)s->chars, (uint32_t)s->length * 2u);
}

// ---- ASCII narrow/widen fast paths (System.Text.Ascii.NarrowUtf16ToAscii / WidenAsciiToUtf16) ----
// Keep short strings (< 16) and non-ASCII tails off the runtime ISA dispatch path.

#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
static inline size_t narrow_utf16_to_ascii_scalar(const uint16_t* src, uint8_t* dst, size_t i, size_t count) {
    for (; i < count; i++) {
        uint16_t ch;
        memcpy(&ch, src + i, 2);
        if (ch > 0x7Fu) break;
        dst[i] = (uint8_t)ch;
    }
    return i;
}

static inline size_t widen_ascii_to_utf16_scalar(const uint8_t* src, uint16_t* dst, size_t i, size_t count) {
    for (; i < count; i++) {
        uint8_t b = src[i];
        if (b > 0x7Fu) break;
        uint16_t ch = b;
        memcpy(dst + i, &ch, 2);
    }
    return i;
}

__attribute__((target("avx512f,avx512bw,avx512vl"), noinline))
static size_t narrow_utf16_to_ascii_avx512(const uint16_t* src, uint8_t* dst, size_t count) {
    const __m512i mask512 = _mm512_set1_epi16((short)0xFF80);
    size_t i = 0;
    while (count - i >= 64) {
        __m512i a = _mm512_loadu_si512((const void*)(src + i));
        __m512i b = _mm512_loadu_si512((const void*)(src + i + 32));
        if (_mm512_test_epi16_mask(_mm512_or_si512(a, b), mask512) != 0)
            return narrow_utf16_to_ascii_scalar(src, dst, i, count);
        _mm256_storeu_si256((__m256i*)(dst + i), _mm512_cvtepi16_epi8(a));
        _mm256_storeu_si256((__m256i*)(dst + i + 32), _mm512_cvtepi16_epi8(b));
        i += 64;
    }
    const __m256i mask256 = _mm256_set1_epi16((short)0xFF80);
    if (count - i >= 32) {
        __m256i a = _mm256_loadu_si256((const __m256i*)(src + i));
        __m256i b = _mm256_loadu_si256((const __m256i*)(src + i + 16));
        if (!_mm256_testz_si256(_mm256_or_si256(a, b), mask256))
            return narrow_utf16_to_ascii_scalar(src, dst, i, count);
        _mm256_storeu_si256((__m256i*)(dst + i), _mm256_permute4x64_epi64(_mm256_packus_epi16(a, b), 0xD8));
        i += 32;
    }
    if (count - i >= 16) {
        __m256i a = _mm256_loadu_si256((const __m256i*)(src + i));
        if (!_mm256_testz_si256(a, mask256))
            return narrow_utf16_to_ascii_scalar(src, dst, i, count);
        _mm_storeu_si128((__m128i*)(dst + i), _mm256_cvtepi16_epi8(a));
        i += 16;
    }
    return narrow_utf16_to_ascii_scalar(src, dst, i, count);
}

__attribute__((target("avx2"), noinline))
static size_t narrow_utf16_to_ascii_avx2(const uint16_t* src, uint8_t* dst, size_t count) {
    const __m256i mask256 = _mm256_set1_epi16((short)0xFF80);
    size_t i = 0;
    while (count - i >= 32) {
        __m256i a = _mm256_loadu_si256((const __m256i*)(src + i));
        __m256i b = _mm256_loadu_si256((const __m256i*)(src + i + 16));
        if (!_mm256_testz_si256(_mm256_or_si256(a, b), mask256))
            return narrow_utf16_to_ascii_scalar(src, dst, i, count);
        _mm256_storeu_si256((__m256i*)(dst + i), _mm256_permute4x64_epi64(_mm256_packus_epi16(a, b), 0xD8));
        i += 32;
    }
    if (count - i >= 16) {
        __m128i a = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i b = _mm_loadu_si128((const __m128i*)(src + i + 8));
        if (!_mm_testz_si128(_mm_or_si128(a, b), _mm256_castsi256_si128(mask256)))
            return narrow_utf16_to_ascii_scalar(src, dst, i, count);
        _mm_storeu_si128((__m128i*)(dst + i), _mm_packus_epi16(a, b));
        i += 16;
    }
    return narrow_utf16_to_ascii_scalar(src, dst, i, count);
}

__attribute__((target("avx512f,avx512bw,avx512vl"), noinline))
static size_t widen_ascii_to_utf16_avx512(const uint8_t* src, uint16_t* dst, size_t count) {
    size_t i = 0;
    while (count - i >= 32) {
        __m256i v = _mm256_loadu_si256((const __m256i*)(src + i));
        if (_mm256_movemask_epi8(v) != 0)
            return widen_ascii_to_utf16_scalar(src, dst, i, count);
        _mm512_storeu_si512((void*)(dst + i), _mm512_cvtepu8_epi16(v));
        i += 32;
    }
    if (count - i >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        if (_mm_movemask_epi8(v) != 0)
            return widen_ascii_to_utf16_scalar(src, dst, i, count);
        _mm256_storeu_si256((__m256i*)(dst + i), _mm256_cvtepu8_epi16(v));
        i += 16;
    }
    return widen_ascii_to_utf16_scalar(src, dst, i, count);
}

__attribute__((target("avx2"), noinline))
static size_t widen_ascii_to_utf16_avx2(const uint8_t* src, uint16_t* dst, size_t count) {
    size_t i = 0;
    while (count - i >= 32) {
        __m256i v = _mm256_loadu_si256((const __m256i*)(src + i));
        if (_mm256_movemask_epi8(v) != 0)
            return widen_ascii_to_utf16_scalar(src, dst, i, count);
        _mm256_storeu_si256((__m256i*)(dst + i), _mm256_cvtepu8_epi16(_mm256_castsi256_si128(v)));
        _mm256_storeu_si256((__m256i*)(dst + i + 16), _mm256_cvtepu8_epi16(_mm256_extracti128_si256(v, 1)));
        i += 32;
    }
    if (count - i >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        if (_mm_movemask_epi8(v) != 0)
            return widen_ascii_to_utf16_scalar(src, dst, i, count);
        _mm256_storeu_si256((__m256i*)(dst + i), _mm256_cvtepu8_epi16(v));
        i += 16;
    }
    return widen_ascii_to_utf16_scalar(src, dst, i, count);
}
#endif

size_t csrt_narrow_utf16_to_ascii(const uint16_t* src, uint8_t* dst, size_t count) {
    size_t i = 0;
    if (count >= 16) {
#if defined(__x86_64__) || defined(_M_X64)
#if defined(__clang__) || defined(__GNUC__)
        if (count >= 32) {
            int32_t isa = csrt_x86_isa_fast();
            if (count >= 64 && (isa & CSRT_X86_ISA_AVX512))
                return narrow_utf16_to_ascii_avx512(src, dst, count);
            if (isa & CSRT_X86_ISA_AVX2)
                return narrow_utf16_to_ascii_avx2(src, dst, count);
        }
#endif
        const __m128i mask = _mm_set1_epi16((short)0xFF80);
#ifndef __SSE4_1__
        const __m128i zero = _mm_setzero_si128();
#endif
        while (count - i >= 16) {
            __m128i a = _mm_loadu_si128((const __m128i*)(src + i));
            __m128i b = _mm_loadu_si128((const __m128i*)(src + i + 8));
            __m128i comb = _mm_or_si128(a, b);
#ifdef __SSE4_1__
            if (!_mm_testz_si128(comb, mask)) break;
#else
            if (_mm_movemask_epi8(_mm_cmpeq_epi16(_mm_and_si128(comb, mask), zero)) != 0xFFFF) break;
#endif
            _mm_storeu_si128((__m128i*)(dst + i), _mm_packus_epi16(a, b));
            i += 16;
        }
#elif defined(__aarch64__)
        while (count - i >= 16) {
            uint16x8_t a = vld1q_u16(src + i);
            uint16x8_t b = vld1q_u16(src + i + 8);
            if (vmaxvq_u16(vorrq_u16(a, b)) > 0x7Fu) break;
            vst1q_u8(dst + i, vcombine_u8(vmovn_u16(a), vmovn_u16(b)));
            i += 16;
        }
#elif defined(__wasm_simd128__)
        const v128_t mask = wasm_u16x8_splat(0xFF80u);
        while (count - i >= 16) {
            v128_t a = wasm_v128_load(src + i);
            v128_t b = wasm_v128_load(src + i + 8);
            if (wasm_v128_any_true(wasm_v128_and(wasm_v128_or(a, b), mask))) break;
            wasm_v128_store(dst + i, wasm_u8x16_narrow_i16x8(a, b));
            i += 16;
        }
#endif
    }
    for (; i < count; i++) {
        uint16_t ch;
        memcpy(&ch, src + i, 2);
        if (ch > 0x7Fu) break;
        dst[i] = (uint8_t)ch;
    }
    return i;
}

size_t csrt_widen_ascii_to_utf16(const uint8_t* src, uint16_t* dst, size_t count) {
    size_t i = 0;
    if (count >= 16) {
#if defined(__x86_64__) || defined(_M_X64)
#if defined(__clang__) || defined(__GNUC__)
        if (count >= 32) {
            int32_t isa = csrt_x86_isa_fast();
            if (isa & CSRT_X86_ISA_AVX512)
                return widen_ascii_to_utf16_avx512(src, dst, count);
            if (isa & CSRT_X86_ISA_AVX2)
                return widen_ascii_to_utf16_avx2(src, dst, count);
        }
#endif
        const __m128i zero = _mm_setzero_si128();
        while (count - i >= 16) {
            __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
            if (_mm_movemask_epi8(v) != 0) break;
            _mm_storeu_si128((__m128i*)(dst + i), _mm_unpacklo_epi8(v, zero));
            _mm_storeu_si128((__m128i*)(dst + i + 8), _mm_unpackhi_epi8(v, zero));
            i += 16;
        }
#elif defined(__aarch64__)
        while (count - i >= 16) {
            uint8x16_t v = vld1q_u8(src + i);
            if (vmaxvq_u8(v) > 0x7Fu) break;
            vst1q_u16(dst + i, vmovl_u8(vget_low_u8(v)));
            vst1q_u16(dst + i + 8, vmovl_u8(vget_high_u8(v)));
            i += 16;
        }
#elif defined(__wasm_simd128__)
        while (count - i >= 16) {
            v128_t v = wasm_v128_load(src + i);
            if (wasm_i8x16_bitmask(v) != 0) break;
            wasm_v128_store(dst + i, wasm_u16x8_extend_low_u8x16(v));
            wasm_v128_store(dst + i + 8, wasm_u16x8_extend_high_u8x16(v));
            i += 16;
        }
#endif
    }
    for (; i < count; i++) {
        uint8_t b = src[i];
        if (b > 0x7Fu) break;
        uint16_t ch = b;
        memcpy(dst + i, &ch, 2);
    }
    return i;
}
