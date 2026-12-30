#!/usr/bin/env bash
# Execute compiled x86_64-linux-android binaries on an Android emulator via adb.
# Expects an already-booted x86_64 emulator/device reachable by adb and an Android NDK.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORK="$(cd "$(mktemp -d)" && pwd -P)"
REMOTE="/data/local/tmp/csharpc-android-ci"
trap 'adb shell "rm -rf $REMOTE" >/dev/null 2>&1 || true; rm -rf "$WORK"' EXIT

pass=0; fail=0
ok()  { echo "PASS $1"; pass=$((pass+1)); }
bad() { echo "FAIL $1"; [[ -n "${2:-}" ]] && head -n 40 "$2" | sed 's/^/     /'; fail=$((fail+1)); }

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -m:1 --disable-build-servers -v quiet -nologo > /dev/null
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# Locate NDK clang for building the tiny bionic dlopen host against --nativelib .so.
find_ndk_clang() {
  local base found=""
  for base in "${ANDROID_NDK_HOME:-}" "${ANDROID_NDK_ROOT:-}" "${ANDROID_NDK_LATEST_HOME:-}"; do
    if [[ -n "$base" && -d "$base/toolchains/llvm/prebuilt" ]]; then
      found="$(find "$base/toolchains/llvm/prebuilt" -maxdepth 4 -type f -name 'x86_64-linux-android28-clang' 2>/dev/null | head -n 1 || true)"
      [[ -n "$found" ]] && { echo "$found"; return 0; }
    fi
  done
  for base in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" /usr/local/lib/android/sdk; do
    if [[ -n "$base" && -d "$base/ndk" ]]; then
      found="$(find "$base/ndk" -maxdepth 6 -type f -name 'x86_64-linux-android28-clang' 2>/dev/null | sort -V | tail -n 1 || true)"
      [[ -n "$found" ]] && { echo "$found"; return 0; }
    fi
  done
  return 1
}
NDK_CLANG="$(find_ndk_clang || true)"
[[ -n "$NDK_CLANG" && -x "$NDK_CLANG" ]] || { echo "x86_64-linux-android28-clang not found"; exit 1; }

adb wait-for-device
adb shell "rm -rf $REMOTE && mkdir -p $REMOTE"

run_android() {
  local label="$1" bin="$2" want="$3"
  local name; name="$(basename "$bin")"
  adb push "$bin" "$REMOTE/$name" > /dev/null
  adb shell "chmod 755 $REMOTE/$name"
  local got="$WORK/$name.out" rc=0
  adb shell "$REMOTE/$name" > "$got" 2>&1 || rc=$?
  # adb shell emits CRLF on some emulator configurations; normalize only CR.
  tr -d '\r' < "$got" > "$got.lf"
  if [[ $rc -eq 0 ]] && diff -u "$want" "$got.lf" > "$WORK/$name.diff"; then
    ok "$label"
  else
    echo "     exit code: $rc (expected 0)" > "$WORK/$name.fail"
    cat "$WORK/$name.diff" >> "$WORK/$name.fail" 2>/dev/null || true
    [[ -s "$WORK/$name.diff" ]] || cat "$got.lf" >> "$WORK/$name.fail"
    bad "$label" "$WORK/$name.fail"
  fi
}

# 1. Hello world
echo 'System.Console.WriteLine("hello android");' > "$WORK/hello.cs"
printf 'hello android\n' > "$WORK/hello.expected"
env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target x86_64-linux-android -O2 -o "$WORK/hello_x64"
run_android "x86_64-linux-android hello world executes" "$WORK/hello_x64" "$WORK/hello.expected"

# 2. Multi-threaded GC, Task.Run, exceptions, and Android runtime checks
cat > "$WORK/stress.cs" <<'CS'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

