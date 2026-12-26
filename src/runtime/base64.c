// csrt Base64 encoding/decoding: Muła-Lemire runtime-dispatched SIMD kernels behind
// System.Buffers.Text.Base64 (ModuleCodeGen.Il.cs TryEmitBase64SimdStub).
// Preserves exact .NET 11 OperationStatus (0=Done, 1=DestinationTooSmall, 2=NeedMoreData, 3=InvalidData),
// canonical padding rules, streaming isFinalBlock semantics, and odd-aligned Span<char> safety.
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

#define B64_DONE 0
#define B64_DST_TOO_SMALL 1
#define B64_NEED_MORE_DATA 2
#define B64_INVALID_DATA 3

static const uint8_t k_b64_enc_map[64] =
    "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

static const int8_t k_b64_enc_lut[16] = {
    71, -4, -4, -4, -4, -4, -4, -4, -4, -4, -4, -19, -16, 65, 0, 0
};

static const uint8_t k_b64_dec_lo[16] = {
    0x14, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C,
    0x1C, 0x1C, 0x18, 0x0A, 0x08, 0x08, 0x08, 0x09
};

static const uint8_t k_b64_dec_hi[16] = {
    0x00, 0x00, 0x03, 0x04, 0x08, 0x10, 0x08, 0x10,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
};

static const int8_t k_b64_dec_off[16] = {
    0, 16, 19, 4, -65, -65, -71, -71,
    0, 0, 0, 0, 0, 0, 0, 0
};

static const int8_t k_b64_dec_map[256] = {
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,62,-1,-1,-1,63,
    52,53,54,55,56,57,58,59,60,61,-1,-1,-1,-1,-1,-1,
    -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9,10,11,12,13,14,
    15,16,17,18,19,20,21,22,23,24,25,-1,-1,-1,-1,-1,
    -1,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,
    41,42,43,44,45,46,47,48,49,50,51,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
    -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
};

static inline void b64_store_u16_16(uint8_t* dst, const uint8_t* ascii16) {
    uint16_t tmp[16];
    for (int k = 0; k < 16; k++) tmp[k] = ascii16[k];
    memcpy(dst, tmp, sizeof tmp);
}

static inline void b64_write_quad_u8(uint8_t* dst, uint8_t a, uint8_t b, uint8_t c) {
    uint32_t v = ((uint32_t)a << 16) | ((uint32_t)b << 8) | (uint32_t)c;
    dst[0] = k_b64_enc_map[(v >> 18) & 63];
    dst[1] = k_b64_enc_map[(v >> 12) & 63];
    dst[2] = k_b64_enc_map[(v >> 6) & 63];
    dst[3] = k_b64_enc_map[v & 63];
}

static inline void b64_write_quad_u16(uint8_t* dst, uint8_t a, uint8_t b, uint8_t c) {
    uint32_t v = ((uint32_t)a << 16) | ((uint32_t)b << 8) | (uint32_t)c;
    uint16_t tmp[4] = {
        k_b64_enc_map[(v >> 18) & 63],
        k_b64_enc_map[(v >> 12) & 63],
        k_b64_enc_map[(v >> 6) & 63],
        k_b64_enc_map[v & 63],
    };
    memcpy(dst, tmp, sizeof tmp);
}

static inline int32_t b64_encode_tail(
    const uint8_t* src, size_t si, size_t sn,
    uint8_t* dst, size_t di, size_t dn,
    int32_t* consumed, int32_t* written,
    int32_t is_final, int32_t is_u16)
{
    while (sn - si >= 3) {
        if (dn - di < 4) {
            *consumed = (int32_t)si;
            *written = (int32_t)di;
            return B64_DST_TOO_SMALL;
        }
        if (is_u16)
            b64_write_quad_u16(dst + 2 * di, src[si], src[si + 1], src[si + 2]);
        else
            b64_write_quad_u8(dst + di, src[si], src[si + 1], src[si + 2]);
        si += 3;
        di += 4;
    }
    size_t rem = sn - si;
    if (rem == 0) {
        *consumed = (int32_t)si;
        *written = (int32_t)di;
        return B64_DONE;
    }
    // .NET 11 checks destination capacity before returning NeedMoreData for non-final remainders.
    if (dn - di < 4) {
        *consumed = (int32_t)si;
        *written = (int32_t)di;
        return B64_DST_TOO_SMALL;
    }
    if (!is_final) {
        *consumed = (int32_t)si;
        *written = (int32_t)di;
        return B64_NEED_MORE_DATA;
    }
    if (rem == 1) {
        uint32_t v = (uint32_t)src[si] << 16;
        uint8_t c0 = k_b64_enc_map[(v >> 18) & 63];
        uint8_t c1 = k_b64_enc_map[(v >> 12) & 63];
        if (is_u16) {
            uint16_t tmp[4] = { c0, c1, '=', '=' };
            memcpy(dst + 2 * di, tmp, sizeof tmp);
        } else {
            dst[di] = c0; dst[di + 1] = c1; dst[di + 2] = '='; dst[di + 3] = '=';
        }
        si += 1;
        di += 4;
    } else {
        uint32_t v = ((uint32_t)src[si] << 16) | ((uint32_t)src[si + 1] << 8);
        uint8_t c0 = k_b64_enc_map[(v >> 18) & 63];
        uint8_t c1 = k_b64_enc_map[(v >> 12) & 63];
        uint8_t c2 = k_b64_enc_map[(v >> 6) & 63];
        if (is_u16) {
            uint16_t tmp[4] = { c0, c1, c2, '=' };
            memcpy(dst + 2 * di, tmp, sizeof tmp);
        } else {
            dst[di] = c0; dst[di + 1] = c1; dst[di + 2] = c2; dst[di + 3] = '=';
        }
        si += 2;
        di += 4;
    }
    *consumed = (int32_t)si;
    *written = (int32_t)di;
    return B64_DONE;
}

