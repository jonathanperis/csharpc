// csrt hex encoding/decoding: runtime-dispatched SIMD kernels behind System.HexConverter
// (ModuleCodeGen.Il.cs TryEmitHexSimdStub). Byte-identical semantics with .NET 11, including
// exact charsProcessed/bytesProcessed index reporting on invalid input and unaligned safety
// for odd-aligned MemoryMarshal.Cast<byte, char> spans.
#include "csrt.h"

#include <stdint.h>
#include <string.h>

#if defined(__x86_64__)
#include <immintrin.h>
#endif

#if defined(__aarch64__)
#include <arm_neon.h>
#endif

#if defined(__wasm_simd128__)
#include <wasm_simd128.h>
#endif

static const uint8_t k_hex_upper[16] = "0123456789ABCDEF";
static const uint8_t k_hex_lower[16] = "0123456789abcdef";

static inline int32_t hex_nibble(uint32_t c) {
    uint32_t d = c - '0';
    if (d <= 9u) return (int32_t)d;
    uint32_t a = (c | 0x20u) - 'a';
    if (a <= 5u) return (int32_t)(a + 10u);
    return -1;
}

static inline void hex_encode_u8_scalar(const uint8_t* src, size_t i, size_t n, uint8_t* dst, const uint8_t* lut) {
    for (; i < n; i++) {
        uint8_t b = src[i];
        dst[2 * i] = lut[b >> 4];
        dst[2 * i + 1] = lut[b & 0x0F];
    }
}

static inline void hex_encode_u16_scalar(const uint8_t* src, size_t i, size_t n, uint8_t* dst, const uint8_t* lut) {
    for (; i < n; i++) {
        uint8_t b = src[i];
        uint16_t hi = lut[b >> 4];
        uint16_t lo = lut[b & 0x0F];
        memcpy(dst + 4 * i, &hi, 2);
        memcpy(dst + 4 * i + 2, &lo, 2);
    }
}

static inline int32_t hex_decode_u8_scalar(const uint8_t* src, size_t i, size_t n, uint8_t* dst, int32_t* processed) {
    for (; n - i >= 2; i += 2) {
        int32_t hi = hex_nibble(src[i]);
        int32_t lo = hex_nibble(src[i + 1]);
        // Match .NET 11 HexConverter: when both chars in a pair are invalid, processed reports i + 1.
        if ((hi | lo) < 0) {
            *processed = (int32_t)(i + (lo < 0 ? 1u : 0u));
            return 0;
        }
        dst[i >> 1] = (uint8_t)((hi << 4) | lo);
    }
    *processed = (int32_t)i;
    return 1;
}

static inline int32_t hex_decode_u16_scalar(const uint8_t* src, size_t i, size_t n, uint8_t* dst, int32_t* processed) {
    for (; n - i >= 2; i += 2) {
        uint16_t c0, c1;
        memcpy(&c0, src + 2 * i, 2);
        memcpy(&c1, src + 2 * (i + 1), 2);
        int32_t hi = hex_nibble(c0);
        int32_t lo = hex_nibble(c1);
        // Match .NET 11 HexConverter: when both chars in a pair are invalid, processed reports i + 1.
        if ((hi | lo) < 0) {
            *processed = (int32_t)(i + (lo < 0 ? 1u : 0u));
            return 0;
        }
        dst[i >> 1] = (uint8_t)((hi << 4) | lo);
    }
    *processed = (int32_t)i;
    return 1;
}

#if defined(__x86_64__)
__attribute__((target("avx2"), noinline))
static void hex_encode_u8_avx2(const uint8_t* src, size_t n, uint8_t* dst, const uint8_t* lut_bytes) {
    const __m128i lut128 = _mm_loadu_si128((const __m128i*)lut_bytes);
    const __m256i lut = _mm256_broadcastsi128_si256(lut128);
    const __m256i mask0f = _mm256_set1_epi8(0x0F);
    size_t i = 0;
    for (; n - i >= 32; i += 32) {
        __m256i v = _mm256_loadu_si256((const __m256i*)(src + i));
        __m256i hi = _mm256_and_si256(_mm256_srli_epi16(v, 4), mask0f);
        __m256i lo = _mm256_and_si256(v, mask0f);
        __m256i h = _mm256_shuffle_epi8(lut, hi);
        __m256i l = _mm256_shuffle_epi8(lut, lo);
        __m256i u_lo = _mm256_unpacklo_epi8(h, l);
        __m256i u_hi = _mm256_unpackhi_epi8(h, l);
        __m256i out0 = _mm256_permute2x128_si256(u_lo, u_hi, 0x20);
        __m256i out1 = _mm256_permute2x128_si256(u_lo, u_hi, 0x31);
        _mm256_storeu_si256((__m256i*)(dst + 2 * i), out0);
        _mm256_storeu_si256((__m256i*)(dst + 2 * i + 32), out1);
    }
    if (n - i >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i m = _mm_set1_epi8(0x0F);
        __m128i h = _mm_shuffle_epi8(lut128, _mm_and_si128(_mm_srli_epi16(v, 4), m));
        __m128i l = _mm_shuffle_epi8(lut128, _mm_and_si128(v, m));
        _mm_storeu_si128((__m128i*)(dst + 2 * i), _mm_unpacklo_epi8(h, l));
        _mm_storeu_si128((__m128i*)(dst + 2 * i + 16), _mm_unpackhi_epi8(h, l));
        i += 16;
    }
    hex_encode_u8_scalar(src, i, n, dst, lut_bytes);
}