Console.WriteLine($"{OperatingSystem.IsAndroid()} {OperatingSystem.IsLinux()} {OperatingSystem.IsAndroidVersionAtLeast(28)} {RuntimeInformation.RuntimeIdentifier}");
var tasks = new Task<int>[4];
for (int i = 0; i < tasks.Length; i++)
{
    int id = i;
    tasks[i] = Task.Run(() =>
    {
        var sb = new StringBuilder();
        for (int j = 0; j < 200; j++) sb.Append(id).Append(':').Append(j);
        TlsHolder.Count = id + 1;
        TlsHolder.Value = sb.ToString();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (TlsHolder.Count != id + 1) throw new InvalidOperationException("tls-int-corrupted");
        return TlsHolder.Value.Length;
    });
}
Task.WaitAll(tasks);
int total = 0;
foreach (var t in tasks) total += t.Result;
GC.Collect();
Console.WriteLine($"total={total}");
try { throw new InvalidOperationException("android-eh"); }
catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); }

static class TlsHolder
{
    [ThreadStatic] public static int Count;
    [ThreadStatic] public static string? Value;
}
CS
# Each task appends 10*(3 chars) + 90*(4 chars) + 100*(5 chars) = 890 chars; 4 tasks = 3560.
printf 'True False True android-x64\ntotal=3560\nandroid-eh\n' > "$WORK/stress.expected"
env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/stress.cs" --target x86_64-linux-android -O2 -o "$WORK/stress_x64"
run_android "x86_64-linux-android threads/GC/exceptions/IsAndroidVersionAtLeast execute" "$WORK/stress_x64" "$WORK/stress.expected"

# 3. --nativelib shared library loaded via bionic dlopen/dlsym
cat > "$WORK/nativelib.cs" <<'CS'
using System.Runtime.InteropServices;
using System.Text;

public static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "android_add")]
    public static int Add(int a, int b) => a + b;

    [UnmanagedCallersOnly(EntryPoint = "android_sb_len")]
    public static int SbLen(int count)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++) sb.Append("hi");
        return sb.Length;
    }
}
CS
cat > "$WORK/dlhost.c" <<'C'
#include <dlfcn.h>
#include <stdio.h>

int main(int argc, char** argv) {
    if (argc < 2) { fprintf(stderr, "usage: dlhost <so>\n"); return 2; }
    void* lib = dlopen(argv[1], RTLD_NOW);
    if (!lib) { fprintf(stderr, "dlopen failed: %s\n", dlerror()); return 3; }
    int (*add)(int, int) = dlsym(lib, "android_add");
    int (*sb_len)(int) = dlsym(lib, "android_sb_len");
    if (!add || !sb_len) { fprintf(stderr, "dlsym failed\n"); return 4; }
    printf("add=%d sb_len=%d\n", add(19, 23), sb_len(5));
    return 0;
}
C
printf 'add=42 sb_len=10\n' > "$WORK/nativelib.expected"
env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/nativelib.cs" --target x86_64-linux-android --nativelib -O2 -o "$WORK/libandroidtest.so"
"$NDK_CLANG" -O2 -fPIE -pie "$WORK/dlhost.c" -ldl -o "$WORK/dlhost"
adb push "$WORK/libandroidtest.so" "$REMOTE/libandroidtest.so" > /dev/null
adb push "$WORK/dlhost" "$REMOTE/dlhost" > /dev/null
adb shell "chmod 755 $REMOTE/dlhost $REMOTE/libandroidtest.so"
got="$WORK/nativelib.out"; rc=0
adb shell "$REMOTE/dlhost $REMOTE/libandroidtest.so" > "$got" 2>&1 || rc=$?
tr -d '\r' < "$got" > "$got.lf"
if [[ $rc -eq 0 ]] && diff -u "$WORK/nativelib.expected" "$got.lf" > "$WORK/nativelib.diff"; then
  ok "x86_64-linux-android --nativelib dlopen/dlsym executes"
else
  echo "     exit code: $rc (expected 0)" > "$WORK/nativelib.fail"
  cat "$WORK/nativelib.diff" >> "$WORK/nativelib.fail" 2>/dev/null || true
  [[ -s "$WORK/nativelib.diff" ]] || cat "$got.lf" >> "$WORK/nativelib.fail"
  bad "x86_64-linux-android --nativelib dlopen/dlsym executes" "$WORK/nativelib.fail"