#if defined(__x86_64__)
__attribute__((always_inline, target("avx2")))
static inline int32_t b64_encode_avx2_impl(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written, int32_t is_final, int32_t is_u16)
{
    const __m256i shuf = _mm256_setr_epi8(
        1, 0, 2, 1, 4, 3, 5, 4, 7, 6, 8, 7, 10, 9, 11, 10,
        1, 0, 2, 1, 4, 3, 5, 4, 7, 6, 8, 7, 10, 9, 11, 10);
    const __m256i mask0 = _mm256_set1_epi32(0x0FC0FC00);
    const __m256i mul0 = _mm256_set1_epi32(0x04000040);
    const __m256i mask1 = _mm256_set1_epi32(0x003F03F0);
    const __m256i mul1 = _mm256_set1_epi32(0x01000010);
    const __m256i c51 = _mm256_set1_epi8(51);
    const __m256i c26 = _mm256_set1_epi8(26);
    const __m256i c13 = _mm256_set1_epi8(13);
    const __m256i lut = _mm256_broadcastsi128_si256(_mm_loadu_si128((const __m128i*)k_b64_enc_lut));
    size_t si = 0, di = 0;
    // Load two 16-byte halves at si and si + 12, requiring sn - si >= 28 for zero OOB read.
    while (sn - si >= 28 && dn - di >= 32) {
        __m128i lo = _mm_loadu_si128((const __m128i*)(src + si));
        __m128i hi = _mm_loadu_si128((const __m128i*)(src + si + 12));
        __m256i v = _mm256_inserti128_si256(_mm256_castsi128_si256(lo), hi, 1);
        __m256i s = _mm256_shuffle_epi8(v, shuf);
        __m256i t0 = _mm256_mulhi_epu16(_mm256_and_si256(s, mask0), mul0);
        __m256i t1 = _mm256_mullo_epi16(_mm256_and_si256(s, mask1), mul1);
        __m256i idx = _mm256_or_si256(t0, t1);
        __m256i reduced = _mm256_subs_epu8(idx, c51);
        __m256i lt26 = _mm256_cmpgt_epi8(c26, idx);
        __m256i lidx = _mm256_add_epi8(reduced, _mm256_and_si256(lt26, c13));
        __m256i ascii = _mm256_add_epi8(idx, _mm256_shuffle_epi8(lut, lidx));
        if (is_u16) {
            _mm256_storeu_si256((__m256i*)(dst + 2 * di), _mm256_cvtepu8_epi16(_mm256_castsi256_si128(ascii)));
            _mm256_storeu_si256((__m256i*)(dst + 2 * di + 32), _mm256_cvtepu8_epi16(_mm256_extracti128_si256(ascii, 1)));
        } else {
            _mm256_storeu_si256((__m256i*)(dst + di), ascii);
        }
        si += 24;
        di += 32;
    }
    // Reuse the low 128-bit lanes under VEX encoding so short inputs avoid falling back to scalar.
    const __m128i zero128 = _mm_setzero_si128();
    const __m128i shuf128 = _mm256_castsi256_si128(shuf);
    const __m128i mask0_128 = _mm256_castsi256_si128(mask0);
    const __m128i mul0_128 = _mm256_castsi256_si128(mul0);
    const __m128i mask1_128 = _mm256_castsi256_si128(mask1);
    const __m128i mul1_128 = _mm256_castsi256_si128(mul1);
    const __m128i c51_128 = _mm256_castsi256_si128(c51);
    const __m128i c26_128 = _mm256_castsi256_si128(c26);
    const __m128i c13_128 = _mm256_castsi256_si128(c13);
    const __m128i lut128 = _mm256_castsi256_si128(lut);
    while (sn - si >= 16 && dn - di >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + si));
        __m128i s = _mm_shuffle_epi8(v, shuf128);
        __m128i t0 = _mm_mulhi_epu16(_mm_and_si128(s, mask0_128), mul0_128);
        __m128i t1 = _mm_mullo_epi16(_mm_and_si128(s, mask1_128), mul1_128);
        __m128i idx = _mm_or_si128(t0, t1);
        __m128i reduced = _mm_subs_epu8(idx, c51_128);
        __m128i lt26 = _mm_cmpgt_epi8(c26_128, idx);
        __m128i lidx = _mm_add_epi8(reduced, _mm_and_si128(lt26, c13_128));
        __m128i ascii = _mm_add_epi8(idx, _mm_shuffle_epi8(lut128, lidx));
        if (is_u16) {
            _mm_storeu_si128((__m128i*)(dst + 2 * di), _mm_unpacklo_epi8(ascii, zero128));
            _mm_storeu_si128((__m128i*)(dst + 2 * di + 16), _mm_unpackhi_epi8(ascii, zero128));
        } else {
            _mm_storeu_si128((__m128i*)(dst + di), ascii);
        }
        si += 12;
        di += 16;
    }
    return b64_encode_tail(src, si, sn, dst, di, dn, consumed, written, is_final, is_u16);
}

