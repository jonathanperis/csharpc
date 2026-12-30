// libFuzzer harness for the input-handling, GC, reflection, and SIMD C surfaces in csrt.
// Number/date formatting and parsing, decimal, BigInteger, Base64/Hex/UTF-8/Uri, and JSON live in
// the differential fuzzer in tools/fuzz/corelib (see tools/fuzz/corelib.sh).
// The first input byte selects the target; the rest is the fuzz payload.
//
// The runtime raises C# exceptions (FormatException, ArgumentException, ...) with the Itanium
// unwinder; a C++ catch(...) catches those foreign exceptions, which is the *correct* outcome for
// bad input. Only sanitizer reports, crashes and hangs are bugs.
#include <algorithm>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

extern "C" {
#include "../../src/runtime/csrt.h"
#include "../../src/runtime/gc.h"

// Internal C exports not declared in csrt.h.
int32_t csrt_string_compare_ordinal(csrt_String* a, csrt_String* b);
csrt_String* csrt_string_new_from_utf16(const uint16_t* chars, int32_t length);
csrt_String* csrt_pinvoke_string_from_native(void* p, int32_t encoding, bool release);
csrt_String* csrt_pinvoke_byval_tstr_from_native(const void* src, int32_t size_const, int32_t encoding);

int32_t csrt_base64_encode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final);
int32_t csrt_base64_encode_u16(const uint8_t* src, int32_t src_len, void* dst_raw, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final);
int32_t csrt_base64_decode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final);
int32_t csrt_base64_decode_u16(const void* src_raw, int32_t src_len, uint8_t* dst, int32_t dst_len, int32_t* consumed, int32_t* written, int32_t is_final);

void csrt_hex_encode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, uint32_t casing);
void csrt_hex_encode_u16(const uint8_t* src, int32_t src_len, void* dst_raw, uint32_t casing);
int32_t csrt_hex_decode_u8(const uint8_t* src, int32_t src_len, uint8_t* dst, int32_t* processed);
int32_t csrt_hex_decode_u16(const void* src_raw, int32_t src_len, uint8_t* dst, int32_t* processed);

int32_t csrt_span_index_of_any_u8(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except);
int32_t csrt_span_index_of_any_u16(const uint16_t* p, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except);
int32_t csrt_span_last_index_of_any_u8(const uint8_t* p, int32_t length, uint8_t a, uint8_t b, uint8_t c, int32_t except);
int32_t csrt_span_last_index_of_any_u16(const void* data, int32_t length, uint16_t a, uint16_t b, uint16_t c, int32_t except);
int32_t csrt_span_count_u8(const uint8_t* p, int32_t length, uint8_t val);
int32_t csrt_span_count_u16(const void* data, int32_t length, uint16_t val);
int32_t csrt_span_count_u32(const void* data, int32_t length, uint32_t val);
int32_t csrt_span_index_of_span(const void* data, int32_t length, const void* needle, int32_t needle_length, int64_t element_size);

struct FuzzCharSpan { const uint16_t* ptr; int32_t length; };
void csrt_span_trim(const uint16_t* chars, int32_t length, int32_t mode, FuzzCharSpan* out);

void* csrt_type_find(csrt_String* name, bool ignore_case, const csrt_TypeInfoTable* table);
void* csrt_stopwatch_new(bool start);
void csrt_stopwatch_stop(void* sw);
int64_t csrt_stopwatch_elapsed_timespan(void* sw);
int64_t csrt_stopwatch_elapsed_ms(void* sw);
int64_t csrt_datetime_utc_now(void);
extern const csrt_ExceptionMethodTable csrt_MT_System_Exception;
}

static constexpr int32_t kStringUtf16 = 1;
static constexpr int32_t kStringUtf8 = 2;

static const csrt_MethodTable kMtObject = { nullptr, "System.Object", sizeof(csrt_Object), 0, nullptr, 0, 0 };
static const csrt_MethodTable kMtString = { &kMtObject, "System.String", sizeof(csrt_Object), 0, nullptr, 0, 0 };
static const csrt_MethodTable kMtListDef = { &kMtObject, "System.Collections.Generic.List`1", sizeof(csrt_Object), 0, nullptr, 0, 0 };

static const csrt_MethodTable* const kFuzzTypes[3] = { &kMtObject, &kMtString, &kMtListDef };
static const uint32_t kFuzzRefs[4] = { 0, 0, 0, 0 };
static const csrt_TypeNames kFuzzNames[3] = {
    { "System", "System.Private.CoreLib" },
    { "System", "System.Private.CoreLib" },
    { "System.Collections.Generic", "System.Private.CoreLib" },
};
static const csrt_TypeRecord kFuzzRecords[3] = {
    { 0, 0, 0, 0, 0, 0, 0, 0, 0 },
    { 0, 0, 1, 0, 0, 0, 0, 0, 1 },
    { CSRT_TI_GENERIC_DEFINITION, 0, 1, 0, 0, 0, 0, 0, 2 },
};
static const csrt_TypeInfoTable kFuzzTypeTable = {
    3, 3, 0, 0, kFuzzTypes, kFuzzRecords, kFuzzRefs, kFuzzNames, nullptr
};

