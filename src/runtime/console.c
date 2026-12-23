// csrt console input, stderr output and environment helpers.
#define _POSIX_C_SOURCE 200809L
#include "csrt.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// One validating UTF-8 decoder for the whole runtime (csrt.c): stdin is untrusted input.
static csrt_String* utf8_to_string(const char* p, size_t n) { return csrt_string_from_utf8_n(p, n); }
void csrt_console_flush(void);

#if !defined(__wasi__)
extern bool csrt_runtime_hosted;
#ifdef _WIN32
size_t csrt_win32_read_raw(char* buf, size_t n);
void csrt_win32_write_raw(FILE* f, const char* buf, size_t n);
#else
void csrt_posix_write_raw(FILE* f, const char* buf, size_t n);
#endif
#endif

#ifdef _WIN32
static int64_t win32_read_line(char** line, size_t* cap, FILE* f, bool raw) {
    size_t n = 0;
    char ch;
    _lock_file(f);
    for (;;) {
        if (raw) {
            if (csrt_win32_read_raw(&ch, 1) != 1) break;
        } else {
            int c = _getc_nolock(f);
            if (c == EOF) break;
            ch = (char)c;
        }
        if (n >= SIZE_MAX - 2 || n >= (size_t)INT64_MAX) break;
        if (n + 2 > *cap) {
            if (*cap > SIZE_MAX / 2) break;
            size_t grown = *cap ? *cap * 2 : 128;
            char* p = realloc(*line, grown);
            if (!p) break;
            *line = p;
            *cap = grown;
        }
        (*line)[n++] = ch;
        if (ch == '\n') break;
    }
    _unlock_file(f);
    if (n == 0) return -1;
    (*line)[n] = 0;
    return (int64_t)n;
}

/// getline(3) for the UCRT, which has none.
static int64_t getline(char** line, size_t* cap, FILE* f) { return win32_read_line(line, cap, f, false); }
static int64_t read_line_raw(char** line, size_t* cap) { return win32_read_line(line, cap, stdin, true); }
#endif

static csrt_String* (*s_in_read_line_redirect)(void);
static int32_t (*s_in_read_redirect)(void);
void csrt_console_set_in_hooks(csrt_String* (*read_line)(void), int32_t (*read_char)(void)) {
    __atomic_store_n(&s_in_read_line_redirect, read_line, __ATOMIC_RELEASE);
    __atomic_store_n(&s_in_read_redirect, read_char, __ATOMIC_RELEASE);
}

/// Console.ReadLine(): null at end of input; strips "\n" / "\r\n".
csrt_String* csrt_console_read_line_raw(void) {
    csrt_console_flush();  // interactive prompts written with Console.Write must appear first
    char* line = NULL;
    size_t cap = 0;
#ifdef _WIN32
    int64_t n = csrt_runtime_hosted ? read_line_raw(&line, &cap) : getline(&line, &cap, stdin);
#else
    ssize_t n = getline(&line, &cap, stdin);
#endif
    if (n < 0) { free(line); return NULL; }
    if (n > 0 && line[n - 1] == '\n') n--;
    if (n > 0 && line[n - 1] == '\r') n--;
    csrt_String* s = utf8_to_string(line, (size_t)n);
    free(line);
    return s;
}

csrt_String* csrt_console_read_line(void) {
    csrt_String* (*hook)(void) = __atomic_load_n(&s_in_read_line_redirect, __ATOMIC_ACQUIRE);
    if (hook) return hook();
    return csrt_console_read_line_raw();
}

/// Console.Read(): next byte or -1 (ASCII input).
int32_t csrt_console_read_raw(void) {
    csrt_console_flush();
#ifdef _WIN32
    if (csrt_runtime_hosted) {
        unsigned char b;
        _lock_file(stdin);
        size_t got = csrt_win32_read_raw((char*)&b, 1);
        _unlock_file(stdin);
        return got == 1 ? (int32_t)b : -1;
    }
#endif
    int c = getchar();
    return c == EOF ? -1 : c;
}

int32_t csrt_console_read(void) {
    int32_t (*hook)(void) = __atomic_load_n(&s_in_read_redirect, __ATOMIC_ACQUIRE);
    if (hook) return hook();
    return csrt_console_read_raw();
}