__attribute__((target("avx2"), noinline))
static void hex_encode_u16_avx2(const uint8_t* src, size_t n, uint8_t* dst, const uint8_t* lut_bytes) {
    const __m128i lut128 = _mm_loadu_si128((const __m128i*)lut_bytes);
    const __m256i lut = _mm256_broadcastsi128_si256(lut128);
    const __m256i mask0f = _mm256_set1_epi8(0x0F);
    size_t i = 0;
    for (; n - i >= 32; i += 32) {
        __m256i v = _mm256_loadu_si256((const __m256i*)(src + i));
        __m256i hi = _mm256_and_si256(_mm256_srli_epi16(v, 4), mask0f);
        __m256i lo = _mm256_and_si256(v, mask0f);
        __m256i h = _mm256_shuffle_epi8(lut, hi);
        __m256i l = _mm256_shuffle_epi8(lut, lo);
        __m256i u_lo = _mm256_unpacklo_epi8(h, l);
        __m256i u_hi = _mm256_unpackhi_epi8(h, l);
        __m256i out0 = _mm256_permute2x128_si256(u_lo, u_hi, 0x20);
        __m256i out1 = _mm256_permute2x128_si256(u_lo, u_hi, 0x31);
        _mm256_storeu_si256((__m256i*)(dst + 4 * i), _mm256_cvtepu8_epi16(_mm256_castsi256_si128(out0)));
        _mm256_storeu_si256((__m256i*)(dst + 4 * i + 32), _mm256_cvtepu8_epi16(_mm256_extracti128_si256(out0, 1)));
        _mm256_storeu_si256((__m256i*)(dst + 4 * i + 64), _mm256_cvtepu8_epi16(_mm256_castsi256_si128(out1)));
        _mm256_storeu_si256((__m256i*)(dst + 4 * i + 96), _mm256_cvtepu8_epi16(_mm256_extracti128_si256(out1, 1)));
    }
    if (n - i >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i m = _mm_set1_epi8(0x0F);
        __m128i h = _mm_shuffle_epi8(lut128, _mm_and_si128(_mm_srli_epi16(v, 4), m));
        __m128i l = _mm_shuffle_epi8(lut128, _mm_and_si128(v, m));
        __m128i out0 = _mm_unpacklo_epi8(h, l);
        __m128i out1 = _mm_unpackhi_epi8(h, l);
        _mm256_storeu_si256((__m256i*)(dst + 4 * i), _mm256_cvtepu8_epi16(out0));
        _mm256_storeu_si256((__m256i*)(dst + 4 * i + 32), _mm256_cvtepu8_epi16(out1));
        i += 16;
    }
    hex_encode_u16_scalar(src, i, n, dst, lut_bytes);
}

__attribute__((target("avx2"), noinline))
static int32_t hex_decode_u8_avx2(const uint8_t* src, size_t n, uint8_t* dst, int32_t* processed) {
    const __m256i zero = _mm256_setzero_si256();
    const __m256i ch0 = _mm256_set1_epi8('0');
    const __m256i cha = _mm256_set1_epi8('a');
    const __m256i nine = _mm256_set1_epi8(9);
    const __m256i five = _mm256_set1_epi8(5);
    const __m256i ten = _mm256_set1_epi8(10);
    const __m256i case_bit = _mm256_set1_epi8(0x20);
    const __m256i pack_mul = _mm256_set1_epi16(0x0110);
    size_t i = 0;
    for (; n - i >= 32; i += 32) {
        __m256i v = _mm256_loadu_si256((const __m256i*)(src + i));
        __m256i d = _mm256_sub_epi8(v, ch0);
        __m256i is_d = _mm256_cmpeq_epi8(_mm256_subs_epu8(d, nine), zero);
        __m256i a = _mm256_sub_epi8(_mm256_or_si256(v, case_bit), cha);
        __m256i is_a = _mm256_cmpeq_epi8(_mm256_subs_epu8(a, five), zero);
        __m256i valid = _mm256_or_si256(is_d, is_a);
        if (__builtin_expect(_mm256_movemask_epi8(valid) != -1, 0)) break;
        __m256i nib = _mm256_or_si256(_mm256_and_si256(is_d, d), _mm256_and_si256(is_a, _mm256_add_epi8(a, ten)));
        __m256i paired = _mm256_maddubs_epi16(nib, pack_mul);
        __m256i packed = _mm256_permute4x64_epi64(_mm256_packus_epi16(paired, paired), 0xD8);
        _mm_storeu_si128((__m128i*)(dst + (i >> 1)), _mm256_castsi256_si128(packed));
    }
    if (n - i >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i z = _mm256_castsi256_si128(zero);
        __m128i c0 = _mm256_castsi256_si128(ch0);
        __m128i ca = _mm256_castsi256_si128(cha);
        __m128i n9 = _mm256_castsi256_si128(nine);
        __m128i n5 = _mm256_castsi256_si128(five);
        __m128i n10 = _mm256_castsi256_si128(ten);
        __m128i cb = _mm256_castsi256_si128(case_bit);
        __m128i pm = _mm256_castsi256_si128(pack_mul);
        __m128i d = _mm_sub_epi8(v, c0);
        __m128i is_d = _mm_cmpeq_epi8(_mm_subs_epu8(d, n9), z);
        __m128i a = _mm_sub_epi8(_mm_or_si128(v, cb), ca);
        __m128i is_a = _mm_cmpeq_epi8(_mm_subs_epu8(a, n5), z);
        __m128i valid = _mm_or_si128(is_d, is_a);
        if (__builtin_expect(_mm_movemask_epi8(valid) == 0xFFFF, 1)) {
            __m128i nib = _mm_or_si128(_mm_and_si128(is_d, d), _mm_and_si128(is_a, _mm_add_epi8(a, n10)));
            __m128i paired = _mm_maddubs_epi16(nib, pm);
            _mm_storel_epi64((__m128i*)(dst + (i >> 1)), _mm_packus_epi16(paired, paired));
            i += 16;
        }
    }
    return hex_decode_u8_scalar(src, i, n, dst, processed);
}