fi

# 4. JavaMarshal + Tarjan SCC cross-reference GC bridge (async detached worker matching dotnet/android gc-bridge.cc)
cat > "$WORK/java_bridge.c" <<'C'
#include <errno.h>
#include <pthread.h>
#include <semaphore.h>
#include <stddef.h>
#include <stdint.h>

typedef void (*BridgeFn)(void*);

static sem_t s_sem;
static void* volatile s_args;
static BridgeFn s_finish;
static int s_init;

static void* worker(void* unused) {
    (void)unused;
    for (;;) {
        int rc;
        do { rc = sem_wait(&s_sem); } while (rc == -1 && errno == EINTR);
        if (rc != 0) break;
        void* a = __atomic_exchange_n(&s_args, NULL, __ATOMIC_ACQUIRE);
        if (a && s_finish) s_finish(a);
    }
    return NULL;
}

static void on_mark(void* args) {
    __atomic_store_n(&s_args, args, __ATOMIC_RELEASE);
    sem_post(&s_sem);
}

void* jbridge_init(BridgeFn finish) {
    s_finish = finish;
    if (!s_init) {
        s_init = 1;
        sem_init(&s_sem, 0, 0);
        pthread_t t;
        if (pthread_create(&t, NULL, worker, NULL) == 0) pthread_detach(t);
    }
    return (void*)on_mark;
}
C
cat > "$WORK/java_marshal_test.cs" <<'CS'
#:property AllowUnsafeBlocks=true
#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Java;
using System.Threading;

static unsafe class JBridge
{
    [DllImport("__Internal")]
    public static extern delegate* unmanaged<MarkCrossReferencesArgs*, void> jbridge_init(
        delegate* unmanaged<MarkCrossReferencesArgs*, void> finish);
}

class Peer
{
    public readonly List<object> Links = new List<object>();
    public unsafe Peer(out GCHandle handle, out IntPtr* ctx)
    {
        ctx = (IntPtr*)NativeMemory.Alloc((nuint)sizeof(IntPtr));
        handle = JavaMarshal.CreateReferenceTrackingHandle(this, ctx);
        *ctx = GCHandle.ToIntPtr(handle);
    }
}

class Node
{
    public object A;
    public object B;
}

static unsafe class Program
{
    static volatile bool s_release;
    static int s_calls;
    static nuint s_lastSccs;
    static nuint s_lastCcrs;
    static nuint s_lastFirstCount;
    static readonly ManualResetEventSlim s_done = new ManualResetEventSlim(false);
    static readonly List<IntPtr> s_freedCtx = new List<IntPtr>();

    [UnmanagedCallersOnly]
    static void OnFinish(MarkCrossReferencesArgs* mcr)
    {
        s_lastSccs = mcr->ComponentCount;
        s_lastCcrs = mcr->CrossReferenceCount;
        s_lastFirstCount = mcr->ComponentCount > 0 ? mcr->Components[0].Count : 0;
        Interlocked.Increment(ref s_calls);
        var drop = new List<GCHandle>();
        if (s_release)
        {
            for (nuint i = 0; i < mcr->ComponentCount; i++)
            {
                for (nuint j = 0; j < mcr->Components[i].Count; j++)
                {
                    IntPtr* p = (IntPtr*)mcr->Components[i].Contexts[j];
                    drop.Add(GCHandle.FromIntPtr(*p));
                    lock (s_freedCtx) s_freedCtx.Add((IntPtr)p);
                }
            }
        }
        JavaMarshal.FinishCrossReferenceProcessing(mcr, CollectionsMarshal.AsSpan(drop));
        s_done.Set();
    }

    static void Assert(bool cond, string msg)
    {
        if (!cond) { Console.WriteLine("ASSERT FAIL: " + msg); Environment.Exit(1); }
    }