__attribute__((always_inline, target("ssse3")))
static inline int32_t b64_encode_ssse3_impl(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written, int32_t is_final, int32_t is_u16)
{
    const __m128i shuf = _mm_setr_epi8(1, 0, 2, 1, 4, 3, 5, 4, 7, 6, 8, 7, 10, 9, 11, 10);
    const __m128i mask0 = _mm_set1_epi32(0x0FC0FC00);
    const __m128i mul0 = _mm_set1_epi32(0x04000040);
    const __m128i mask1 = _mm_set1_epi32(0x003F03F0);
    const __m128i mul1 = _mm_set1_epi32(0x01000010);
    const __m128i c51 = _mm_set1_epi8(51);
    const __m128i c26 = _mm_set1_epi8(26);
    const __m128i c13 = _mm_set1_epi8(13);
    const __m128i lut = _mm_loadu_si128((const __m128i*)k_b64_enc_lut);
    const __m128i zero = _mm_setzero_si128();
    size_t si = 0, di = 0;
    while (sn - si >= 16 && dn - di >= 16) {
        __m128i v = _mm_loadu_si128((const __m128i*)(src + si));
        __m128i s = _mm_shuffle_epi8(v, shuf);
        __m128i t0 = _mm_mulhi_epu16(_mm_and_si128(s, mask0), mul0);
        __m128i t1 = _mm_mullo_epi16(_mm_and_si128(s, mask1), mul1);
        __m128i idx = _mm_or_si128(t0, t1);
        __m128i reduced = _mm_subs_epu8(idx, c51);
        __m128i lt26 = _mm_cmpgt_epi8(c26, idx);
        __m128i lidx = _mm_add_epi8(reduced, _mm_and_si128(lt26, c13));
        __m128i ascii = _mm_add_epi8(idx, _mm_shuffle_epi8(lut, lidx));
        if (is_u16) {
            _mm_storeu_si128((__m128i*)(dst + 2 * di), _mm_unpacklo_epi8(ascii, zero));
            _mm_storeu_si128((__m128i*)(dst + 2 * di + 16), _mm_unpackhi_epi8(ascii, zero));
        } else {
            _mm_storeu_si128((__m128i*)(dst + di), ascii);
        }
        si += 12;
        di += 16;
    }
    return b64_encode_tail(src, si, sn, dst, di, dn, consumed, written, is_final, is_u16);
}

__attribute__((target("avx2"), noinline))
static int32_t b64_encode_avx2_u8(const uint8_t* src, size_t sn, uint8_t* dst, size_t dn, int32_t* consumed, int32_t* written, int32_t is_final) {
    return b64_encode_avx2_impl(src, sn, dst, dn, consumed, written, is_final, 0);
}

__attribute__((target("avx2"), noinline))
static int32_t b64_encode_avx2_u16(const uint8_t* src, size_t sn, uint8_t* dst, size_t dn, int32_t* consumed, int32_t* written, int32_t is_final) {
    return b64_encode_avx2_impl(src, sn, dst, dn, consumed, written, is_final, 1);
}

__attribute__((target("ssse3"), noinline))
static int32_t b64_encode_ssse3_u8(const uint8_t* src, size_t sn, uint8_t* dst, size_t dn, int32_t* consumed, int32_t* written, int32_t is_final) {
    return b64_encode_ssse3_impl(src, sn, dst, dn, consumed, written, is_final, 0);
}

__attribute__((target("ssse3"), noinline))
static int32_t b64_encode_ssse3_u16(const uint8_t* src, size_t sn, uint8_t* dst, size_t dn, int32_t* consumed, int32_t* written, int32_t is_final) {
    return b64_encode_ssse3_impl(src, sn, dst, dn, consumed, written, is_final, 1);
}
#endif

static inline int32_t b64_encode_base(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written, int32_t is_final, int32_t is_u16)
{
    size_t si = 0, di = 0;
#if defined(__aarch64__)
    static const uint8_t shuf_arr[16] = { 1, 0, 2, 1, 4, 3, 5, 4, 7, 6, 8, 7, 10, 9, 11, 10 };
    const uint8x16_t shuf = vld1q_u8(shuf_arr);
    const uint8x16_t lut = vld1q_u8((const uint8_t*)k_b64_enc_lut);
    const uint32x4_t m_b0 = vdupq_n_u32(0x0000FC00u);
    const uint32x4_t m_b1 = vdupq_n_u32(0x000003F0u);
    const uint32x4_t m_b2 = vdupq_n_u32(0x0FC00000u);
    const uint32x4_t m_b3 = vdupq_n_u32(0x003F0000u);
    const uint8x16_t c51 = vdupq_n_u8(51);
    const uint8x16_t c26 = vdupq_n_u8(26);
    const uint8x16_t c13 = vdupq_n_u8(13);
    while (sn - si >= 16 && dn - di >= 16) {
        uint8x16_t v = vld1q_u8(src + si);
        uint32x4_t s = vreinterpretq_u32_u8(vqtbl1q_u8(v, shuf));
        uint32x4_t b0 = vshrq_n_u32(vandq_u32(s, m_b0), 10);
        uint32x4_t b1 = vshlq_n_u32(vandq_u32(s, m_b1), 4);
        uint32x4_t b2 = vshrq_n_u32(vandq_u32(s, m_b2), 6);
        uint32x4_t b3 = vshlq_n_u32(vandq_u32(s, m_b3), 8);
        uint8x16_t idx = vreinterpretq_u8_u32(vorrq_u32(vorrq_u32(b0, b1), vorrq_u32(b2, b3)));
        uint8x16_t reduced = vqsubq_u8(idx, c51);
        uint8x16_t lt26 = vcltq_u8(idx, c26);
        uint8x16_t lidx = vaddq_u8(reduced, vandq_u8(lt26, c13));
        uint8x16_t ascii = vaddq_u8(idx, vqtbl1q_u8(lut, lidx));
        if (is_u16) {
            uint8_t tmp8[16];
            vst1q_u8(tmp8, ascii);
            b64_store_u16_16(dst + 2 * di, tmp8);
        } else {
            vst1q_u8(dst + di, ascii);
        }
        si += 12;
        di += 16;
    }
#elif defined(__wasm_simd128__)
    const v128_t lut = wasm_v128_load(k_b64_enc_lut);
    const v128_t m_b0 = wasm_i32x4_splat(0x0000FC00);
    const v128_t m_b1 = wasm_i32x4_splat(0x000003F0);
    const v128_t m_b2 = wasm_i32x4_splat(0x0FC00000);
    const v128_t m_b3 = wasm_i32x4_splat(0x003F0000);
    const v128_t c51 = wasm_i8x16_splat(51);
    const v128_t c26 = wasm_i8x16_splat(26);
    const v128_t c13 = wasm_i8x16_splat(13);
    while (sn - si >= 16 && dn - di >= 16) {
        v128_t v = wasm_v128_load(src + si);
        v128_t s = wasm_i8x16_shuffle(v, v, 1, 0, 2, 1, 4, 3, 5, 4, 7, 6, 8, 7, 10, 9, 11, 10);
        v128_t b0 = wasm_u32x4_shr(wasm_v128_and(s, m_b0), 10);
        v128_t b1 = wasm_i32x4_shl(wasm_v128_and(s, m_b1), 4);
        v128_t b2 = wasm_u32x4_shr(wasm_v128_and(s, m_b2), 6);
        v128_t b3 = wasm_i32x4_shl(wasm_v128_and(s, m_b3), 8);
        v128_t idx = wasm_v128_or(wasm_v128_or(b0, b1), wasm_v128_or(b2, b3));
        v128_t reduced = wasm_u8x16_sub_sat(idx, c51);
        v128_t lt26 = wasm_u8x16_lt(idx, c26);
        v128_t lidx = wasm_i8x16_add(reduced, wasm_v128_and(lt26, c13));
        v128_t ascii = wasm_i8x16_add(idx, wasm_i8x16_swizzle(lut, lidx));
        if (is_u16) {
            wasm_v128_store(dst + 2 * di, wasm_u16x8_extend_low_u8x16(ascii));
            wasm_v128_store(dst + 2 * di + 16, wasm_u16x8_extend_high_u8x16(ascii));
        } else {
            wasm_v128_store(dst + di, ascii);
        }
        si += 12;
        di += 16;
    }
#endif
    return b64_encode_tail(src, si, sn, dst, di, dn, consumed, written, is_final, is_u16);
}

