// A native host for tests/hosting.sh (#294): calls a native library's [UnmanagedCallersOnly(EntryPoint)] exports, loaded
// dynamically (HOST_DLOPEN: dlopen / LoadLibraryA) or linked (a shared library or a static archive), from its main thread
// and from a thread of its own.
#include <stdint.h>
#include <stdio.h>
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <pthread.h>
#ifdef HOST_DLOPEN
#include <dlfcn.h>
#endif
#endif

typedef struct { int32_t x, y; } Point;
typedef struct { int64_t a, b, c; } Triple;

#ifdef HOST_DLOPEN
static int (*lib_add)(int, int);
static Point (*lib_point)(Point, Point);
static Triple (*lib_triple)(Triple, int64_t);
static int (*lib_args)(void);
static int64_t (*lib_churn)(int);
static int (*lib_greet)(int);
#else
int lib_add(int, int);
Point lib_point(Point, Point);
Triple lib_triple(Triple, int64_t);
int lib_args(void);
int64_t lib_churn(int);
int lib_greet(int);
#endif

static void run_worker(void) {
    printf("thread: add %d\n", lib_add(10, 20)); fflush(stdout);
    for (int round = 1; round <= 3; round++) { printf("thread: churn %lld\n", (long long)lib_churn(100 + round)); fflush(stdout); }
}

#ifdef _WIN32
static DWORD WINAPI worker(LPVOID arg) { (void)arg; run_worker(); return 0; }
#else
static void* worker(void* arg) { (void)arg; run_worker(); return NULL; }
#endif

int main(int argc, char** argv) {
    printf("host: start\n"); fflush(stdout);
#ifdef HOST_DLOPEN
    const char* names[] = { "lib_add", "lib_cdecl", "NotExported", "dep_value" };
#ifdef _WIN32
    HMODULE lib = LoadLibraryA(argv[1]);
    if (!lib) { printf("dlopen failed: error %lu\n", GetLastError()); return 1; }
    lib_add = (int (*)(int, int))(void*)GetProcAddress(lib, "lib_add");
    lib_point = (Point (*)(Point, Point))(void*)GetProcAddress(lib, "lib_point");
    lib_triple = (Triple (*)(Triple, int64_t))(void*)GetProcAddress(lib, "lib_triple");
    lib_args = (int (*)(void))(void*)GetProcAddress(lib, "lib_args");
    lib_churn = (int64_t (*)(int))(void*)GetProcAddress(lib, "lib_churn");
    lib_greet = (int (*)(int))(void*)GetProcAddress(lib, "lib_greet");
    // Exported: the EntryPoint methods of the library's own assembly; not a method without one, nor a referenced assembly's.
    for (int i = 0; i < 4; i++) printf("host: %s %s\n", names[i], GetProcAddress(lib, names[i]) ? "exported" : "absent");
#else
    void* lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!lib) { printf("dlopen failed: %s\n", dlerror()); return 1; }
    lib_add = dlsym(lib, "lib_add");
    lib_point = dlsym(lib, "lib_point");
    lib_triple = dlsym(lib, "lib_triple");
    lib_args = dlsym(lib, "lib_args");
    lib_churn = dlsym(lib, "lib_churn");
    lib_greet = dlsym(lib, "lib_greet");
    // Exported: the EntryPoint methods of the library's own assembly; not a method without one, nor a referenced assembly's.
    for (int i = 0; i < 4; i++) printf("host: %s %s\n", names[i], dlsym(lib, names[i]) ? "exported" : "absent");
#endif
    (void)argc;
    fflush(stdout);
#else
    (void)argc; (void)argv;
#endif
    printf("host: add %d\n", lib_add(2, 3)); fflush(stdout);
    printf("host: add %d\n", lib_add(4, 5)); fflush(stdout);
    Point p = lib_point((Point){ 2, 10 }, (Point){ 6, -4 });
    printf("host: point %d %d\n", p.x, p.y); fflush(stdout);
    Triple t = lib_triple((Triple){ 1, -2, 3 }, 1000000000000LL);
    printf("host: triple %lld %lld %lld\n", (long long)t.a, (long long)t.b, (long long)t.c); fflush(stdout);
    printf("host: args %d\n", lib_args()); fflush(stdout);
    for (int round = 1; round <= 3; round++) { printf("host: churn %lld\n", (long long)lib_churn(round)); fflush(stdout); }
    printf("host: greet %d\n", lib_greet(1)); fflush(stdout);
    printf("host: greet %d\n", lib_greet(-1)); fflush(stdout);
#ifdef _WIN32
    HANDLE thread = CreateThread(NULL, 0, worker, NULL, 0, NULL);
    WaitForSingleObject(thread, INFINITE);
    CloseHandle(thread);
#else
    pthread_t thread;
    pthread_create(&thread, NULL, worker, NULL);
    pthread_join(thread, NULL);
#endif
    printf("host: churn %lld\n", (long long)lib_churn(4)); fflush(stdout);
    printf("host: end\n"); fflush(stdout);
    return 0;
}
