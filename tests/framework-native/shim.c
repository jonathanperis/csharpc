// A stand-in for .NET's libSystem.IO.Compression.Native (tests/framework-native.sh): CompressionNative_Crc32, which a zip archive's
// stored entries use, computed for real (zlib's CRC-32), and the zlib stream entry points System.IO.Compression's IL binds as
// stubs that report Z_STREAM_ERROR, so a program prints what .NET prints only when this archive is the one linked.
#include <stdint.h>

uint32_t CompressionNative_Crc32(uint32_t crc, uint8_t* buffer, int32_t len) {
    crc = ~crc;
    for (int32_t i = 0; i < len; i++) {
        crc ^= buffer[i];
        for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
    }
    return ~crc;
}

#define Z_STREAM_ERROR (-2)
int32_t CompressionNative_DeflateInit2_(void* stream, int32_t level, int32_t method, int32_t windowBits, int32_t memLevel, int32_t strategy) {
    (void)stream; (void)level; (void)method; (void)windowBits; (void)memLevel; (void)strategy;
    return Z_STREAM_ERROR;
}
int32_t CompressionNative_Deflate(void* stream, int32_t flush) { (void)stream; (void)flush; return Z_STREAM_ERROR; }
int32_t CompressionNative_DeflateEnd(void* stream) { (void)stream; return Z_STREAM_ERROR; }
int32_t CompressionNative_InflateInit2_(void* stream, int32_t windowBits) { (void)stream; (void)windowBits; return Z_STREAM_ERROR; }
int32_t CompressionNative_Inflate(void* stream, int32_t flush) { (void)stream; (void)flush; return Z_STREAM_ERROR; }
int32_t CompressionNative_InflateReset2_(void* stream, int32_t windowBits) { (void)stream; (void)windowBits; return Z_STREAM_ERROR; }
int32_t CompressionNative_InflateEnd(void* stream) { (void)stream; return Z_STREAM_ERROR; }