static inline uint16_t b64_read_src(const uint8_t* src, size_t idx, int32_t is_u16) {
    if (!is_u16) return src[idx];
    uint16_t c;
    memcpy(&c, src + 2 * idx, 2);
    return c;
}

static inline int32_t b64_decode_char(uint16_t c) {
    return c < 256 ? k_b64_dec_map[c] : -1;
}

static inline int b64_is_ws(uint16_t c) {
    return c == ' ' || c == '\t' || c == '\r' || c == '\n';
}

static int32_t b64_decode_ws_fallback(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written, int32_t is_final, int32_t is_u16);

#if defined(__x86_64__)
__attribute__((always_inline, target("avx2")))
static inline size_t b64_decode_avx2_loop(
    const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn, int32_t is_u16)
{
    const __m256i zero = _mm256_setzero_si256();
    const __m256i mask0f = _mm256_set1_epi8(0x0F);
    const __m256i slash = _mm256_set1_epi8('/');
    const __m256i hi_mask = _mm256_set1_epi16((short)0xFF00);
    const __m256i lut_lo = _mm256_broadcastsi128_si256(_mm_loadu_si128((const __m128i*)k_b64_dec_lo));
    const __m256i lut_hi = _mm256_broadcastsi128_si256(_mm_loadu_si128((const __m128i*)k_b64_dec_hi));
    const __m256i lut_off = _mm256_broadcastsi128_si256(_mm_loadu_si128((const __m128i*)k_b64_dec_off));
    const __m256i mul_merge = _mm256_set1_epi16(0x0140);
    const __m256i mul_pack = _mm256_set1_epi32(0x00011000);
    const __m256i pack_shuf = _mm256_setr_epi8(
        2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, -1, -1, -1, -1,
        2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, -1, -1, -1, -1);
    const __m256i lane_perm = _mm256_setr_epi32(0, 1, 2, 4, 5, 6, 3, 7);
    size_t si = 0, di = 0;
    // loop_end <= src_len - tail_reserve and (loop_end / 4) * 3 <= dn, so SIMD never touches a final padded quad.
    while (loop_end - si >= 32) {
        __m256i v;
        if (is_u16) {
            __m256i w0 = _mm256_loadu_si256((const __m256i*)(src + 2 * si));
            __m256i w1 = _mm256_loadu_si256((const __m256i*)(src + 2 * si + 32));
            if (__builtin_expect(!_mm256_testz_si256(_mm256_or_si256(w0, w1), hi_mask), 0)) break;
            v = _mm256_permute4x64_epi64(_mm256_packus_epi16(w0, w1), 0xD8);
        } else {
            v = _mm256_loadu_si256((const __m256i*)(src + si));
        }
        __m256i lo = _mm256_and_si256(v, mask0f);
        __m256i hi = _mm256_and_si256(_mm256_srli_epi16(v, 4), mask0f);
        __m256i check = _mm256_and_si256(_mm256_shuffle_epi8(lut_lo, lo), _mm256_shuffle_epi8(lut_hi, hi));
        if (__builtin_expect(_mm256_movemask_epi8(_mm256_cmpeq_epi8(check, zero)) != 0, 0)) break;
        __m256i off_idx = _mm256_add_epi8(hi, _mm256_cmpeq_epi8(v, slash));
        __m256i vals = _mm256_add_epi8(v, _mm256_shuffle_epi8(lut_off, off_idx));
        __m256i m1 = _mm256_maddubs_epi16(vals, mul_merge);
        __m256i m2 = _mm256_madd_epi16(m1, mul_pack);
        __m256i p = _mm256_permutevar8x32_epi32(_mm256_shuffle_epi8(m2, pack_shuf), lane_perm);
        if (__builtin_expect(dn - di >= 32, 1)) {
            _mm256_storeu_si256((__m256i*)(dst + di), p);
        } else {
            _mm_storeu_si128((__m128i*)(dst + di), _mm256_castsi256_si128(p));
            _mm_storel_epi64((__m128i*)(dst + di + 16), _mm256_extracti128_si256(p, 1));
        }
        si += 32;
        di += 24;
    }
    // Reuse the low 128-bit lanes under VEX encoding for the remaining 16-char blocks.
    const __m128i zero128 = _mm256_castsi256_si128(zero);
    const __m128i mask0f_128 = _mm256_castsi256_si128(mask0f);
    const __m128i slash128 = _mm256_castsi256_si128(slash);
    const __m128i hi_mask128 = _mm256_castsi256_si128(hi_mask);
    const __m128i lut_lo128 = _mm256_castsi256_si128(lut_lo);
    const __m128i lut_hi128 = _mm256_castsi256_si128(lut_hi);
    const __m128i lut_off128 = _mm256_castsi256_si128(lut_off);
    const __m128i mul_merge128 = _mm256_castsi256_si128(mul_merge);
    const __m128i mul_pack128 = _mm256_castsi256_si128(mul_pack);
    const __m128i pack_shuf128 = _mm256_castsi256_si128(pack_shuf);
    while (loop_end - si >= 16) {
        __m128i v;
        if (is_u16) {
            __m128i w0 = _mm_loadu_si128((const __m128i*)(src + 2 * si));
            __m128i w1 = _mm_loadu_si128((const __m128i*)(src + 2 * si + 16));
            if (__builtin_expect(!_mm_testz_si128(_mm_or_si128(w0, w1), hi_mask128), 0)) break;
            v = _mm_packus_epi16(w0, w1);
        } else {
            v = _mm_loadu_si128((const __m128i*)(src + si));
        }
        __m128i lo = _mm_and_si128(v, mask0f_128);
        __m128i hi = _mm_and_si128(_mm_srli_epi16(v, 4), mask0f_128);
        __m128i check = _mm_and_si128(_mm_shuffle_epi8(lut_lo128, lo), _mm_shuffle_epi8(lut_hi128, hi));
        if (__builtin_expect(_mm_movemask_epi8(_mm_cmpeq_epi8(check, zero128)) != 0, 0)) break;
        __m128i off_idx = _mm_add_epi8(hi, _mm_cmpeq_epi8(v, slash128));
        __m128i vals = _mm_add_epi8(v, _mm_shuffle_epi8(lut_off128, off_idx));
        __m128i m1 = _mm_maddubs_epi16(vals, mul_merge128);
        __m128i m2 = _mm_madd_epi16(m1, mul_pack128);
        __m128i p = _mm_shuffle_epi8(m2, pack_shuf128);
        if (__builtin_expect(dn - di >= 16, 1)) {
            _mm_storeu_si128((__m128i*)(dst + di), p);
        } else {
            uint32_t tail4 = (uint32_t)_mm_cvtsi128_si32(_mm_srli_si128(p, 8));
            _mm_storel_epi64((__m128i*)(dst + di), p);
            memcpy(dst + di + 8, &tail4, 4);
        }
        si += 16;
        di += 12;
    }
    return si;
}