__attribute__((target("avx2"), noinline))
static int32_t hex_decode_u16_avx2(const uint8_t* src, size_t n, uint8_t* dst, int32_t* processed) {
    const __m256i zero = _mm256_setzero_si256();
    const __m256i hi_mask = _mm256_set1_epi16((short)0xFF00);
    const __m256i ch0 = _mm256_set1_epi8('0');
    const __m256i cha = _mm256_set1_epi8('a');
    const __m256i nine = _mm256_set1_epi8(9);
    const __m256i five = _mm256_set1_epi8(5);
    const __m256i ten = _mm256_set1_epi8(10);
    const __m256i case_bit = _mm256_set1_epi8(0x20);
    const __m256i pack_mul = _mm256_set1_epi16(0x0110);
    size_t i = 0;
    for (; n - i >= 32; i += 32) {
        __m256i v0 = _mm256_loadu_si256((const __m256i*)(src + 2 * i));
        __m256i v1 = _mm256_loadu_si256((const __m256i*)(src + 2 * i + 32));
        if (__builtin_expect(!_mm256_testz_si256(_mm256_or_si256(v0, v1), hi_mask), 0)) break;
        __m256i v = _mm256_permute4x64_epi64(_mm256_packus_epi16(v0, v1), 0xD8);
        __m256i d = _mm256_sub_epi8(v, ch0);
        __m256i is_d = _mm256_cmpeq_epi8(_mm256_subs_epu8(d, nine), zero);
        __m256i a = _mm256_sub_epi8(_mm256_or_si256(v, case_bit), cha);
        __m256i is_a = _mm256_cmpeq_epi8(_mm256_subs_epu8(a, five), zero);
        __m256i valid = _mm256_or_si256(is_d, is_a);
        if (__builtin_expect(_mm256_movemask_epi8(valid) != -1, 0)) break;
        __m256i nib = _mm256_or_si256(_mm256_and_si256(is_d, d), _mm256_and_si256(is_a, _mm256_add_epi8(a, ten)));
        __m256i paired = _mm256_maddubs_epi16(nib, pack_mul);
        __m256i packed = _mm256_permute4x64_epi64(_mm256_packus_epi16(paired, paired), 0xD8);
        _mm_storeu_si128((__m128i*)(dst + (i >> 1)), _mm256_castsi256_si128(packed));
    }
    if (n - i >= 16) {
        __m128i v0 = _mm_loadu_si128((const __m128i*)(src + 2 * i));
        __m128i v1 = _mm_loadu_si128((const __m128i*)(src + 2 * i + 16));
        __m128i z = _mm256_castsi256_si128(zero);
        __m128i hm = _mm256_castsi256_si128(hi_mask);
        if (__builtin_expect(_mm_testz_si128(_mm_or_si128(v0, v1), hm), 1)) {
            __m128i v = _mm_packus_epi16(v0, v1);
            __m128i c0 = _mm256_castsi256_si128(ch0);
            __m128i ca = _mm256_castsi256_si128(cha);
            __m128i n9 = _mm256_castsi256_si128(nine);
            __m128i n5 = _mm256_castsi256_si128(five);
            __m128i n10 = _mm256_castsi256_si128(ten);
            __m128i cb = _mm256_castsi256_si128(case_bit);
            __m128i pm = _mm256_castsi256_si128(pack_mul);
            __m128i d = _mm_sub_epi8(v, c0);
            __m128i is_d = _mm_cmpeq_epi8(_mm_subs_epu8(d, n9), z);
            __m128i a = _mm_sub_epi8(_mm_or_si128(v, cb), ca);
            __m128i is_a = _mm_cmpeq_epi8(_mm_subs_epu8(a, n5), z);
            __m128i valid = _mm_or_si128(is_d, is_a);
            if (__builtin_expect(_mm_movemask_epi8(valid) == 0xFFFF, 1)) {
                __m128i nib = _mm_or_si128(_mm_and_si128(is_d, d), _mm_and_si128(is_a, _mm_add_epi8(a, n10)));
                __m128i paired = _mm_maddubs_epi16(nib, pm);
                _mm_storel_epi64((__m128i*)(dst + (i >> 1)), _mm_packus_epi16(paired, paired));
                i += 16;
            }
        }
    }
    return hex_decode_u16_scalar(src, i, n, dst, processed);
}