/// Reads all remaining bytes from stdin into a NUL-terminated malloc'd buffer (caller frees).
char* csrt_console_read_stdin_bytes(size_t* out_len) {
    csrt_console_flush();
    size_t cap = 4096, n = 0;
    char* buf = malloc(cap);
    if (!buf) { csrt_throw_out_of_memory(NULL); return NULL; }
#ifdef _WIN32
    if (csrt_runtime_hosted) _lock_file(stdin);
#endif
    for (;;) {
        size_t avail = cap - 1 - n;
#ifdef _WIN32
        size_t got = csrt_runtime_hosted ? csrt_win32_read_raw(buf + n, avail) : fread(buf + n, 1, avail, stdin);
#else
        size_t got = fread(buf + n, 1, avail, stdin);
#endif
        if (got == 0) break;
        n += got;
        if (n == cap - 1) {
            if (cap > SIZE_MAX / 2) {
#ifdef _WIN32
                if (csrt_runtime_hosted) _unlock_file(stdin);
#endif
                free(buf);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            size_t next_cap = cap * 2;
            char* grown = realloc(buf, next_cap);
            if (!grown) {
#ifdef _WIN32
                if (csrt_runtime_hosted) _unlock_file(stdin);
#endif
                free(buf);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            buf = grown;
            cap = next_cap;
        }
    }
#ifdef _WIN32
    if (csrt_runtime_hosted) _unlock_file(stdin);
#endif
    buf[n] = 0;
    if (out_len) *out_len = n;
    return buf;
}

/// Console.In.ReadToEnd()
csrt_String* csrt_console_read_to_end(void) {
    size_t n = 0;
    char* buf = csrt_console_read_stdin_bytes(&n);
    if (!buf) return NULL;
    csrt_String* s = utf8_to_string(buf, n);
    free(buf);
    return s;
}

static void (*s_err_redirect)(const char*, size_t);
void csrt_console_set_err_hook(void (*hook)(const char*, size_t)) { __atomic_store_n(&s_err_redirect, hook, __ATOMIC_RELEASE); }

static void error_write_string_mode(csrt_String* s, bool raw) {
    csrt_console_flush();
    if (!s || s->length == 0 || (size_t)s->length > SIZE_MAX / 3) return;
    char local[1024];
    size_t cap = (size_t)s->length * 3;  // a UTF-16 unit is at most 3 UTF-8 bytes (a pair: 4 for 2)
    char* buf = cap <= sizeof local ? local : malloc(cap);
    if (!buf) return;
    size_t n = 0;
    for (int32_t i = 0; i < s->length; i++) {
        uint32_t cp = s->chars[i];
        if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < s->length && s->chars[i + 1] >= 0xDC00 && s->chars[i + 1] <= 0xDFFF)
            cp = 0x10000 + ((cp - 0xD800) << 10) + (s->chars[++i] - 0xDC00);
        else if (cp >= 0xD800 && cp <= 0xDFFF)
            cp = 0xFFFD;
        if (cp < 0x80) buf[n++] = (char)cp;
        else if (cp < 0x800) { buf[n++] = (char)(0xC0 | (cp >> 6)); buf[n++] = (char)(0x80 | (cp & 0x3F)); }
        else if (cp < 0x10000) { buf[n++] = (char)(0xE0 | (cp >> 12)); buf[n++] = (char)(0x80 | ((cp >> 6) & 0x3F)); buf[n++] = (char)(0x80 | (cp & 0x3F)); }
        else { buf[n++] = (char)(0xF0 | (cp >> 18)); buf[n++] = (char)(0x80 | ((cp >> 12) & 0x3F)); buf[n++] = (char)(0x80 | ((cp >> 6) & 0x3F)); buf[n++] = (char)(0x80 | (cp & 0x3F)); }
    }
    if (!raw) {
        void (*hook)(const char*, size_t) = __atomic_load_n(&s_err_redirect, __ATOMIC_ACQUIRE);
        if (hook) {
            hook(buf, n);
            if (buf != local) free(buf);
            return;
        }
    }
#ifdef _WIN32
    if (csrt_runtime_hosted) csrt_win32_write_raw(stderr, buf, n);
    else fwrite(buf, 1, n, stderr);
#elif !defined(__wasi__)
    if (csrt_runtime_hosted) csrt_posix_write_raw(stderr, buf, n);
    else fwrite(buf, 1, n, stderr);
#else
    fwrite(buf, 1, n, stderr);
#endif
    if (buf != local) free(buf);
}

void csrt_console_error_write_string_raw(csrt_String* s) { error_write_string_mode(s, true); }

/// Console.Error.Write(string): stdout is flushed first so interleaving matches a terminal. stderr is
/// unbuffered, so the text is encoded first and written with one call (one write(2), as .NET's
/// autoflushing Console.Error does), not a write per byte. Lone surrogates become U+FFFD, as on stdout.
void csrt_console_error_write_string(csrt_String* s) { error_write_string_mode(s, false); }

void csrt_console_flush(void) {
#if !defined(__wasi__)
    if (!csrt_runtime_hosted) fflush(stdout);
#else
    fflush(stdout);
#endif
}