__attribute__((always_inline, target("ssse3")))
static inline size_t b64_decode_ssse3_loop(
    const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn, int32_t is_u16)
{
    const __m128i zero = _mm_setzero_si128();
    const __m128i mask0f = _mm_set1_epi8(0x0F);
    const __m128i slash = _mm_set1_epi8('/');
    const __m128i hi_mask = _mm_set1_epi16((short)0xFF00);
    const __m128i lut_lo = _mm_loadu_si128((const __m128i*)k_b64_dec_lo);
    const __m128i lut_hi = _mm_loadu_si128((const __m128i*)k_b64_dec_hi);
    const __m128i lut_off = _mm_loadu_si128((const __m128i*)k_b64_dec_off);
    const __m128i mul_merge = _mm_set1_epi16(0x0140);
    const __m128i mul_pack = _mm_set1_epi32(0x00011000);
    const __m128i pack_shuf = _mm_setr_epi8(2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, -1, -1, -1, -1);
    size_t si = 0, di = 0;
    while (loop_end - si >= 16) {
        __m128i v;
        if (is_u16) {
            __m128i w0 = _mm_loadu_si128((const __m128i*)(src + 2 * si));
            __m128i w1 = _mm_loadu_si128((const __m128i*)(src + 2 * si + 16));
            __m128i bad_hi = _mm_and_si128(_mm_or_si128(w0, w1), hi_mask);
            if (__builtin_expect(_mm_movemask_epi8(_mm_cmpeq_epi8(bad_hi, zero)) != 0xFFFF, 0)) break;
            v = _mm_packus_epi16(w0, w1);
        } else {
            v = _mm_loadu_si128((const __m128i*)(src + si));
        }
        __m128i lo = _mm_and_si128(v, mask0f);
        __m128i hi = _mm_and_si128(_mm_srli_epi16(v, 4), mask0f);
        __m128i check = _mm_and_si128(_mm_shuffle_epi8(lut_lo, lo), _mm_shuffle_epi8(lut_hi, hi));
        if (__builtin_expect(_mm_movemask_epi8(_mm_cmpeq_epi8(check, zero)) != 0, 0)) break;
        __m128i off_idx = _mm_add_epi8(hi, _mm_cmpeq_epi8(v, slash));
        __m128i vals = _mm_add_epi8(v, _mm_shuffle_epi8(lut_off, off_idx));
        __m128i m1 = _mm_maddubs_epi16(vals, mul_merge);
        __m128i m2 = _mm_madd_epi16(m1, mul_pack);
        __m128i p = _mm_shuffle_epi8(m2, pack_shuf);
        if (__builtin_expect(dn - di >= 16, 1)) {
            _mm_storeu_si128((__m128i*)(dst + di), p);
        } else {
            uint32_t tail4 = (uint32_t)_mm_cvtsi128_si32(_mm_srli_si128(p, 8));
            _mm_storel_epi64((__m128i*)(dst + di), p);
            memcpy(dst + di + 8, &tail4, 4);
        }
        si += 16;
        di += 12;
    }
    return si;
}

__attribute__((target("avx2"), noinline))
static size_t b64_decode_avx2_loop_u8(const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn) {
    return b64_decode_avx2_loop(src, loop_end, dst, dn, 0);
}

__attribute__((target("avx2"), noinline))
static size_t b64_decode_avx2_loop_u16(const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn) {
    return b64_decode_avx2_loop(src, loop_end, dst, dn, 1);
}

__attribute__((target("ssse3"), noinline))
static size_t b64_decode_ssse3_loop_u8(const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn) {
    return b64_decode_ssse3_loop(src, loop_end, dst, dn, 0);
}