__attribute__((target("ssse3"), noinline))
static void hex_encode_u8_ssse3(const uint8_t* src, size_t n, uint8_t* dst, const uint8_t* lut_bytes) {
    const __m128i lut = _mm_loadu_si128((const __m128i*)lut_bytes);
    const __m128i mask0f = _mm_set1_epi8(0x0F);
    size_t i = 0;
    for (; n - i >= 16; i += 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i h = _mm_shuffle_epi8(lut, _mm_and_si128(_mm_srli_epi16(v, 4), mask0f));
        __m128i l = _mm_shuffle_epi8(lut, _mm_and_si128(v, mask0f));
        _mm_storeu_si128((__m128i*)(dst + 2 * i), _mm_unpacklo_epi8(h, l));
        _mm_storeu_si128((__m128i*)(dst + 2 * i + 16), _mm_unpackhi_epi8(h, l));
    }
    hex_encode_u8_scalar(src, i, n, dst, lut_bytes);
}

__attribute__((target("ssse3"), noinline))
static void hex_encode_u16_ssse3(const uint8_t* src, size_t n, uint8_t* dst, const uint8_t* lut_bytes) {
    const __m128i lut = _mm_loadu_si128((const __m128i*)lut_bytes);
    const __m128i mask0f = _mm_set1_epi8(0x0F);
    const __m128i zero = _mm_setzero_si128();
    size_t i = 0;
    for (; n - i >= 16; i += 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i h = _mm_shuffle_epi8(lut, _mm_and_si128(_mm_srli_epi16(v, 4), mask0f));
        __m128i l = _mm_shuffle_epi8(lut, _mm_and_si128(v, mask0f));
        __m128i out0 = _mm_unpacklo_epi8(h, l);
        __m128i out1 = _mm_unpackhi_epi8(h, l);
        _mm_storeu_si128((__m128i*)(dst + 4 * i), _mm_unpacklo_epi8(out0, zero));
        _mm_storeu_si128((__m128i*)(dst + 4 * i + 16), _mm_unpackhi_epi8(out0, zero));
        _mm_storeu_si128((__m128i*)(dst + 4 * i + 32), _mm_unpacklo_epi8(out1, zero));
        _mm_storeu_si128((__m128i*)(dst + 4 * i + 48), _mm_unpackhi_epi8(out1, zero));
    }
    hex_encode_u16_scalar(src, i, n, dst, lut_bytes);
}

__attribute__((target("ssse3"), noinline))
static int32_t hex_decode_u8_ssse3(const uint8_t* src, size_t n, uint8_t* dst, int32_t* processed) {
    const __m128i zero = _mm_setzero_si128();
    const __m128i ch0 = _mm_set1_epi8('0');
    const __m128i cha = _mm_set1_epi8('a');
    const __m128i nine = _mm_set1_epi8(9);
    const __m128i five = _mm_set1_epi8(5);
    const __m128i ten = _mm_set1_epi8(10);
    const __m128i case_bit = _mm_set1_epi8(0x20);
    const __m128i pack_mul = _mm_set1_epi16(0x0110);
    size_t i = 0;
    for (; n - i >= 16; i += 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + i));
        __m128i d = _mm_sub_epi8(v, ch0);
        __m128i is_d = _mm_cmpeq_epi8(_mm_subs_epu8(d, nine), zero);
        __m128i a = _mm_sub_epi8(_mm_or_si128(v, case_bit), cha);
        __m128i is_a = _mm_cmpeq_epi8(_mm_subs_epu8(a, five), zero);
        __m128i valid = _mm_or_si128(is_d, is_a);
        if (__builtin_expect(_mm_movemask_epi8(valid) != 0xFFFF, 0)) break;
        __m128i nib = _mm_or_si128(_mm_and_si128(is_d, d), _mm_and_si128(is_a, _mm_add_epi8(a, ten)));
        __m128i paired = _mm_maddubs_epi16(nib, pack_mul);
        _mm_storel_epi64((__m128i*)(dst + (i >> 1)), _mm_packus_epi16(paired, paired));
    }
    return hex_decode_u8_scalar(src, i, n, dst, processed);
}

