/* The native asset of the RidPkg test package (runtimes/<rid>/native): tests/il.sh compiles it for the host. */
#ifdef _WIN32
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif

EXPORT int rid_native_answer(void) { return 42; }
EXPORT int rid_native_add(int a, int b) { return a + b; }

/* On ARM64: a register pair, a homogeneous floating-point aggregate and a
   pointer, with the indirect result address in x8 rather than x0. */
typedef struct { long long x, y; } Pair;
typedef struct { double x, y; } Scale;
typedef struct { long long x, y, z; } Triple;

EXPORT Triple rid_native_transform(Pair p, Scale scale, long long* sum) {
    *sum = p.x + p.y;
    return (Triple){ (long long)(p.x * scale.x), (long long)(p.y * scale.y), p.x - p.y };
}