__attribute__((target("ssse3"), noinline))
static size_t b64_decode_ssse3_loop_u16(const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn) {
    return b64_decode_ssse3_loop(src, loop_end, dst, dn, 1);
}
#endif

static inline size_t b64_decode_base_loop(
    const uint8_t* src, size_t loop_end, uint8_t* dst, size_t dn, int32_t is_u16)
{
    size_t si = 0, di = 0;
    (void)src; (void)loop_end; (void)dst; (void)dn; (void)is_u16; (void)di;
#if defined(__aarch64__)
    static const uint8_t pack_arr[16] = { 2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0, 0, 0, 0 };
    const uint8x16_t pack_shuf = vld1q_u8(pack_arr);
    const uint8x16_t mask0f = vdupq_n_u8(0x0F);
    const uint8x16_t slash = vdupq_n_u8('/');
    const uint8x16_t lut_lo = vld1q_u8(k_b64_dec_lo);
    const uint8x16_t lut_hi = vld1q_u8(k_b64_dec_hi);
    const uint8x16_t lut_off = vld1q_u8((const uint8_t*)k_b64_dec_off);
    const uint32x4_t m0 = vdupq_n_u32(0x000000FFu);
    const uint32x4_t m1 = vdupq_n_u32(0x0000FF00u);
    const uint32x4_t m2 = vdupq_n_u32(0x00FF0000u);
    while (loop_end - si >= 16) {
        uint8x16_t v;
        if (is_u16) {
            uint8x16x2_t p0 = vld2q_u8(src + 2 * si);
            if (__builtin_expect(vmaxvq_u8(p0.val[1]) != 0, 0)) break;
            v = p0.val[0];
        } else {
            v = vld1q_u8(src + si);
        }
        uint8x16_t lo = vandq_u8(v, mask0f);
        uint8x16_t hi = vshrq_n_u8(v, 4);
        uint8x16_t check = vandq_u8(vqtbl1q_u8(lut_lo, lo), vqtbl1q_u8(lut_hi, hi));
        if (__builtin_expect(vminvq_u8(check) == 0, 0)) break;
        uint8x16_t off_idx = vaddq_u8(hi, vceqq_u8(v, slash));
        uint32x4_t vals = vreinterpretq_u32_u8(vaddq_u8(v, vqtbl1q_u8(lut_off, off_idx)));
        uint32x4_t c0 = vshlq_n_u32(vandq_u32(vals, m0), 18);
        uint32x4_t c1 = vshlq_n_u32(vandq_u32(vals, m1), 4);
        uint32x4_t c2 = vshrq_n_u32(vandq_u32(vals, m2), 10);
        uint32x4_t c3 = vshrq_n_u32(vals, 24);
        uint8x16_t p = vqtbl1q_u8(vreinterpretq_u8_u32(vorrq_u32(vorrq_u32(c0, c1), vorrq_u32(c2, c3))), pack_shuf);
        uint8_t out16[16];
        vst1q_u8(out16, p);
        memcpy(dst + di, out16, 12);
        si += 16;
        di += 12;
    }
#elif defined(__wasm_simd128__)
    const v128_t zero = wasm_i8x16_splat(0);
    const v128_t mask0f = wasm_i8x16_splat(0x0F);
    const v128_t slash = wasm_i8x16_splat('/');
    const v128_t hi_mask = wasm_i16x8_splat((short)0xFF00);
    const v128_t lut_lo = wasm_v128_load(k_b64_dec_lo);
    const v128_t lut_hi = wasm_v128_load(k_b64_dec_hi);
    const v128_t lut_off = wasm_v128_load(k_b64_dec_off);
    const v128_t m0 = wasm_i32x4_splat(0x000000FF);
    const v128_t m1 = wasm_i32x4_splat(0x0000FF00);
    const v128_t m2 = wasm_i32x4_splat(0x00FF0000);
    while (loop_end - si >= 16) {
        v128_t v;
        if (is_u16) {
            v128_t w0 = wasm_v128_load(src + 2 * si);
            v128_t w1 = wasm_v128_load(src + 2 * si + 16);
            if (__builtin_expect(wasm_v128_any_true(wasm_v128_and(wasm_v128_or(w0, w1), hi_mask)), 0)) break;
            v = wasm_i8x16_shuffle(w0, w1, 0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
        } else {
            v = wasm_v128_load(src + si);
        }
        v128_t lo = wasm_v128_and(v, mask0f);
        v128_t hi = wasm_u8x16_shr(v, 4);
        v128_t check = wasm_v128_and(wasm_i8x16_swizzle(lut_lo, lo), wasm_i8x16_swizzle(lut_hi, hi));
        if (__builtin_expect(wasm_i8x16_bitmask(wasm_i8x16_eq(check, zero)) != 0, 0)) break;
        v128_t off_idx = wasm_i8x16_add(hi, wasm_i8x16_eq(v, slash));
        v128_t vals = wasm_i8x16_add(v, wasm_i8x16_swizzle(lut_off, off_idx));
        v128_t c0 = wasm_i32x4_shl(wasm_v128_and(vals, m0), 18);
        v128_t c1 = wasm_i32x4_shl(wasm_v128_and(vals, m1), 4);
        v128_t c2 = wasm_u32x4_shr(wasm_v128_and(vals, m2), 10);
        v128_t c3 = wasm_u32x4_shr(vals, 24);
        v128_t packed = wasm_v128_or(wasm_v128_or(c0, c1), wasm_v128_or(c2, c3));
        v128_t out = wasm_i8x16_shuffle(packed, packed, 2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0, 0, 0, 0);
        uint64_t lo8 = (uint64_t)wasm_i64x2_extract_lane(out, 0);
        uint32_t hi4 = (uint32_t)wasm_i32x4_extract_lane(out, 2);
        memcpy(dst + di, &lo8, 8);
        memcpy(dst + di + 8, &hi4, 4);
        si += 16;
        di += 12;
    }
#endif
    return si;
}

// Mirrors .NET 11 Base64Helper.DecodeFrom: decode src_len = sn & ~3 first (validating padding only on
// the final quad when is_final != 0), then defer whitespace skipping to b64_decode_ws_fallback.
static int32_t b64_decode_core(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written,
    int32_t is_final, int32_t is_u16, int32_t ignore_ws)
{
    if (sn == 0) {
        *consumed = 0;
        *written = 0;
        return B64_DONE;
    }
    size_t src_len = sn & ~(size_t)3;
    if (src_len == 0) {
        *consumed = 0;
        *written = 0;
        if (!is_final) return B64_NEED_MORE_DATA;
        if (ignore_ws) return b64_decode_ws_fallback(src, sn, dst, dn, consumed, written, is_final, is_u16);
        return B64_INVALID_DATA;
    }
    size_t tail_reserve = is_final ? 4 : 0;
    size_t max_decoded_len = (src_len >> 2) * 3;
    size_t loop_end = (dn >= max_decoded_len) ? (src_len - tail_reserve) : (dn / 3) * 4;
    size_t si = 0;
    if (loop_end >= 16) {
#if defined(__x86_64__)
        int32_t isa = csrt_x86_isa_fast();
        if (__builtin_expect(isa & CSRT_X86_ISA_AVX2, 1))
            si = is_u16 ? b64_decode_avx2_loop_u16(src, loop_end, dst, dn)
                        : b64_decode_avx2_loop_u8(src, loop_end, dst, dn);
        else if (isa & CSRT_X86_ISA_SSSE3)
            si = is_u16 ? b64_decode_ssse3_loop_u16(src, loop_end, dst, dn)
                        : b64_decode_ssse3_loop_u8(src, loop_end, dst, dn);
#else
        si = b64_decode_base_loop(src, loop_end, dst, dn, is_u16);
#endif
    }
    size_t di = (si >> 2) * 3;
    while (si < loop_end) {
        int32_t v0 = b64_decode_char(b64_read_src(src, si, is_u16));
        int32_t v1 = b64_decode_char(b64_read_src(src, si + 1, is_u16));
        int32_t v2 = b64_decode_char(b64_read_src(src, si + 2, is_u16));
        int32_t v3 = b64_decode_char(b64_read_src(src, si + 3, is_u16));
        if ((v0 | v1 | v2 | v3) < 0) goto invalid_data;
        dst[di] = (uint8_t)((v0 << 2) | (v1 >> 4));
        dst[di + 1] = (uint8_t)(((v1 & 0x0F) << 4) | (v2 >> 2));
        dst[di + 2] = (uint8_t)(((v2 & 0x03) << 6) | v3);
        si += 4;
        di += 3;
    }
    if (loop_end != src_len - tail_reserve) goto dst_too_small;
    if (si == src_len) {
        if (is_final) goto invalid_data;
        *consumed = (int32_t)si;
        *written = (int32_t)di;
        return (si != sn) ? B64_NEED_MORE_DATA : B64_DONE;
    }
    {
        uint16_t c0 = b64_read_src(src, si, is_u16);
        uint16_t c1 = b64_read_src(src, si + 1, is_u16);
        uint16_t c2 = b64_read_src(src, si + 2, is_u16);
        uint16_t c3 = b64_read_src(src, si + 3, is_u16);
        int32_t v0 = b64_decode_char(c0);
        int32_t v1 = b64_decode_char(c1);
        if ((v0 | v1) < 0) goto invalid_data;
        if (c3 != '=') {
            int32_t v2 = b64_decode_char(c2);
            int32_t v3 = b64_decode_char(c3);
            if ((v2 | v3) < 0) goto invalid_data;
            if (di + 3 > dn) goto dst_too_small;
            dst[di] = (uint8_t)((v0 << 2) | (v1 >> 4));
            dst[di + 1] = (uint8_t)(((v1 & 0x0F) << 4) | (v2 >> 2));
            dst[di + 2] = (uint8_t)(((v2 & 0x03) << 6) | v3);
            si += 4;
            di += 3;
        } else if (c2 != '=') {
            int32_t v2 = b64_decode_char(c2);
            if (v2 < 0 || (v2 & 0x03) != 0) goto invalid_data;
            if (di + 2 > dn) goto dst_too_small;
            dst[di] = (uint8_t)((v0 << 2) | (v1 >> 4));
            dst[di + 1] = (uint8_t)(((v1 & 0x0F) << 4) | (v2 >> 2));
            si += 4;
            di += 2;
        } else {
            if ((v1 & 0x0F) != 0) goto invalid_data;
            if (di + 1 > dn) goto dst_too_small;
            dst[di] = (uint8_t)((v0 << 2) | (v1 >> 4));
            si += 4;
            di += 1;
        }
        if (src_len != sn) goto invalid_data;
        *consumed = (int32_t)si;
        *written = (int32_t)di;
        return B64_DONE;
    }

dst_too_small:
    if ((src_len != sn && is_final) || ignore_ws) goto invalid_data;
    *consumed = (int32_t)si;
    *written = (int32_t)di;
    return B64_DST_TOO_SMALL;

invalid_data:
    *consumed = (int32_t)si;
    *written = (int32_t)di;
    if (!ignore_ws) return B64_INVALID_DATA;
    return b64_decode_ws_fallback(src, sn, dst, dn, consumed, written, is_final, is_u16);
}

// Mirrors .NET 11 Base64Helper.DecodeWithWhiteSpaceBlockwise, including the exact u8 vs u16
// trailing-whitespace consumed count on InvalidData.
static int32_t b64_decode_ws_blockwise(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written, int32_t is_final, int32_t is_u16)
{
    size_t elem_sz = is_u16 ? 2 : 1;
    int32_t status = B64_DONE;
    while (sn > 0) {
        if (b64_is_ws(b64_read_src(src, 0, is_u16))) {
            src += elem_sz;
            sn--;
            (*consumed)++;
            continue;
        }
        uint8_t buf8[4] = { 0 };
        uint16_t buf16[4] = { 0 };
        size_t i = 0, count = 0, ws_count = 0;
        while (i < sn && count < 4) {
            uint16_t ch = b64_read_src(src, i, is_u16);
            if (b64_is_ws(ch)) {
                ws_count++;
            } else {
                if (is_u16) buf16[count] = ch;
                else buf8[count] = (uint8_t)ch;
                count++;
            }
            i++;
        }
        src += i * elem_sz;
        sn -= i;
        int has_more = (sn >= 4);
        int local_final = !has_more;
        if (has_more) {
            uint16_t b2 = is_u16 ? buf16[2] : buf8[2];
            uint16_t b3 = is_u16 ? buf16[3] : buf8[3];
            if (b3 == '=' || b2 == '=') {
                has_more = 0;
                local_final = 1;
            }
        }
        if (local_final && !is_final) local_final = 0;
        int32_t c2 = 0, w2 = 0;
        status = b64_decode_core(is_u16 ? (const uint8_t*)buf16 : buf8, count, dst, dn, &c2, &w2, local_final, is_u16, 0);
        if (status != B64_DONE) return status;
        *consumed += (int32_t)ws_count + c2;
        *written += w2;
        if (!has_more) {
            if (!is_u16) {
                for (size_t k = 0; k < sn; k++) {
                    if (!b64_is_ws(src[k])) {
                        *consumed -= c2;
                        *written -= w2;
                        return B64_INVALID_DATA;
                    }
                    (*consumed)++;
                }
            } else {
                for (size_t k = 0; k < sn; k++) {
                    if (!b64_is_ws(b64_read_src(src, k, 1))) {
                        *consumed -= c2;
                        *written -= w2;
                        return B64_INVALID_DATA;
                    }
                }
                *consumed += (int32_t)sn;
            }
            break;
        }
        dst += (size_t)w2;
        dn -= (size_t)w2;
    }
    return status;
}

// Mirrors .NET 11 Base64Helper.<DecodeFrom>g__InvalidDataFallback|0_0.
static int32_t b64_decode_ws_fallback(
    const uint8_t* src, size_t sn, uint8_t* dst, size_t dn,
    int32_t* consumed, int32_t* written, int32_t is_final, int32_t is_u16)
{
    size_t elem_sz = is_u16 ? 2 : 1;
    src += (size_t)(*consumed) * elem_sz;
    sn -= (size_t)(*consumed);
    dst += (size_t)(*written);
    dn -= (size_t)(*written);
    int32_t status = B64_DONE;
    do {
        size_t idx = 0;
        while (idx < sn && b64_is_ws(b64_read_src(src, idx, is_u16))) idx++;
        if (idx == sn) {
            *consumed += (int32_t)sn;
            return B64_DONE;
        }
        if (idx == 0)
            return b64_decode_ws_blockwise(src, sn, dst, dn, consumed, written, is_final, is_u16);
        *consumed += (int32_t)idx;
        src += idx * elem_sz;
        sn -= idx;
        int32_t c2 = 0, w2 = 0;
        status = b64_decode_core(src, sn, dst, dn, &c2, &w2, is_final, is_u16, 0);
        *consumed += c2;
        *written += w2;
        if (status == B64_DONE || status == B64_NEED_MORE_DATA) return status;
        src += (size_t)c2 * elem_sz;
        sn -= (size_t)c2;
        dst += (size_t)w2;
        dn -= (size_t)w2;
    } while (sn > 0);
    return status;
}

int32_t csrt_base64_encode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final) {
    if (src_len <= 0) { *consumed = 0; *written = 0; return B64_DONE; }
    size_t sn = (size_t)src_len;
    size_t dn = dst_len > 0 ? (size_t)dst_len : 0;
#if defined(__x86_64__)
    if (sn >= 16 && dn >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (__builtin_expect(isa & CSRT_X86_ISA_AVX2, 1))
            return b64_encode_avx2_u8(src, sn, dst, dn, consumed, written, is_final);
        if (isa & CSRT_X86_ISA_SSSE3)
            return b64_encode_ssse3_u8(src, sn, dst, dn, consumed, written, is_final);
    }
#endif
    return b64_encode_base(src, sn, dst, dn, consumed, written, is_final, 0);
}

