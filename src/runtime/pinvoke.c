// csrt P/Invoke support: library resolution (dlopen/dlsym with .NET's probing rules), last-error
// capture, and the few legacy [DllImport] marshalling helpers codegen needs. Modern [LibraryImport]
// marshalling is C# (source-generated stubs + corelib marshallers), not this file.
#define _GNU_SOURCE
#include "csrt.h"

#if defined(_WIN32)
#include <windows.h>
#include <objbase.h>  // CoTaskMemFree (ole32)
#elif !defined(__wasi__)
#include <dlfcn.h>
#include <unistd.h>
#ifdef __APPLE__
#include <mach-o/dyld.h>
#endif
#endif
#include <errno.h>
#include <fcntl.h>
#if !defined(_WIN32) && !defined(__wasi__)
#include <sys/ioctl.h>
#endif
#include "csrt_pthread.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

extern const csrt_ExceptionMethodTable csrt_MT_System_DllNotFoundException;
extern const csrt_ExceptionMethodTable csrt_MT_System_EntryPointNotFoundException;

static _Thread_local int s_last_pinvoke_error;

/// open(2) for the corelib: variadic, so it can't be bound as a plain three-argument P/Invoke
/// (Apple arm64 passes variadic arguments on the stack, not in registers).
int32_t csrt_open(const char* path, int32_t flags, int32_t mode) { return open(path, flags, (mode_t)mode); }

#ifndef _WIN32
/// fcntl(2) with an int or a pointer argument, for the corelib's libSystem.Native contract (corelib/IO/SystemNative.cs):
/// variadic too, for the same reason.
int32_t csrt_fcntl_int(int32_t fd, int32_t command, int32_t argument) { return fcntl(fd, command, argument); }
int32_t csrt_fcntl_ptr(int32_t fd, int32_t command, void* argument) { return fcntl(fd, command, argument); }
#endif
#if !defined(_WIN32) && !defined(__wasi__)
/// ioctl(2) with a pointer argument (FIONREAD, SIOCATMARK) for the socket contract (corelib/Net/SystemNative.Net.cs): variadic as well.
int32_t csrt_ioctl_ptr(int32_t fd, unsigned long request, void* argument) { return ioctl(fd, request, argument); }
#endif

#ifdef _WIN32
// SetLastError=true on Windows captures the Win32 last error (GetLastError), not errno.
void csrt_pinvoke_clear_errno(void) { SetLastError(0); }
void csrt_pinvoke_save_errno(void) { s_last_pinvoke_error = (int)GetLastError(); }
int32_t csrt_get_last_system_error(void) { return (int32_t)GetLastError(); }
void csrt_set_last_system_error(int32_t error) { SetLastError((DWORD)error); }
#else
void csrt_pinvoke_clear_errno(void) { errno = 0; }
void csrt_pinvoke_save_errno(void) { s_last_pinvoke_error = errno; }
int32_t csrt_get_last_system_error(void) { return errno; }
void csrt_set_last_system_error(int32_t error) { errno = error; }
#endif
int32_t csrt_get_last_pinvoke_error(void) { return s_last_pinvoke_error; }
void csrt_set_last_pinvoke_error(int32_t error) { s_last_pinvoke_error = error; }

// ---------------------------------------------------------------------------------------------
// Library loading. .NET on Linux probes, for DllImport("foo"): foo.so, libfoo.so, foo, libfoo
// (names containing a path or a suffix are tried as given first); macOS the same with .dylib.
// Windows: foo.dll, then foo (a name already ending in .dll or .exe is tried as given first).
// ---------------------------------------------------------------------------------------------
#if defined(_WIN32)
#define LIBRARY_SUFFIX ".dll"
#elif defined(__APPLE__)
#define LIBRARY_SUFFIX ".dylib"
#define DLL_NOT_FOUND_HINT "consider setting the DYLD_PRINT_LIBRARIES environment variable: \n%s"
#else
#define LIBRARY_SUFFIX ".so"
#define DLL_NOT_FOUND_HINT "consider using a tool like strace. If you're using glibc, consider setting the LD_DEBUG environment variable: \n%s"
#endif
typedef struct { char* name; void* handle; bool app_first; } Library;
static Library* s_libraries;
static int s_library_count, s_library_cap;
static pthread_mutex_t s_library_lock = PTHREAD_MUTEX_INITIALIZER;