__attribute__((target("ssse3"), noinline))
static int32_t hex_decode_u16_ssse3(const uint8_t* src, size_t n, uint8_t* dst, int32_t* processed) {
    const __m128i zero = _mm_setzero_si128();
    const __m128i hi_mask = _mm_set1_epi16((short)0xFF00);
    const __m128i ch0 = _mm_set1_epi8('0');
    const __m128i cha = _mm_set1_epi8('a');
    const __m128i nine = _mm_set1_epi8(9);
    const __m128i five = _mm_set1_epi8(5);
    const __m128i ten = _mm_set1_epi8(10);
    const __m128i case_bit = _mm_set1_epi8(0x20);
    const __m128i pack_mul = _mm_set1_epi16(0x0110);
    size_t i = 0;
    for (; n - i >= 16; i += 16) {
        __m128i v0 = _mm_loadu_si128((const __m128i*)(src + 2 * i));
        __m128i v1 = _mm_loadu_si128((const __m128i*)(src + 2 * i + 16));
        __m128i bad_hi = _mm_and_si128(_mm_or_si128(v0, v1), hi_mask);
        if (__builtin_expect(_mm_movemask_epi8(_mm_cmpeq_epi8(bad_hi, zero)) != 0xFFFF, 0)) break;
        __m128i v = _mm_packus_epi16(v0, v1);
        __m128i d = _mm_sub_epi8(v, ch0);
        __m128i is_d = _mm_cmpeq_epi8(_mm_subs_epu8(d, nine), zero);
        __m128i a = _mm_sub_epi8(_mm_or_si128(v, case_bit), cha);
        __m128i is_a = _mm_cmpeq_epi8(_mm_subs_epu8(a, five), zero);
        __m128i valid = _mm_or_si128(is_d, is_a);
        if (__builtin_expect(_mm_movemask_epi8(valid) != 0xFFFF, 0)) break;
        __m128i nib = _mm_or_si128(_mm_and_si128(is_d, d), _mm_and_si128(is_a, _mm_add_epi8(a, ten)));
        __m128i paired = _mm_maddubs_epi16(nib, pack_mul);
        _mm_storel_epi64((__m128i*)(dst + (i >> 1)), _mm_packus_epi16(paired, paired));
    }
    return hex_decode_u16_scalar(src, i, n, dst, processed);
}
#endif

static inline void hex_encode_u8_base(const uint8_t* src, size_t n, uint8_t* dst, const uint8_t* lut_bytes) {
    size_t i = 0;
#if defined(__aarch64__)
    const uint8x16_t lut = vld1q_u8(lut_bytes);
    const uint8x16_t mask0f = vdupq_n_u8(0x0F);
    for (; n - i >= 16; i += 16) {
        uint8x16_t v = vld1q_u8(src + i);
        uint8x16_t h = vqtbl1q_u8(lut, vshrq_n_u8(v, 4));
        uint8x16_t l = vqtbl1q_u8(lut, vandq_u8(v, mask0f));
        vst1q_u8(dst + 2 * i, vzip1q_u8(h, l));
        vst1q_u8(dst + 2 * i + 16, vzip2q_u8(h, l));
    }
#elif defined(__wasm_simd128__)
    const v128_t lut = wasm_v128_load(lut_bytes);
    const v128_t mask0f = wasm_i8x16_splat(0x0F);
    for (; n - i >= 16; i += 16) {
        v128_t v = wasm_v128_load(src + i);
        v128_t h = wasm_i8x16_swizzle(lut, wasm_u8x16_shr(v, 4));
        v128_t l = wasm_i8x16_swizzle(lut, wasm_v128_and(v, mask0f));
        v128_t out0 = wasm_i8x16_shuffle(h, l, 0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23);
        v128_t out1 = wasm_i8x16_shuffle(h, l, 8, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31);
        wasm_v128_store(dst + 2 * i, out0);
        wasm_v128_store(dst + 2 * i + 16, out1);
    }
#endif
    hex_encode_u8_scalar(src, i, n, dst, lut_bytes);
}