int32_t csrt_base64_encode_u16(const uint8_t* src, int32_t src_len, void* dst_raw, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final) {
    if (src_len <= 0) { *consumed = 0; *written = 0; return B64_DONE; }
    size_t sn = (size_t)src_len;
    size_t dn = dst_len > 0 ? (size_t)dst_len : 0;
    uint8_t* dst = (uint8_t*)dst_raw;
#if defined(__x86_64__)
    if (sn >= 16 && dn >= 16) {
        int32_t isa = csrt_x86_isa_fast();
        if (__builtin_expect(isa & CSRT_X86_ISA_AVX2, 1))
            return b64_encode_avx2_u16(src, sn, dst, dn, consumed, written, is_final);
        if (isa & CSRT_X86_ISA_SSSE3)
            return b64_encode_ssse3_u16(src, sn, dst, dn, consumed, written, is_final);
    }
#endif
    return b64_encode_base(src, sn, dst, dn, consumed, written, is_final, 1);
}

int32_t csrt_base64_decode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final) {
    if (src_len <= 0) { *consumed = 0; *written = 0; return B64_DONE; }
    size_t sn = (size_t)src_len;
    size_t dn = dst_len > 0 ? (size_t)dst_len : 0;
    return b64_decode_core(src, sn, dst, dn, consumed, written, is_final, 0, 1);
}

int32_t csrt_base64_decode_u16(const void* src_raw, int32_t src_len, uint8_t* dst, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final) {
    if (src_len <= 0) { *consumed = 0; *written = 0; return B64_DONE; }
    size_t sn = (size_t)src_len;
    size_t dn = dst_len > 0 ? (size_t)dst_len : 0;
    const uint8_t* src = (const uint8_t*)src_raw;
    return b64_decode_core(src, sn, dst, dn, consumed, written, is_final, 1, 1);
}