static csrt_String* str(const uint8_t* data, size_t size) {
    return csrt_string_from_utf8_n(reinterpret_cast<const char*>(data), size);
}

extern "C" int LLVMFuzzerInitialize(int*, char***) {
    csrt_init(0, nullptr);
    return 0;
}

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* data, size_t size) {
    if (size < 1) return 0;
    uint8_t selector = *data++;
    size--;
    try {
        switch (selector % 6) {
            case 0: {  // UTF-8 decoding: length-delimited and NUL-terminated.
                str(data, size);
                std::string text(reinterpret_cast<const char*>(data), size);
                csrt_string_from_utf8(text.c_str());
                break;
            }
            case 1: {  // UTF-16 & UTF-8 P/Invoke string marshaling (release=false and release=true).
                int32_t u16_len = static_cast<int32_t>(size / 2);
                std::vector<uint16_t> units(static_cast<size_t>(u16_len) + 1, 0);
                if (u16_len > 0) std::memcpy(units.data(), data, static_cast<size_t>(u16_len) * 2);
                csrt_string_new_from_utf16(units.data(), u16_len);
                csrt_pinvoke_string_from_native(units.data(), kStringUtf16, false);
                csrt_pinvoke_byval_tstr_from_native(units.data(), u16_len + 1, kStringUtf16);

                void* owned_u16 = std::malloc((static_cast<size_t>(u16_len) + 1) * sizeof(uint16_t));
                if (owned_u16) {
                    std::memcpy(owned_u16, units.data(), (static_cast<size_t>(u16_len) + 1) * sizeof(uint16_t));
                    csrt_pinvoke_string_from_native(owned_u16, kStringUtf16, true);
                }

                std::vector<uint8_t> utf8(size + 1, 0);
                if (size > 0) std::memcpy(utf8.data(), data, size);
                csrt_pinvoke_string_from_native(utf8.data(), kStringUtf8, false);
                csrt_pinvoke_byval_tstr_from_native(utf8.data(), static_cast<int32_t>(size + 1), kStringUtf8);

                void* owned_u8 = std::malloc(size + 1);
                if (owned_u8) {
                    std::memcpy(owned_u8, utf8.data(), size + 1);
                    csrt_pinvoke_string_from_native(owned_u8, kStringUtf8, true);
                }
                break;
            }
            case 2: {  // Ordinal string primitives + span.c search/count/trim kernels (uncorrelated split byte).
                if (size < 1) break;
                uint8_t split_byte = *data++;
                size--;
                size_t cut = size > 0 ? static_cast<size_t>(split_byte) % (size + 1) : 0;
                csrt_String* a = str(data, cut);
                csrt_String* b = str(data + cut, size - cut);
                csrt_string_compare_ordinal(a, b);
                csrt_string_get_hash_code(a);
                csrt_string_equals(a, b);
                csrt_string_concat(a, b);

                int32_t len = static_cast<int32_t>(size);
                uint8_t c0 = size > 0 ? data[0] : 0;
                uint8_t c1 = size > 1 ? data[1] : c0;
                uint8_t c2 = size > 2 ? data[2] : c1;
                int32_t except = split_byte & 1;
                csrt_span_index_of_any_u8(data, len, c0, c1, c2, except);
                csrt_span_last_index_of_any_u8(data, len, c0, c1, c2, except);
                csrt_span_count_u8(data, len, c0);

                if (cut > 0 && cut <= size)
                    csrt_span_index_of_span(data, len, data, static_cast<int32_t>(cut), 1);

                int32_t u16_len = static_cast<int32_t>(size / 2);
                if (u16_len > 0) {
                    std::vector<uint16_t> u16(static_cast<size_t>(u16_len));
                    std::memcpy(u16.data(), data, static_cast<size_t>(u16_len) * 2);
                    uint16_t w0 = u16[0];
                    uint16_t w1 = u16_len > 1 ? u16[1] : w0;
                    uint16_t w2 = u16_len > 2 ? u16[2] : w1;
                    csrt_span_index_of_any_u16(u16.data(), u16_len, w0, w1, w2, except);
                    csrt_span_last_index_of_any_u16(u16.data(), u16_len, w0, w1, w2, except);
                    csrt_span_count_u16(u16.data(), u16_len, w0);
                    FuzzCharSpan trimmed{};
                    csrt_span_trim(u16.data(), u16_len, split_byte & 3, &trimmed);
                }
                int32_t u32_len = static_cast<int32_t>(size / 4);
                if (u32_len > 0) {
                    std::vector<uint32_t> u32(static_cast<size_t>(u32_len));
                    std::memcpy(u32.data(), data, static_cast<size_t>(u32_len) * 4);
                    csrt_span_count_u32(u32.data(), u32_len, u32[0]);
                }
                break;
            }
            case 3: {  // base64.c & hex.c encode/decode kernels.
                if (size < 1) break;
                uint8_t flags = *data++;
                size--;
                int32_t is_final = flags & 1;
                uint32_t casing = (flags >> 1) & 1;
                int32_t len = static_cast<int32_t>(size);
                int32_t enc_cap = ((len + 2) / 3) * 4 + 4;
                if (flags & 4) enc_cap = static_cast<int32_t>((flags >> 3) & 31);
                int32_t consumed = 0, written = 0;

                std::vector<uint8_t> enc_u8(static_cast<size_t>(std::max(enc_cap, 1)));
                csrt_base64_encode_u8(data, len, enc_u8.data(), enc_cap, &consumed, &written, is_final);

                std::vector<uint16_t> enc_u16(static_cast<size_t>(std::max(enc_cap, 1)));
                csrt_base64_encode_u16(data, len, enc_u16.data(), enc_cap, &consumed, &written, is_final);

                int32_t dec_cap = static_cast<int32_t>(size) + 4;
                if (flags & 8) dec_cap = static_cast<int32_t>(flags & 31);
                std::vector<uint8_t> dec(static_cast<size_t>(std::max(dec_cap, 1)));
                csrt_base64_decode_u8(data, len, dec.data(), dec_cap, &consumed, &written, is_final);

                int32_t u16_len = static_cast<int32_t>(size / 2);
                std::vector<uint16_t> u16_in(static_cast<size_t>(std::max(u16_len, 1)));
                if (u16_len > 0) std::memcpy(u16_in.data(), data, static_cast<size_t>(u16_len) * 2);
                csrt_base64_decode_u16(u16_in.data(), u16_len, dec.data(), dec_cap, &consumed, &written, is_final);

                if (len <= 256) {
                    std::vector<uint8_t> hex_u8(static_cast<size_t>(std::max(len * 2, 1)));
                    std::vector<uint16_t> hex_u16(static_cast<size_t>(std::max(len * 2, 1)));
                    csrt_hex_encode_u8(data, len, hex_u8.data(), casing);
                    csrt_hex_encode_u16(data, len, hex_u16.data(), casing);

                    int32_t processed = 0;
                    std::vector<uint8_t> hex_dec(static_cast<size_t>(std::max(len, 1)));
                    csrt_hex_decode_u8(data, len, hex_dec.data(), &processed);
                    csrt_hex_decode_u16(u16_in.data(), u16_len, hex_dec.data(), &processed);
                }
                break;
            }
            case 4: {  // GC allocator, weak handles, memberwise clone, and occasional full GC.
                if (size < 1) break;
                uint8_t sub = *data++;
                size--;
                csrt_String* s = str(data, std::min<size_t>(size, 128));
                csrt_Array* arr = csrt_new_array_primitive(sizeof(uint8_t), static_cast<int64_t>(std::min<size_t>(size, 256)));
                if (arr && size > 0) {
                    size_t copy = std::min<size_t>(size, 256);
                    std::memcpy(arr->data, data, copy);
                }
                if (s) csrt_object_memberwise_clone(s);
                if (arr) csrt_object_memberwise_clone(arr);

                int32_t ephemeron = (sub & 1) ? 1 : 0;
                intptr_t h = csrt_weak_alloc(s, arr, nullptr, ephemeron);
                (void)csrt_weak_target(h);
                if (ephemeron) (void)csrt_weak_value(h);
                if (sub & 2) csrt_weak_set(h, arr, s);
                if ((sub & 0xFC) == 0) csrt_gc_collect();
                (void)csrt_weak_target(h);
                if (ephemeron) (void)csrt_weak_value(h);
                csrt_weak_free(h);
                // Re-reading a freed generation-tagged handle must safely return NULL.
                (void)csrt_weak_target(h);
                csrt_weak_free(h);
                break;
            }
            case 5: {  // Reflection name lookup, exception HRESULT lookup, and Stopwatch/DateTime conversion.
                if (size < 1) break;
                uint8_t flags = *data++;
                size--;
                csrt_String* name = str(data, std::min<size_t>(size, 128));
                if (name) {
                    (void)csrt_type_find(name, (flags & 1) != 0, &kFuzzTypeTable);
                }
                void* ex = csrt_alloc(&csrt_MT_System_Exception.header, sizeof(csrt_Exception));
                if (ex) (void)csrt_exception_get_hresult(ex);
                void* sw = csrt_stopwatch_new((flags & 2) != 0);
                if (sw) {
                    (void)csrt_stopwatch_elapsed_timespan(sw);
                    (void)csrt_stopwatch_elapsed_ms(sw);
                    csrt_stopwatch_stop(sw);
                }
                (void)csrt_datetime_utc_now();
                break;
            }
        }
    } catch (...) {
        // A C# exception: the runtime rejected the input the way .NET does.
    }
    return 0;
}