static inline void hex_encode_u16_base(const uint8_t* src, size_t n, uint8_t* dst, const uint8_t* lut_bytes) {
    size_t i = 0;
#if defined(__aarch64__)
    const uint8x16_t lut = vld1q_u8(lut_bytes);
    const uint8x16_t mask0f = vdupq_n_u8(0x0F);
    for (; n - i >= 16; i += 16) {
        uint8x16_t v = vld1q_u8(src + i);
        uint8x16_t h = vqtbl1q_u8(lut, vshrq_n_u8(v, 4));
        uint8x16_t l = vqtbl1q_u8(lut, vandq_u8(v, mask0f));
        uint8x16_t out0 = vzip1q_u8(h, l);
        uint8x16_t out1 = vzip2q_u8(h, l);
        vst1q_u16((uint16_t*)(dst + 4 * i), vmovl_u8(vget_low_u8(out0)));
        vst1q_u16((uint16_t*)(dst + 4 * i + 16), vmovl_high_u8(out0));
        vst1q_u16((uint16_t*)(dst + 4 * i + 32), vmovl_u8(vget_low_u8(out1)));
        vst1q_u16((uint16_t*)(dst + 4 * i + 48), vmovl_high_u8(out1));
    }
#elif defined(__wasm_simd128__)
    const v128_t lut = wasm_v128_load(lut_bytes);
    const v128_t mask0f = wasm_i8x16_splat(0x0F);
    for (; n - i >= 16; i += 16) {
        v128_t v = wasm_v128_load(src + i);
        v128_t h = wasm_i8x16_swizzle(lut, wasm_u8x16_shr(v, 4));
        v128_t l = wasm_i8x16_swizzle(lut, wasm_v128_and(v, mask0f));
        v128_t out0 = wasm_i8x16_shuffle(h, l, 0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23);
        v128_t out1 = wasm_i8x16_shuffle(h, l, 8, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31);
        wasm_v128_store(dst + 4 * i, wasm_u16x8_extend_low_u8x16(out0));
        wasm_v128_store(dst + 4 * i + 16, wasm_u16x8_extend_high_u8x16(out0));
        wasm_v128_store(dst + 4 * i + 32, wasm_u16x8_extend_low_u8x16(out1));
        wasm_v128_store(dst + 4 * i + 48, wasm_u16x8_extend_high_u8x16(out1));
    }
#endif
    hex_encode_u16_scalar(src, i, n, dst, lut_bytes);
}