static csrt_String* message(const char* format, const char* a, const char* b) {
    char buffer[1024];
    snprintf(buffer, sizeof buffer, format, a, b);
    return csrt_string_from_utf8(buffer);
}

#ifdef _WIN32
#ifndef LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR
#define LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR    0x00000100
#endif
#ifndef LOAD_LIBRARY_SEARCH_APPLICATION_DIR
#define LOAD_LIBRARY_SEARCH_APPLICATION_DIR 0x00000200
#endif
#ifndef LOAD_LIBRARY_SEARCH_USER_DIRS
#define LOAD_LIBRARY_SEARCH_USER_DIRS       0x00000400
#endif
#ifndef LOAD_LIBRARY_SEARCH_SYSTEM32
#define LOAD_LIBRARY_SEARCH_SYSTEM32        0x00000800
#endif
#ifndef LOAD_LIBRARY_SEARCH_DEFAULT_DIRS
#define LOAD_LIBRARY_SEARCH_DEFAULT_DIRS    0x00001000
#endif

static DWORD s_load_error;  // under s_library_lock

static DWORD win32_load_flags(const char* name, bool app_first) {
    if ((name[0] && name[1] == ':') || (name[0] == '\\' && name[1] == '\\'))
        return LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS;
    if (strchr(name, '/') || strchr(name, '\\'))
        return 0;  // LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR rejects relative paths with ERROR_INVALID_PARAMETER
    return app_first
        ? (LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_USER_DIRS | LOAD_LIBRARY_SEARCH_SYSTEM32)
        : (LOAD_LIBRARY_SEARCH_USER_DIRS | LOAD_LIBRARY_SEARCH_SYSTEM32);
}

static void* try_open(const char* name, bool app_first) {
    wchar_t wide[1024];
    if (!MultiByteToWideChar(CP_UTF8, 0, name, -1, wide, 1024)) return NULL;
    HMODULE module = LoadLibraryExW(wide, NULL, win32_load_flags(name, app_first));
    if (!module && !s_load_error) s_load_error = GetLastError();
    return module;
}

static bool ends_with(const char* s, const char* suffix) {
    size_t n = strlen(s), m = strlen(suffix);
    return n >= m && _stricmp(s + n - m, suffix) == 0;
}

