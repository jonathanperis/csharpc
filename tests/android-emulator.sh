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
        return sb.Length;
    });
}
Task.WaitAll(tasks);
int total = 0;
foreach (var t in tasks) total += t.Result;
GC.Collect();
Console.WriteLine($"total={total}");
try { throw new InvalidOperationException("android-eh"); }
catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); }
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

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