static inline int32_t hex_decode_u8_base(const uint8_t* src, size_t n, uint8_t* dst, int32_t* processed) {
    size_t i = 0;
#if defined(__aarch64__)
    const uint8x16_t zero = vdupq_n_u8(0);
    const uint8x16_t ch0 = vdupq_n_u8('0');
    const uint8x16_t cha = vdupq_n_u8('a');
    const uint8x16_t nine = vdupq_n_u8(9);
    const uint8x16_t five = vdupq_n_u8(5);
    const uint8x16_t ten = vdupq_n_u8(10);
    const uint8x16_t case_bit = vdupq_n_u8(0x20);
    for (; n - i >= 32; i += 32) {
        uint8x16x2_t pair = vld2q_u8(src + i);
        uint8x16_t d0 = vsubq_u8(pair.val[0], ch0);
        uint8x16_t is_d0 = vceqq_u8(vqsubq_u8(d0, nine), zero);
        uint8x16_t a0 = vsubq_u8(vorrq_u8(pair.val[0], case_bit), cha);
        uint8x16_t is_a0 = vceqq_u8(vqsubq_u8(a0, five), zero);
        uint8x16_t d1 = vsubq_u8(pair.val[1], ch0);
        uint8x16_t is_d1 = vceqq_u8(vqsubq_u8(d1, nine), zero);
        uint8x16_t a1 = vsubq_u8(vorrq_u8(pair.val[1], case_bit), cha);
        uint8x16_t is_a1 = vceqq_u8(vqsubq_u8(a1, five), zero);
        uint8x16_t valid = vandq_u8(vorrq_u8(is_d0, is_a0), vorrq_u8(is_d1, is_a1));
        if (__builtin_expect(vminvq_u8(valid) == 0, 0)) break;
        uint8x16_t n0 = vorrq_u8(vandq_u8(is_d0, d0), vandq_u8(is_a0, vaddq_u8(a0, ten)));
        uint8x16_t n1 = vorrq_u8(vandq_u8(is_d1, d1), vandq_u8(is_a1, vaddq_u8(a1, ten)));
        vst1q_u8(dst + (i >> 1), vorrq_u8(vshlq_n_u8(n0, 4), n1));
    }
#elif defined(__wasm_simd128__)
    const v128_t zero = wasm_i8x16_splat(0);
    const v128_t ch0 = wasm_i8x16_splat('0');
    const v128_t cha = wasm_i8x16_splat('a');
    const v128_t nine = wasm_i8x16_splat(9);
    const v128_t five = wasm_i8x16_splat(5);
    const v128_t ten = wasm_i8x16_splat(10);
    const v128_t case_bit = wasm_i8x16_splat(0x20);
    for (; n - i >= 32; i += 32) {
        v128_t v0 = wasm_v128_load(src + i);
        v128_t v1 = wasm_v128_load(src + i + 16);
        v128_t d0 = wasm_i8x16_sub(v0, ch0);
        v128_t is_d0 = wasm_i8x16_eq(wasm_u8x16_sub_sat(d0, nine), zero);
        v128_t a0 = wasm_i8x16_sub(wasm_v128_or(v0, case_bit), cha);
        v128_t is_a0 = wasm_i8x16_eq(wasm_u8x16_sub_sat(a0, five), zero);
        v128_t valid0 = wasm_v128_or(is_d0, is_a0);
        v128_t d1 = wasm_i8x16_sub(v1, ch0);
        v128_t is_d1 = wasm_i8x16_eq(wasm_u8x16_sub_sat(d1, nine), zero);
        v128_t a1 = wasm_i8x16_sub(wasm_v128_or(v1, case_bit), cha);
        v128_t is_a1 = wasm_i8x16_eq(wasm_u8x16_sub_sat(a1, five), zero);
        v128_t valid1 = wasm_v128_or(is_d1, is_a1);
        if (__builtin_expect(wasm_i8x16_bitmask(wasm_v128_and(valid0, valid1)) != 0xFFFF, 0)) break;
        v128_t n0 = wasm_v128_or(wasm_v128_and(is_d0, d0), wasm_v128_and(is_a0, wasm_i8x16_add(a0, ten)));
        v128_t n1 = wasm_v128_or(wasm_v128_and(is_d1, d1), wasm_v128_and(is_a1, wasm_i8x16_add(a1, ten)));
        v128_t hi = wasm_i8x16_shuffle(n0, n1, 0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
        v128_t lo = wasm_i8x16_shuffle(n0, n1, 1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31);
        wasm_v128_store(dst + (i >> 1), wasm_v128_or(wasm_i8x16_shl(hi, 4), lo));
    }
#endif
    return hex_decode_u8_scalar(src, i, n, dst, processed);
}

static inline int32_t hex_decode_u16_base(const uint8_t* src, size_t n, uint8_t* dst, int32_t* processed) {
    size_t i = 0;
#if defined(__aarch64__)
    const uint8x16_t zero = vdupq_n_u8(0);
    const uint8x16_t ch0 = vdupq_n_u8('0');
    const uint8x16_t cha = vdupq_n_u8('a');
    const uint8x16_t nine = vdupq_n_u8(9);
    const uint8x16_t five = vdupq_n_u8(5);
    const uint8x16_t ten = vdupq_n_u8(10);
    const uint8x16_t case_bit = vdupq_n_u8(0x20);
    for (; n - i >= 32; i += 32) {
        uint8x16x2_t p0 = vld2q_u8(src + 2 * i);
        uint8x16x2_t p1 = vld2q_u8(src + 2 * i + 32);
        if (__builtin_expect(vmaxvq_u8(vorrq_u8(p0.val[1], p1.val[1])) != 0, 0)) break;
        uint8x16x2_t pair = vuzpq_u8(p0.val[0], p1.val[0]);
        uint8x16_t d0 = vsubq_u8(pair.val[0], ch0);
        uint8x16_t is_d0 = vceqq_u8(vqsubq_u8(d0, nine), zero);
        uint8x16_t a0 = vsubq_u8(vorrq_u8(pair.val[0], case_bit), cha);
        uint8x16_t is_a0 = vceqq_u8(vqsubq_u8(a0, five), zero);
        uint8x16_t d1 = vsubq_u8(pair.val[1], ch0);
        uint8x16_t is_d1 = vceqq_u8(vqsubq_u8(d1, nine), zero);
        uint8x16_t a1 = vsubq_u8(vorrq_u8(pair.val[1], case_bit), cha);
        uint8x16_t is_a1 = vceqq_u8(vqsubq_u8(a1, five), zero);
        uint8x16_t valid = vandq_u8(vorrq_u8(is_d0, is_a0), vorrq_u8(is_d1, is_a1));
        if (__builtin_expect(vminvq_u8(valid) == 0, 0)) break;
        uint8x16_t n0 = vorrq_u8(vandq_u8(is_d0, d0), vandq_u8(is_a0, vaddq_u8(a0, ten)));
        uint8x16_t n1 = vorrq_u8(vandq_u8(is_d1, d1), vandq_u8(is_a1, vaddq_u8(a1, ten)));
        vst1q_u8(dst + (i >> 1), vorrq_u8(vshlq_n_u8(n0, 4), n1));
    }
#elif defined(__wasm_simd128__)
    const v128_t zero = wasm_i8x16_splat(0);
    const v128_t hi_mask = wasm_i16x8_splat((short)0xFF00);
    const v128_t ch0 = wasm_i8x16_splat('0');
    const v128_t cha = wasm_i8x16_splat('a');
    const v128_t nine = wasm_i8x16_splat(9);
    const v128_t five = wasm_i8x16_splat(5);
    const v128_t ten = wasm_i8x16_splat(10);
    const v128_t case_bit = wasm_i8x16_splat(0x20);
    for (; n - i >= 32; i += 32) {
        v128_t w0 = wasm_v128_load(src + 2 * i);
        v128_t w1 = wasm_v128_load(src + 2 * i + 16);
        v128_t w2 = wasm_v128_load(src + 2 * i + 32);
        v128_t w3 = wasm_v128_load(src + 2 * i + 48);
        v128_t hi_any = wasm_v128_and(wasm_v128_or(wasm_v128_or(w0, w1), wasm_v128_or(w2, w3)), hi_mask);
        if (__builtin_expect(wasm_v128_any_true(hi_any), 0)) break;
        v128_t v0 = wasm_i8x16_shuffle(w0, w1, 0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
        v128_t v1 = wasm_i8x16_shuffle(w2, w3, 0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
        v128_t d0 = wasm_i8x16_sub(v0, ch0);
        v128_t is_d0 = wasm_i8x16_eq(wasm_u8x16_sub_sat(d0, nine), zero);
        v128_t a0 = wasm_i8x16_sub(wasm_v128_or(v0, case_bit), cha);
        v128_t is_a0 = wasm_i8x16_eq(wasm_u8x16_sub_sat(a0, five), zero);
        v128_t valid0 = wasm_v128_or(is_d0, is_a0);
        v128_t d1 = wasm_i8x16_sub(v1, ch0);
        v128_t is_d1 = wasm_i8x16_eq(wasm_u8x16_sub_sat(d1, nine), zero);
        v128_t a1 = wasm_i8x16_sub(wasm_v128_or(v1, case_bit), cha);
        v128_t is_a1 = wasm_i8x16_eq(wasm_u8x16_sub_sat(a1, five), zero);
        v128_t valid1 = wasm_v128_or(is_d1, is_a1);
        if (__builtin_expect(wasm_i8x16_bitmask(wasm_v128_and(valid0, valid1)) != 0xFFFF, 0)) break;
        v128_t n0 = wasm_v128_or(wasm_v128_and(is_d0, d0), wasm_v128_and(is_a0, wasm_i8x16_add(a0, ten)));
        v128_t n1 = wasm_v128_or(wasm_v128_and(is_d1, d1), wasm_v128_and(is_a1, wasm_i8x16_add(a1, ten)));
        v128_t hi = wasm_i8x16_shuffle(n0, n1, 0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
        v128_t lo = wasm_i8x16_shuffle(n0, n1, 1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31);
        wasm_v128_store(dst + (i >> 1), wasm_v128_or(wasm_i8x16_shl(hi, 4), lo));
    }
#endif
    return hex_decode_u16_scalar(src, i, n, dst, processed);
}

void csrt_hex_encode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, uint32_t casing) {
    if (src_len <= 0) return;
    const uint8_t* lut = casing == 0 ? k_hex_upper : k_hex_lower;
#if defined(__x86_64__)
    if (src_len >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (src_len >= 32 && (isa & CSRT_X86_ISA_AVX2)) {
            hex_encode_u8_avx2(src, (size_t)src_len, dst, lut);
            return;
        }
        if (isa & CSRT_X86_ISA_SSSE3) {
            hex_encode_u8_ssse3(src, (size_t)src_len, dst, lut);
            return;
        }
    }
#endif
    hex_encode_u8_base(src, (size_t)src_len, dst, lut);
}

void csrt_hex_encode_u16(const uint8_t* src, int32_t src_len, void* dst_raw, uint32_t casing) {
    if (src_len <= 0) return;
    uint8_t* dst = (uint8_t*)dst_raw;
    const uint8_t* lut = casing == 0 ? k_hex_upper : k_hex_lower;
#if defined(__x86_64__)
    if (src_len >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (src_len >= 32 && (isa & CSRT_X86_ISA_AVX2)) {
            hex_encode_u16_avx2(src, (size_t)src_len, dst, lut);
            return;
        }
        if (isa & CSRT_X86_ISA_SSSE3) {
            hex_encode_u16_ssse3(src, (size_t)src_len, dst, lut);
            return;
        }
    }
#endif
    hex_encode_u16_base(src, (size_t)src_len, dst, lut);
}

int32_t csrt_hex_decode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, int32_t* processed) {
    if (src_len <= 0) {
        *processed = 0;
        return 1;
    }
#if defined(__x86_64__)
    if (src_len >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (src_len >= 32 && (isa & CSRT_X86_ISA_AVX2))
            return hex_decode_u8_avx2(src, (size_t)src_len, dst, processed);
        if (isa & CSRT_X86_ISA_SSSE3)
            return hex_decode_u8_ssse3(src, (size_t)src_len, dst, processed);
    }
#endif
    return hex_decode_u8_base(src, (size_t)src_len, dst, processed);
}

int32_t csrt_hex_decode_u16(const void* src_raw, int32_t src_len, uint8_t* dst, int32_t* processed) {
    if (src_len <= 0) {
        *processed = 0;
        return 1;
    }
    const uint8_t* src = (const uint8_t*)src_raw;
#if defined(__x86_64__)
    if (src_len >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (src_len >= 32 && (isa & CSRT_X86_ISA_AVX2))
            return hex_decode_u16_avx2(src, (size_t)src_len, dst, processed);
        if (isa & CSRT_X86_ISA_SSSE3)
            return hex_decode_u16_ssse3(src, (size_t)src_len, dst, processed);
    }
#endif
    return hex_decode_u16_base(src, (size_t)src_len, dst, processed);
}