    static void ExpectThrows<T>(Action act, string expectedMsg, string label) where T : Exception
    {
        try { act(); Assert(false, label + " did not throw"); }
        catch (T ex)
        {
            Assert(expectedMsg == null || ex.Message == expectedMsg, label + " message=" + ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<WeakReference> BuildSimple()
    {
        var b1 = new Peer(out _, out _);
        var b2 = new Peer(out _, out _);
        var n1 = new Node();
        var n2 = new Node();
        b1.Links.Add(n1);
        n1.A = n2;
        n2.A = n1;
        n2.B = b2;
        return new List<WeakReference> { new WeakReference(b1), new WeakReference(b2) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<WeakReference> BuildNestedCycles()
    {
        var r = new Peer(out _, out _);
        var b = new Peer(out _, out _);
        var action = new Node();
        var display = new Node();
        var box = new Node();
        var writer = new Node();
        r.Links.Add(action);
        action.A = display; action.B = box;
        display.A = action;
        box.A = writer; box.B = action;
        writer.A = b; writer.B = box;
        return new List<WeakReference> { new WeakReference(r), new WeakReference(b) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<WeakReference> BuildBridgeCycle()
    {
        var b1 = new Peer(out _, out _);
        var b2 = new Peer(out _, out _);
        var n1 = new Node();
        var n2 = new Node();
        b1.Links.Add(n1); n1.A = b2;
        b2.Links.Add(n2); n2.A = b1;
        return new List<WeakReference> { new WeakReference(b1), new WeakReference(b2) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<WeakReference> BuildDiamond()
    {
        var b1 = new Peer(out _, out _);
        var b2 = new Peer(out _, out _);
        var n1 = new Node();
        var n2 = new Node();
        b1.Links.Add(n1); b1.Links.Add(n2);
        n1.A = b2; n2.A = b2;
        return new List<WeakReference> { new WeakReference(b1), new WeakReference(b2) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<WeakReference> BuildSpider()
    {
        var a = new Peer(out _, out _);
        var b = new Peer(out _, out _);
        var level = new List<object>();
        for (int i = 0; i < 500; i++)
        {
            var leaf = new List<object> { a, b };
            level.Add(leaf);
        }
        for (int l = 0; l < 3; l++)
        {
            var next = new List<object>();
            int j = 0;
            for (int i = 0; i < 500; i++)
                next.Add(new List<object> { level[j++ % level.Count], level[j++ % level.Count] });
            level = next;
        }
        var c = new Peer(out _, out _);
        c.Links.Add(level);
        return new List<WeakReference> { new WeakReference(a), new WeakReference(b), new WeakReference(c) };
    }

    static volatile nint s_scrubSink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ScrubStack()
    {
        Span<nint> z = stackalloc nint[256];
        z.Clear();
        nint sum = 0;
        for (int i = 0; i < z.Length; i++) sum += z[i];
        s_scrubSink = sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AssertWeaks(List<WeakReference> wrs, bool expectAlive, string label)
    {
        foreach (var wr in wrs) Assert(wr.IsAlive == expectAlive, label);
    }

    class FinalizablePeer : Peer
    {
        public static int FinalizedCount;
        public FinalizablePeer() : base(out _, out _) { }
        ~FinalizablePeer() { Interlocked.Increment(ref FinalizedCount); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AttachPeerToCwt(ConditionalWeakTable<object, object> cwt, object key, out GCHandle h, out IntPtr* ctx)
    {
        var p = new Peer(out h, out ctx);
        cwt.Add(key, p);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CreateFinalizablePeer()
    {
        _ = new FinalizablePeer();
    }

    static void TestEphemeronReachability(object rooted)
    {
        s_calls = 0;
        s_release = false;
        s_done.Reset();
        var key = new object();
        var cwt = new ConditionalWeakTable<object, object>();
        AttachPeerToCwt(cwt, key, out var h, out var ctx);
        ScrubStack();
        GC.Collect();
        Thread.Sleep(50);
        Assert(s_calls == 0, "ephemeron peer unexpectedly bridged calls=" + s_calls);
        GC.KeepAlive(key);
        GC.KeepAlive(cwt);
        GC.KeepAlive(rooted);
        h.Free();
        NativeMemory.Free(ctx);
        Console.WriteLine("OK EphemeronReachability");
    }

    static void TestFinalizablePeer(object rooted)
    {
        FinalizablePeer.FinalizedCount = 0;
        s_calls = 0;
        s_release = false;
        s_done.Reset();
        CreateFinalizablePeer();
        ScrubStack();
        GC.Collect();
        Assert(s_done.Wait(10000), "finalizable round1 timeout");
        Assert(s_calls == 1 && s_lastSccs == 1 && s_lastCcrs == 0, $"finalizable round1 got calls={s_calls} ({s_lastSccs},{s_lastCcrs})");
        GC.WaitForPendingFinalizers();
        Assert(FinalizablePeer.FinalizedCount == 0, "finalizable peer finalized prematurely");

        s_release = true;
        s_done.Reset();
        ScrubStack();
        GC.Collect();
        Assert(s_done.Wait(10000), "finalizable round2 timeout");
        Assert(s_calls == 2 && s_lastSccs == 1 && s_lastCcrs == 0, $"finalizable round2 got calls={s_calls} ({s_lastSccs},{s_lastCcrs})");

        ScrubStack();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert(FinalizablePeer.FinalizedCount == 1, "finalizable peer count=" + FinalizablePeer.FinalizedCount);
        Assert(s_calls == 2, "finalizable round3 unexpected callback calls=" + s_calls);
        lock (s_freedCtx)
        {
            foreach (var p in s_freedCtx) NativeMemory.Free((void*)p);
            s_freedCtx.Clear();
        }
        GC.KeepAlive(rooted);
        Console.WriteLine("OK FinalizablePeer");
    }

    static void RunTopology(string name, Func<List<WeakReference>> build, nuint wantSccs, nuint wantCcrs, nuint wantFirstCount, object rooted)
    {
        s_calls = 0;
        s_release = false;
        s_done.Reset();
        var wrs = build();
        ScrubStack();
        GC.Collect();
        Assert(s_done.Wait(10000), name + " round1 timeout");
        Assert(s_calls == 1, name + " round1 calls=" + s_calls);
        Assert(s_lastSccs == wantSccs && s_lastCcrs == wantCcrs, name + $" round1 got ({s_lastSccs},{s_lastCcrs}) want ({wantSccs},{wantCcrs})");
        if (wantFirstCount != 0) Assert(s_lastFirstCount == wantFirstCount, name + $" round1 firstCount={s_lastFirstCount} want {wantFirstCount}");
        AssertWeaks(wrs, true, name + " round1 target dropped");

        s_release = true;
        s_done.Reset();
        ScrubStack();
        GC.Collect();
        AssertWeaks(wrs, false, name + " round2 target survived");
        Assert(s_done.Wait(10000), name + " round2 timeout");
        Assert(s_calls == 2, name + " round2 calls=" + s_calls);
        Assert(s_lastSccs == wantSccs && s_lastCcrs == wantCcrs, name + $" round2 got ({s_lastSccs},{s_lastCcrs})");

        s_done.Reset();
        ScrubStack();
        GC.Collect();
        Thread.Sleep(50);
        Assert(s_calls == 2, name + " round3 unexpected callback calls=" + s_calls);
        lock (s_freedCtx)
        {
            foreach (var p in s_freedCtx) NativeMemory.Free((void*)p);
            s_freedCtx.Clear();
        }
        GC.KeepAlive(rooted);
        Console.WriteLine($"OK {name} ({wantSccs},{wantCcrs})");
    }

    static void Main()
    {
        ExpectThrows<ArgumentNullException>(() => JavaMarshal.Initialize(null), null, "Init(null)");
        var cb = JBridge.jbridge_init(&OnFinish);
        JavaMarshal.Initialize(cb);
        ExpectThrows<InvalidOperationException>(() => JavaMarshal.Initialize(cb), "Attempt to reinitialize JavaMarshal.", "Reinit");
        ExpectThrows<ArgumentNullException>(() => JavaMarshal.CreateReferenceTrackingHandle(null!, null), null, "Create(null)");

        const string badHandleMsg = "Attempt to get context from an unsupport GCHandle type.";
        ExpectThrows<InvalidOperationException>(() => JavaMarshal.GetContext(default), badHandleMsg, "GetContext(default)");
        var normal = GCHandle.Alloc(new object(), GCHandleType.Normal);
        var weak = GCHandle.Alloc(new object(), GCHandleType.Weak);
        ExpectThrows<InvalidOperationException>(() => JavaMarshal.GetContext(normal), badHandleMsg, "GetContext(normal)");
        ExpectThrows<InvalidOperationException>(() => JavaMarshal.GetContext(weak), badHandleMsg, "GetContext(weak)");
        normal.Free();
        weak.Free();

        var rooted = new Peer(out var rootedHandle, out var rootedCtx);
        Assert(JavaMarshal.GetContext(rootedHandle) == rootedCtx, "GetContext match");
        var rt = GCHandle.FromIntPtr(GCHandle.ToIntPtr(rootedHandle));
        Assert(ReferenceEquals(rt.Target, rooted), "Roundtrip target");

        var tmp = new Peer(out var tmpHandle, out var tmpCtx);
        tmpHandle.Free();
        ExpectThrows<InvalidOperationException>(() => JavaMarshal.GetContext(tmpHandle), badHandleMsg, "GetContext(freed)");
        NativeMemory.Free(tmpCtx);
        GC.KeepAlive(tmp);

        RunTopology("SimpleTest", BuildSimple, 2, 1, 0, rooted);
        RunTopology("NestedCycles", BuildNestedCycles, 2, 1, 0, rooted);
        RunTopology("BridgeCycle", BuildBridgeCycle, 1, 0, 2, rooted);
        RunTopology("Diamond", BuildDiamond, 2, 1, 0, rooted);
        RunTopology("Spider", BuildSpider, 3, 2, 0, rooted);
        TestEphemeronReachability(rooted);
        TestFinalizablePeer(rooted);

        rootedHandle.Free();
        NativeMemory.Free(rootedCtx);
        Console.WriteLine("ALL JAVA MARSHAL CHECKS PASSED");
    }
}
CS
printf 'OK SimpleTest (2,1)\nOK NestedCycles (2,1)\nOK BridgeCycle (1,0)\nOK Diamond (2,1)\nOK Spider (3,2)\nOK EphemeronReachability\nOK FinalizablePeer\nALL JAVA MARSHAL CHECKS PASSED\n' > "$WORK/java_marshal.expected"
"$NDK_CLANG" -O2 -fPIE -c "$WORK/java_bridge.c" -o "$WORK/java_bridge.o"
env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/java_marshal_test.cs" --target x86_64-linux-android --native-library "$WORK/java_bridge.o" -O2 -o "$WORK/java_marshal_x64"
run_android "x86_64-linux-android JavaMarshal Tarjan SCC GC bridge executes" "$WORK/java_marshal_x64" "$WORK/java_marshal.expected"

# 5. Standalone Android crypto: arc4random_buf RNG works without OpenSSL 3, and SHA256 throws PlatformNotSupportedException cleanly
cat > "$WORK/crypto_android_test.cs" <<'CS'
using System;
using System.Security.Cryptography;

byte[] buf = new byte[32];
RandomNumberGenerator.Fill(buf);
bool nonZero = false;
foreach (byte b in buf) if (b != 0) { nonZero = true; break; }
Console.WriteLine($"rng_nonzero={nonZero}");

try
{
    _ = SHA256.HashData(buf);
    Console.WriteLine("sha256=unexpected_ok");
}
catch (Exception ex)
{
    Exception? root = ex;
    while (root is TypeInitializationException && root.InnerException is not null)
        root = root.InnerException;
    bool ok = root is PlatformNotSupportedException
        && root.Message.Contains("OpenSSL 3", StringComparison.Ordinal)
        && root.Message.Contains("Android", StringComparison.Ordinal)
        && root.Message.Contains("--openssl-path", StringComparison.Ordinal);
    Console.WriteLine(ok ? "sha256=pnse_ok" : $"sha256=bad:{root.GetType().Name}:{root.Message}");
}
CS
printf 'rng_nonzero=True\nsha256=pnse_ok\n' > "$WORK/crypto_android.expected"
env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/crypto_android_test.cs" --target x86_64-linux-android -O2 -o "$WORK/crypto_android_x64"
run_android "x86_64-linux-android RNG uses arc4random_buf and missing OpenSSL 3 throws PlatformNotSupportedException" "$WORK/crypto_android_x64" "$WORK/crypto_android.expected"

# 6. Standalone Android static OpenSSL 3 pack (--openssl-path): crypto, AEAD, system CA root store, and TLS loopback
if [[ -n "${CSHARPC_ANDROID_OPENSSL_PATH:-}" ]] \
   && { [[ -f "$CSHARPC_ANDROID_OPENSSL_PATH/libssl.a" && -f "$CSHARPC_ANDROID_OPENSSL_PATH/libcrypto.a" ]] \
        || [[ -f "$CSHARPC_ANDROID_OPENSSL_PATH/android-x64/libssl.a" && -f "$CSHARPC_ANDROID_OPENSSL_PATH/android-x64/libcrypto.a" ]]; }; then
  cat > "$WORK/tls_android_test.cs" <<'CS'
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

byte[] sha = SHA256.HashData("abc"u8);
Console.WriteLine(Convert.ToHexString(sha) == "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"
    ? "sha256=ok" : $"sha256=bad:{Convert.ToHexString(sha)}");

byte[] mac = HMACSHA256.HashData("key"u8, "The quick brown fox jumps over the lazy dog"u8);
Console.WriteLine(Convert.ToHexString(mac) == "F7BC83F430538424B13298E6AA6FB143EF4D59A14946175997479DBC2D1A3CD8"
    ? "hmac=ok" : $"hmac=bad:{Convert.ToHexString(mac)}");

byte[] plain = Encoding.UTF8.GetBytes("android-openssl-aead-ok");
using (var aes = Aes.Create())
{
    aes.GenerateKey();
    aes.GenerateIV();
    byte[] ct = aes.EncryptCbc(plain, aes.IV);
    byte[] pt = aes.DecryptCbc(ct, aes.IV);
    byte[] gcmKey = RandomNumberGenerator.GetBytes(32);
    byte[] nonce = RandomNumberGenerator.GetBytes(12);
    byte[] gcmCt = new byte[plain.Length];
    byte[] gcmTag = new byte[16];
    byte[] gcmPt = new byte[plain.Length];
    using var gcm = new AesGcm(gcmKey, 16);
    gcm.Encrypt(nonce, plain, gcmCt, gcmTag);
    gcm.Decrypt(nonce, gcmCt, gcmTag, gcmPt);
    Console.WriteLine(pt.AsSpan().SequenceEqual(plain) && gcmPt.AsSpan().SequenceEqual(plain) ? "aes=ok" : "aes=bad");
}

{
    byte[] ccKey = RandomNumberGenerator.GetBytes(32);
    byte[] nonce = RandomNumberGenerator.GetBytes(12);
    byte[] ccCt = new byte[plain.Length];
    byte[] ccTag = new byte[16];
    byte[] ccPt = new byte[plain.Length];
    using var cc = new ChaCha20Poly1305(ccKey);
    cc.Encrypt(nonce, plain, ccCt, ccTag);
    cc.Decrypt(nonce, ccCt, ccTag, ccPt);
    Console.WriteLine(ccPt.AsSpan().SequenceEqual(plain) ? "chacha=ok" : "chacha=bad");
}

using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
{
    store.Open(OpenFlags.ReadOnly);
    Console.WriteLine(store.Certificates.Count >= 50 ? "root_store=ok" : $"root_store=bad:{store.Certificates.Count}");
}

using var rsa = RSA.Create(2048);
var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
try
{
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var serverTask = Task.Run(async () =>
    {
        using var serverTcp = await listener.AcceptTcpClientAsync();
        using var serverSsl = new SslStream(serverTcp.GetStream(), leaveInnerStreamOpen: false);
        await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = cert,
            ClientCertificateRequired = false,
            EnabledSslProtocols = SslProtocols.Tls13,
        });
        byte[] buf = new byte[64];
        int n = await serverSsl.ReadAsync(buf);
        await serverSsl.WriteAsync(buf.AsMemory(0, n));
        await serverSsl.FlushAsync();
    });

    using var clientTcp = new TcpClient();
    await clientTcp.ConnectAsync(IPAddress.Loopback, port);
    using var clientSsl = new SslStream(clientTcp.GetStream(), leaveInnerStreamOpen: false);
    await clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        RemoteCertificateValidationCallback = (_, _, _, _) => true,
    });
    byte[] msg = Encoding.UTF8.GetBytes("android-openssl-tls-ok");
    await clientSsl.WriteAsync(msg);
    await clientSsl.FlushAsync();
    byte[] echo = new byte[msg.Length];
    await clientSsl.ReadExactlyAsync(echo);
    await serverTask;
    bool tlsOk = clientSsl.IsAuthenticated && clientSsl.IsEncrypted
        && clientSsl.SslProtocol == SslProtocols.Tls13
        && echo.AsSpan().SequenceEqual(msg);
    Console.WriteLine(tlsOk ? "tls=ok" : $"tls=bad:{clientSsl.SslProtocol}");
}
finally
{
    listener.Stop();
}
CS
  printf 'sha256=ok\nhmac=ok\naes=ok\nchacha=ok\nroot_store=ok\ntls=ok\n' > "$WORK/tls_android.expected"
  env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/tls_android_test.cs" \
    --target x86_64-linux-android --openssl-path "$CSHARPC_ANDROID_OPENSSL_PATH" -O2 -o "$WORK/tls_android_x64"
  tls_dyn="$(readelf -d "$WORK/tls_android_x64")"
  if grep -qE 'libcrypto\.so\.3|libssl\.so\.3' <<< "$tls_dyn"; then
    bad "x86_64-linux-android static OpenSSL 3 has no libcrypto.so.3/libssl.so.3 DT_NEEDED" <(printf '%s\n' "$tls_dyn")
  else
    ok "x86_64-linux-android static OpenSSL 3 has zero libcrypto.so.3/libssl.so.3 DT_NEEDED"
  fi
  adb push "$WORK/tls_android_x64" "$REMOTE/tls_android_x64" > /dev/null
  adb shell "chmod 755 $REMOTE/tls_android_x64"
  got="$WORK/tls_android.out"; rc=0
  adb shell "env -u SSL_CERT_DIR -u SSL_CERT_FILE $REMOTE/tls_android_x64" > "$got" 2>&1 || rc=$?
  tr -d '\r' < "$got" > "$got.lf"
  if [[ $rc -eq 0 ]] && diff -u "$WORK/tls_android.expected" "$got.lf" > "$WORK/tls_android.diff"; then
    ok "x86_64-linux-android static OpenSSL 3 crypto/AEAD/root-store/TLS-1.3 executes"
  else
    echo "     exit code: $rc (expected 0)" > "$WORK/tls_android.fail"
    cat "$WORK/tls_android.diff" >> "$WORK/tls_android.fail" 2>/dev/null || true
    [[ -s "$WORK/tls_android.diff" ]] || cat "$got.lf" >> "$WORK/tls_android.fail"
    bad "x86_64-linux-android static OpenSSL 3 crypto/AEAD/root-store/TLS-1.3 executes" "$WORK/tls_android.fail"
  fi
else
  echo "SKIP static OpenSSL 3 Android emulator test: set CSHARPC_ANDROID_OPENSSL_PATH (build with tools/android-openssl/build.sh)"
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