static void* load_library_win32(const char* name, uint8_t throw_on_error, bool app_first) {
    if (!name) return NULL;
    pthread_mutex_lock(&s_library_lock);
    for (int i = 0; i < s_library_count; i++)
        if (strcmp(s_libraries[i].name, name) == 0 && s_libraries[i].app_first == app_first) { void* h = s_libraries[i].handle; pthread_mutex_unlock(&s_library_lock); return h; }
    s_load_error = 0;
    void* handle = NULL;
    char candidate[1024];
    if (ends_with(name, ".dll") || ends_with(name, ".exe")) handle = try_open(name, app_first);
    if (!handle) {
        int n = snprintf(candidate, sizeof candidate, "%s.dll", name);
        if (n > 0 && (size_t)n < sizeof candidate) handle = try_open(candidate, app_first);
    }
    if (!handle) handle = try_open(name, app_first);
    if (handle) {
        char* copy = _strdup(name);
        if (!copy) {
            FreeLibrary((HMODULE)handle);
            pthread_mutex_unlock(&s_library_lock);
            csrt_throw_out_of_memory(NULL);
            return NULL;
        }
        if (s_library_count == s_library_cap) {
            size_t next_cap = s_library_cap ? (size_t)s_library_cap * 2 : 8;
            if (next_cap > (size_t)INT32_MAX || next_cap > SIZE_MAX / sizeof *s_libraries) {
                free(copy);
                FreeLibrary((HMODULE)handle);
                pthread_mutex_unlock(&s_library_lock);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            Library* grown = realloc(s_libraries, sizeof *s_libraries * next_cap);
            if (!grown) {
                free(copy);
                FreeLibrary((HMODULE)handle);
                pthread_mutex_unlock(&s_library_lock);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            s_libraries = grown;
            s_library_cap = (int)next_cap;
        }
        s_libraries[s_library_count++] = (Library){ copy, handle, app_first };
    }
    DWORD error = s_load_error;
    pthread_mutex_unlock(&s_library_lock);
    if (!handle && throw_on_error) {
        // .NET: "Unable to load DLL 'x' or one of its dependencies: <system message> (0x8007007E)"
        char text[512] = "";
        DWORD n = FormatMessageA(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, NULL, error,
                                 MAKELANGID(LANG_NEUTRAL, SUBLANG_DEFAULT), text, sizeof text, NULL);
        while (n > 0 && (text[n - 1] == '\n' || text[n - 1] == '\r' || text[n - 1] == ' ')) text[--n] = 0;
        char buffer[1024];
        snprintf(buffer, sizeof buffer, "Unable to load DLL '%s' or one of its dependencies: %s (0x%08lX)",
                 name, text, (unsigned long)HRESULT_FROM_WIN32(error));
        csrt_throw(&csrt_MT_System_DllNotFoundException.header, csrt_string_from_utf8(buffer));
    }
    return handle;
}

void* csrt_pinvoke_load_library(const char* name, uint8_t throw_on_error) {
    return load_library_win32(name, throw_on_error, true);
}

static void* find_symbol(void* handle, const char* entry) { return (void*)GetProcAddress((HMODULE)handle, entry); }
#define LIBRARY_KIND "DLL"
#else
#ifdef __wasi__
// WASI has no dynamic libraries: csharpc rejects DllImports of other libraries at compile time, and
// NativeLibrary.Load fails here (DllNotFoundException).
static void* try_open(const char* name) { (void)name; return NULL; }
static void* find_symbol(void* handle, const char* entry) { (void)handle; (void)entry; return NULL; }
#define dlerror() "WebAssembly (WASI) has no dynamic libraries"
#else
static void* try_open(const char* name) { return dlopen(name, RTLD_LAZY | RTLD_LOCAL); }
static void* find_symbol(void* handle, const char* entry) { return dlsym(handle, entry); }
#endif
#define LIBRARY_KIND "shared library"

/// The directory of the executable, with its trailing '/', or NULL (WASI, or the path is unknown).
static const char* app_directory(void) {
    static char directory[4096];
    static int state;  // 0: not yet read, 1: known, -1: unknown; read under s_library_lock
    if (state == 0) {
        state = -1;
#if defined(__wasi__)
#elif defined(__APPLE__)
        char path[4096];
        uint32_t size = sizeof path;
        if (_NSGetExecutablePath(path, &size) == 0 && realpath(path, directory)) state = 1;
#else
        ssize_t n = readlink("/proc/self/exe", directory, sizeof directory - 1);
        if (n > 0 && (size_t)n < sizeof directory - 1) { directory[n] = 0; state = 1; }
#endif
        if (state == 1) {
            char* slash = strrchr(directory, '/');
            if (slash) slash[1] = 0; else state = -1;
        }
    }
    return state == 1 ? directory : NULL;
}

/// .NET's name variations of DllImport("foo") in one directory ("" is the system's search): a name with a path
/// or suffix as given, foo.so, libfoo.so, foo, libfoo.
static void* open_variants(const char* directory, const char* name) {
    void* handle = NULL;
    char candidate[2048];
    bool has_suffix = strstr(name, LIBRARY_SUFFIX) != NULL;
    bool lib = strncmp(name, "lib", 3) == 0;
    int n;
    if (strchr(name, '/') || has_suffix) {
        n = snprintf(candidate, sizeof candidate, "%s%s", directory, name);
        if (n >= 0 && (size_t)n < sizeof candidate) handle = try_open(candidate);
    }
    if (!handle) {
        n = snprintf(candidate, sizeof candidate, "%s%s" LIBRARY_SUFFIX, directory, name);
        if (n >= 0 && (size_t)n < sizeof candidate) handle = try_open(candidate);
    }
    if (!handle && !lib) {
        n = snprintf(candidate, sizeof candidate, "%slib%s" LIBRARY_SUFFIX, directory, name);
        if (n >= 0 && (size_t)n < sizeof candidate) handle = try_open(candidate);
    }
    if (!handle) {
        n = snprintf(candidate, sizeof candidate, "%s%s", directory, name);
        if (n >= 0 && (size_t)n < sizeof candidate) handle = try_open(candidate);
    }
    if (!handle && !lib) {
        n = snprintf(candidate, sizeof candidate, "%slib%s", directory, name);
        if (n >= 0 && (size_t)n < sizeof candidate) handle = try_open(candidate);
    }
    return handle;
}

static void* load_library(const char* name, bool throw_on_error, bool app_first) {
    if (!name) return NULL;
    pthread_mutex_lock(&s_library_lock);
    for (int i = 0; i < s_library_count; i++)
        if (strcmp(s_libraries[i].name, name) == 0 && s_libraries[i].app_first == app_first) { void* h = s_libraries[i].handle; pthread_mutex_unlock(&s_library_lock); return h; }
    void* handle = NULL;
    // A P/Invoke looks next to the application first (DllImportSearchPath.AssemblyDirectory, .NET's default): where
    // csharpc puts the native libraries of the program's packages; then the system's search. NativeLibrary.Load
    // takes the name to the system loader as it is.
    if (app_first && !strchr(name, '/') && app_directory()) handle = open_variants(app_directory(), name);
    if (!handle) handle = open_variants("", name);
    if (handle) {
        char* copy = strdup(name);
        if (!copy) {
#ifndef __wasi__
            dlclose(handle);
#endif
            pthread_mutex_unlock(&s_library_lock);
            csrt_throw_out_of_memory(NULL);
            return NULL;
        }
        if (s_library_count == s_library_cap) {
            size_t next_cap = s_library_cap ? (size_t)s_library_cap * 2 : 8;
            if (next_cap > (size_t)INT32_MAX || next_cap > SIZE_MAX / sizeof *s_libraries) {
                free(copy);
#ifndef __wasi__
                dlclose(handle);
#endif
                pthread_mutex_unlock(&s_library_lock);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            Library* grown = realloc(s_libraries, sizeof *s_libraries * next_cap);
            if (!grown) {
                free(copy);
#ifndef __wasi__
                dlclose(handle);
#endif
                pthread_mutex_unlock(&s_library_lock);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            s_libraries = grown;
            s_library_cap = (int)next_cap;
        }
        s_libraries[s_library_count++] = (Library){ copy, handle, app_first };
    }
    const char* error = handle ? NULL : dlerror();
    pthread_mutex_unlock(&s_library_lock);
    if (!handle && throw_on_error)
        csrt_throw(&csrt_MT_System_DllNotFoundException.header,
                   message("Unable to load shared library '%s' or one of its dependencies. In order to help diagnose loading "
                           "problems, " DLL_NOT_FOUND_HINT, name, error ? error : ""));
    return handle;
}

void* csrt_pinvoke_load_library(const char* name, uint8_t throw_on_error) { return load_library(name, throw_on_error != 0, false); }
// NativeLibrary.Load(name, assembly, searchPath): next to the application first when the search includes
// DllImportSearchPath.AssemblyDirectory (the default), as a P/Invoke of that assembly would.
void* csrt_pinvoke_load_library_from(const char* name, uint8_t throw_on_error, uint8_t app_first) { return load_library(name, throw_on_error != 0, app_first != 0); }
static void* load_library_for_pinvoke(const char* name) { return load_library(name, true, true); }
#endif
#ifdef _WIN32
// LoadLibrary searches the application's directory itself.
static void* load_library_for_pinvoke(const char* name) { return csrt_pinvoke_load_library(name, 1); }
void* csrt_pinvoke_load_library_from(const char* name, uint8_t throw_on_error, uint8_t app_first) {
    return load_library_win32(name, throw_on_error, app_first != 0);
}
#endif

/// Resolves `entry` in `library` (DllImport lazy binding); throws like .NET on failure.
void* csrt_pinvoke_resolve(const char* library, const char* entry) {
    void* handle = load_library_for_pinvoke(library);
    if (!handle) return NULL;  // wasm32 polling: DllNotFoundException already pending
    void* symbol = find_symbol(handle, entry);
    if (!symbol)
        csrt_throw(&csrt_MT_System_EntryPointNotFoundException.header,
                   message("Unable to find an entry point named '%s' in " LIBRARY_KIND " '%s'.", entry, library));
    return symbol;
}

/// A statically linked (weak) P/Invoke target that the linker didn't find.
CSRT_THROWS void csrt_pinvoke_missing_entry(const char* library, const char* entry) {
    csrt_throw(&csrt_MT_System_EntryPointNotFoundException.header,
               message("Unable to find an entry point named '%s' in " LIBRARY_KIND " '%s'.", entry, library));
}

void* csrt_native_library_get_export(void* handle, const char* entry, uint8_t throw_on_error) {
    void* symbol = (handle && entry) ? find_symbol(handle, entry) : NULL;
    if (!symbol && throw_on_error)
        csrt_throw(&csrt_MT_System_EntryPointNotFoundException.header,
                   message("Unable to find an entry point named '%s' in " LIBRARY_KIND ".%s", entry ? entry : "", ""));
    return symbol;
}

// ---------------------------------------------------------------------------------------------
// Legacy [DllImport] string marshalling: NUL-terminated native copies, freed by the stub after the
// call. Encodings (ModuleCodeGen.StringAnsi/Utf16/Utf8): Ansi is the system ANSI code page on
// Windows (CP_ACP, with DllImport's default best-fit mapping) and UTF-8 elsewhere, as in .NET;
// LPUTF8Str is UTF-8 everywhere. Returned native strings are copied and released with
// CoTaskMemFree, which is free() on Unix.
// ---------------------------------------------------------------------------------------------
enum { STRING_ANSI = 0, STRING_UTF16 = 1, STRING_UTF8 = 2 };

#ifdef _WIN32
static void* alloc_pinvoke_mem(size_t bytes, bool cotask) {
    return cotask ? CoTaskMemAlloc(bytes ? bytes : 1) : malloc(bytes ? bytes : 1);
}

static void* ansi_to_native(const uint16_t* chars, int32_t length, bool cotask, size_t min_bytes) {
    int n = length ? WideCharToMultiByte(CP_ACP, 0, (LPCWCH)chars, length, NULL, 0, NULL, NULL) : 0;
    if (n < 0 || (size_t)n == SIZE_MAX) { csrt_throw_out_of_memory(NULL); return NULL; }
    size_t alloc_size = (size_t)n + 1;
    if (alloc_size < min_bytes) alloc_size = min_bytes;
    char* out = alloc_pinvoke_mem(alloc_size, cotask);
    if (!out) { csrt_throw_out_of_memory(NULL); return NULL; }
    if (n) WideCharToMultiByte(CP_ACP, 0, (LPCWCH)chars, length, out, n, NULL, NULL);
    memset(out + n, 0, alloc_size - (size_t)n);
    return out;
}

static csrt_String* ansi_from_native_n(const char* p, int bytes) {
    int n = bytes ? MultiByteToWideChar(CP_ACP, 0, p, bytes, NULL, 0) : 0;
    csrt_String* s = csrt_string_alloc_checked(n);
    if (n) MultiByteToWideChar(CP_ACP, 0, p, bytes, (LPWSTR)s->chars, n);
    return s;
}
#else
static void* alloc_pinvoke_mem(size_t bytes, bool cotask) {
    (void)cotask;
    return malloc(bytes ? bytes : 1);
}
#endif

void csrt_pinvoke_free_cotask(void* p) {
#ifdef _WIN32
    if (p) CoTaskMemFree(p);
#else
    free(p);
#endif
}

void* csrt_pinvoke_alloc_cotask(int64_t bytes) {
    if (bytes < 0 || (uint64_t)bytes > SIZE_MAX) { csrt_throw_out_of_memory(NULL); return NULL; }
    void* p = alloc_pinvoke_mem(bytes ? (size_t)bytes : 1, true);
    if (!p) { csrt_throw_out_of_memory(NULL); return NULL; }
    return p;
}

static size_t encode_utf16_to_utf8(const uint16_t* chars, int32_t length, unsigned char* out, size_t max_bytes) {
    size_t n = 0;
    for (int32_t i = 0; i < length; i++) {
        uint32_t cp = chars[i];
        if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < length && chars[i + 1] >= 0xDC00 && chars[i + 1] <= 0xDFFF)
            cp = 0x10000 + ((cp - 0xD800) << 10) + (chars[++i] - 0xDC00);
        else if (cp >= 0xD800 && cp <= 0xDFFF) cp = 0xFFFD;
        unsigned char tmp[4];
        size_t need;
        if (cp < 0x80) { tmp[0] = (unsigned char)cp; need = 1; }
        else if (cp < 0x800) { tmp[0] = (unsigned char)(0xC0 | (cp >> 6)); tmp[1] = (unsigned char)(0x80 | (cp & 0x3F)); need = 2; }
        else if (cp < 0x10000) {
            tmp[0] = (unsigned char)(0xE0 | (cp >> 12)); tmp[1] = (unsigned char)(0x80 | ((cp >> 6) & 0x3F));
            tmp[2] = (unsigned char)(0x80 | (cp & 0x3F)); need = 3;
        } else {
            tmp[0] = (unsigned char)(0xF0 | (cp >> 18)); tmp[1] = (unsigned char)(0x80 | ((cp >> 12) & 0x3F));
            tmp[2] = (unsigned char)(0x80 | ((cp >> 6) & 0x3F)); tmp[3] = (unsigned char)(0x80 | (cp & 0x3F)); need = 4;
        }
        if (n + need > max_bytes) break;
        memcpy(out + n, tmp, need);
        n += need;
    }
    return n;
}

static void* chars_to_native(const uint16_t* chars, int32_t length, int32_t encoding, bool cotask, size_t min_bytes) {
    if (length < 0) { csrt_throw_out_of_memory(NULL); return NULL; }
#ifdef _WIN32
    if (encoding == STRING_ANSI) return ansi_to_native(chars, length, cotask, min_bytes);
#endif
    if (encoding == STRING_UTF16) {
        if ((size_t)length >= SIZE_MAX / sizeof(uint16_t)) { csrt_throw_out_of_memory(NULL); return NULL; }
        size_t need = sizeof(uint16_t) * ((size_t)length + 1);
        size_t alloc_bytes = need > min_bytes ? need : min_bytes;
        uint16_t* p = alloc_pinvoke_mem(alloc_bytes, cotask);
        if (!p) { csrt_throw_out_of_memory(NULL); return NULL; }
        if (length > 0) memcpy(p, chars, sizeof(uint16_t) * (size_t)length);
        memset((unsigned char*)p + sizeof(uint16_t) * (size_t)length, 0, alloc_bytes - sizeof(uint16_t) * (size_t)length);
        return p;
    }
    if ((size_t)length > (SIZE_MAX - 1) / 3) { csrt_throw_out_of_memory(NULL); return NULL; }
    size_t cap = (size_t)length * 3 + 1;
    if (cap < min_bytes) cap = min_bytes;
    unsigned char* out = alloc_pinvoke_mem(cap, cotask);
    if (!out) { csrt_throw_out_of_memory(NULL); return NULL; }
    size_t n = encode_utf16_to_utf8(chars, length, out, cap - 1);
    memset(out + n, 0, cap - n);
    return out;
}

void* csrt_pinvoke_string_to_native(csrt_String* s, int32_t encoding) {
    return s ? chars_to_native(s->chars, s->length, encoding, false, 0) : NULL;
}

void* csrt_pinvoke_string_to_cotask(csrt_String* s, int32_t encoding) {
    return s ? chars_to_native(s->chars, s->length, encoding, true, 0) : NULL;
}

void* csrt_pinvoke_sb_to_native(csrt_String* content, int32_t capacity, int32_t encoding, bool is_in) {
    size_t unit = encoding == STRING_UTF16 ? 2 : 4;
    size_t cap = (size_t)(capacity > 0 ? capacity : 0);
    if (cap >= SIZE_MAX / unit) { csrt_throw_out_of_memory(NULL); return NULL; }
    size_t min_bytes = (cap + 1) * unit;
    if (min_bytes < 16) min_bytes = 16;
    if (!is_in || !content) {
        void* buf = alloc_pinvoke_mem(min_bytes, false);
        if (!buf) { csrt_throw_out_of_memory(NULL); return NULL; }
        memset(buf, 0, min_bytes);
        return buf;
    }
    return chars_to_native(content->chars, content->length, encoding, false, min_bytes);
}

void csrt_pinvoke_free(void* p) { free(p); }

csrt_String* csrt_pinvoke_string_from_native(void* p, int32_t encoding, bool release) {
    if (!p) return NULL;
    csrt_String* s;
#ifdef _WIN32
    if (encoding == STRING_ANSI) {
        size_t len = strlen((const char*)p);
        if (len > (size_t)INT32_MAX) {
            if (release) CoTaskMemFree(p);
            csrt_throw_out_of_memory(NULL);
            return NULL;
        }
        s = ansi_from_native_n(p, (int)len);
        if (release) CoTaskMemFree(p);
        return s;
    }
#endif
    if (encoding == STRING_UTF16) {
        const unsigned char* bytes = (const unsigned char*)p;
        int64_t n = 0;  // 64-bit: a native string longer than .NET's limit is OutOfMemoryException, not a wrap
        for (;;) {
            uint16_t unit;
            memcpy(&unit, bytes + (size_t)n * sizeof(uint16_t), sizeof(unit));
            if (unit == 0) break;
            if (n >= INT32_MAX) {
                if (release) csrt_pinvoke_free_cotask(p);
                csrt_throw_out_of_memory(NULL);
                return NULL;
            }
            n++;
        }
        s = csrt_string_alloc_checked(n);
        if (!s) {
            if (release) csrt_pinvoke_free_cotask(p);
            return NULL;
        }
        if (n > 0) memcpy(s->chars, p, sizeof(uint16_t) * (size_t)n);
    } else {
        s = csrt_string_from_utf8(p);
    }
    if (release) csrt_pinvoke_free_cotask(p);
    return s;
}

void csrt_pinvoke_byval_tstr_to_native(csrt_String* s, void* dest, int32_t size_const, int32_t encoding) {
    if (size_const <= 0) return;
    if (encoding == STRING_UTF16) {
        uint16_t* d = (uint16_t*)dest;
        if (!s) { d[0] = 0; return; }
        int32_t copy = s->length < size_const - 1 ? s->length : size_const - 1;
        if (copy > 0) memcpy(d, s->chars, (size_t)copy * 2);
        d[copy] = 0;
        return;
    }
    unsigned char* d = (unsigned char*)dest;
    if (!s) { d[0] = 0; return; }
#ifdef _WIN32
    if (encoding == STRING_ANSI) {
        int n = s->length ? WideCharToMultiByte(CP_ACP, 0, (LPCWCH)s->chars, s->length, (LPSTR)d, size_const - 1, NULL, NULL) : 0;
        if (n < 0) n = 0;
        if (n >= size_const) n = size_const - 1;
        d[n] = 0;
        return;
    }
#endif
    size_t n = encode_utf16_to_utf8(s->chars, s->length, d, (size_t)(size_const - 1));
    d[n] = 0;
}

csrt_String* csrt_pinvoke_byval_tstr_from_native(const void* src, int32_t size_const, int32_t encoding) {
    if (size_const <= 0) return csrt_string_empty_object();
    if (encoding == STRING_UTF16) {
        const unsigned char* bytes = (const unsigned char*)src;
        int32_t n = 0;
        while (n < size_const) {
            uint16_t unit;
            memcpy(&unit, bytes + (size_t)n * sizeof(uint16_t), sizeof(unit));
            if (unit == 0) break;
            n++;
        }
        csrt_String* s = csrt_string_alloc_checked(n);
        if (!s) return NULL;
        if (n > 0) memcpy(s->chars, src, (size_t)n * sizeof(uint16_t));
        return s;
    }
    const char* p = (const char*)src;
    size_t n = 0;
    while (n < (size_t)size_const && p[n]) n++;
#ifdef _WIN32
    if (encoding == STRING_ANSI) return ansi_from_native_n(p, (int)n);
#endif
    return csrt_string_from_utf8_n(p, n);
}

void* csrt_pinvoke_char_array_to_ansi(csrt_Array* arr, bool is_in) {
    if (!arr) return NULL;
    if (arr->length < 0 || (uint64_t)arr->length > INT32_MAX || (uint64_t)arr->length > (SIZE_MAX - 2) / 4) {
        csrt_throw_out_of_memory(NULL);
        return NULL;
    }
    int32_t len = (int32_t)arr->length;
    size_t min_bytes = (size_t)len * 4 + 2;
    if (min_bytes < 16) min_bytes = 16;
    if (!is_in) {
        unsigned char* buf = alloc_pinvoke_mem(min_bytes, false);
        if (!buf) { csrt_throw_out_of_memory(NULL); return NULL; }
        memset(buf, 0, min_bytes);
        return buf;
    }
    return chars_to_native((const uint16_t*)arr->data, len, STRING_ANSI, false, min_bytes);
}

void csrt_pinvoke_char_array_from_ansi(void* buf, csrt_Array* arr) {
    if (!buf || !arr || arr->length <= 0) return;
    int64_t len = arr->length;
    int32_t max_bytes = len > (INT32_MAX - 1) / 4 ? INT32_MAX : (int32_t)(len * 4 + 1);
    csrt_String* s = csrt_pinvoke_byval_tstr_from_native(buf, max_bytes, STRING_ANSI);
    int64_t copy = s->length < len ? s->length : len;
    uint16_t* dst = (uint16_t*)arr->data;
    if (copy > 0) memcpy(dst, s->chars, (size_t)copy * 2);
    if (copy < len) dst[copy] = 0;
}

/// string from a char*/length (new string(char*, int, int) and Marshal.PtrToStringUni).
csrt_String* csrt_string_new_from_utf16(const uint16_t* chars, int32_t length) {
    if (length <= 0) return csrt_string_empty_object(); // string.Empty, as .NET's constructor returns (#492)
    csrt_String* s = csrt_string_alloc_checked(length);
    if (length) memcpy(s->chars, chars, 2 * (size_t)length);
    return s;
}

// Environment.ExitCode: the process exit status when Main returns void (main shim reads it).
static int s_exit_code;
int32_t csrt_get_exit_code(void) { return s_exit_code; }
void csrt_set_exit_code(int32_t code) { s_exit_code = code; }

// Environment.GetEnvironmentVariables() on Unix (corelib IO/Environment.cs): the process's
// environment block, which C# can't name (a data symbol, not a function).
#if defined(__wasi__)
char** __wasilibc_get_environ(void);  // wasi-libc fills `environ` lazily
char** csrt_environ(void) { return __wasilibc_get_environ(); }
#elif !defined(_WIN32)
extern char** environ;
char** csrt_environ(void) { return environ; }
#endif

// Console.Error / Console.In as TextWriter/TextReader objects (corelib) go through these.
void csrt_console_error_write_string(csrt_String* s);
void csrt_console_flush(void);

#ifdef _WIN32
extern bool csrt_runtime_hosted;
size_t csrt_win32_read_raw(char* buf, size_t n);
#endif

/// Console.In.ReadToEnd() through a stored TextReader: all of stdin as a malloc'd NUL-terminated UTF-8 buffer.
extern char* csrt_console_read_stdin_bytes(size_t* out_len);

char* csrt_console_read_to_end_utf8(void) {
    return csrt_console_read_stdin_bytes(NULL);
}

extern const csrt_ExceptionMethodTable csrt_MT_System_ArgumentOutOfRangeException;  // eh.c

/// ArgumentOutOfRangeException.ThrowIfNegative / ThrowIfGreaterThan(value, limit, paramName), as .NET words them:
/// "<name> ('<value>') must be a non-negative value." or "... must be less than or equal to '<limit>'.", then
/// " (Parameter '<name>')" and "Actual value was <value>.".
__attribute__((noinline, cold)) static CSRT_THROWS void throw_out_of_range(const char* name, int32_t value, bool negative, int64_t limit) {
    char text[192];
    if (negative) snprintf(text, sizeof text, "%s ('%d') must be a non-negative value.", name, (int)value);
    else snprintf(text, sizeof text, "%s ('%d') must be less than or equal to '%lld'.", name, (int)value, (long long)limit);
    void* e = csrt_alloc(&csrt_MT_System_ArgumentOutOfRangeException.header, sizeof(csrt_Exception));
    csrt_exception_init(e, csrt_string_from_utf8(text), NULL, csrt_string_from_utf8(name));
    snprintf(text, sizeof text, "%d", (int)value);
    csrt_exception_set_actual_value(e, csrt_string_from_utf8(text));
    csrt_throw_object(e);
}

/// new string(char[] value, int startIndex, int length), with .NET's argument checks (String.Ctor): value null,
/// then startIndex and length negative, then the range past the array's end.
csrt_String* csrt_string_new_from_char_range(csrt_Array* chars, int32_t start, int32_t length) {
    static const csrt_MethodTable mt_null = { NULL, "System.ArgumentNullException", 0, 0 };
    if (!chars) { csrt_throw(&mt_null, csrt_string_from_utf8("Value cannot be null. (Parameter 'value')")); return NULL; }
    if (start < 0) { throw_out_of_range("startIndex", start, true, 0); return NULL; }
    if (length < 0) { throw_out_of_range("length", length, true, 0); return NULL; }
    if ((int64_t)start > chars->length - length) { throw_out_of_range("startIndex", start, false, chars->length - length); return NULL; }
    return csrt_string_new_from_utf16((const uint16_t*)chars->data + start, length);
}
