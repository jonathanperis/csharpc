#!/usr/bin/env bash
# Android (linux-bionic) cross-compilation checks (#968):
#
#   Always (no NDK required):
#     1. Triple normalization: aarch64-linux-android -> aarch64-linux-android28,
#        arm64-linux-android30 -> aarch64-linux-android30, x86_64-linux-android -> x86_64-linux-android28.
#     2. Target-aware feature-switch folding in LLVM IR: OperatingSystem.IsAndroid() == true,
#        OperatingSystem.IsLinux() == false, RuntimeInformation.IsOSPlatform(OSPlatform.Linux) == false,
#        RuntimeInformation.IsOSPlatform(OSPlatform.Create("ANDROID")) == true, and
#        RuntimeInformation.RuntimeIdentifier == "android-arm64" / "android-x64".
#     3. Missing NDK produces a clear actionable diagnostic naming ANDROID_NDK_HOME.
#
#   When an Android NDK is installed (ANDROID_NDK_HOME / ANDROID_NDK_ROOT / ANDROID_NDK_LATEST_HOME /
#   ANDROID_HOME/ndk / /usr/local/lib/android/sdk/ndk — preinstalled on GitHub Actions ubuntu-24.04):
#     4. Cross-compile hello world for aarch64-linux-android (default API 28, auto NDK, auto LTO fallback)
#        and verify ELF64 AArch64, PIE, bionic /system/bin/linker64, RELRO/BIND_NOW, NX, 16 KiB p_align,
#        and bionic DT_NEEDED (libc.so, zero glibc libc.so.6).
#     5. Cross-compile for API 24 (aarch64-linux-android24) to prove arc4random_buf works below API 28.
#     6. Cross-compile multi-threaded GC + Task.Run + exceptions + IsAndroid / IsAndroidVersionAtLeast.
#     7. Cross-compile a --nativelib shared library (.so) with [UnmanagedCallersOnly(EntryPoint)] exports
#        and verify ET_DYN, exported symbols, bionic DT_NEEDED, and 16 KiB p_align.
#     8. Cross-compile hello world for x86_64-linux-android and verify ELF64 X86-64 + bionic linker64.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
pass=0; fail=0

ok()   { echo "PASS $1"; pass=$((pass+1)); }
bad()  { echo "FAIL $1"; [[ -n "${2:-}" ]] && sed 's/^/     /' "$2" | head -n 30; fail=$((fail+1)); }

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# ---- 1 & 2. Triple normalization + target feature-switch folding (no NDK required) ----
cat > "$WORK/platform_check.cs" <<'CS'
using System;
using System.Runtime.InteropServices;

public static class AndroidPlatformCheck
{
    [UnmanagedCallersOnly(EntryPoint = "android_const_flags")]
    public static int ConstFlags()
    {
        int code = 0;
        if (OperatingSystem.IsAndroid()) code |= 1;
        if (!OperatingSystem.IsLinux()) code |= 2;
        if (!OperatingSystem.IsWindows()) code |= 4;
        if (!OperatingSystem.IsMacOS()) code |= 8;
        if (!OperatingSystem.IsWasi()) code |= 16;
        return code;
    }

    [UnmanagedCallersOnly(EntryPoint = "android_rid_check")]
    public static int RidCheck()
    {
        string rid = RuntimeInformation.RuntimeIdentifier;
        int h = rid.Length * 1000;
        if (rid[0] == 'a' && rid[7] == '-') h += rid[8];
        return h; // "android-arm64" -> 13000 + 'a' (97) = 13097; "android-x64" -> 11000 + 'x' (120) = 11120
    }
}
CS

if "$DOTNET" "$CSHARPC_DLL" "$WORK/platform_check.cs" --target aarch64-linux-android --nativelib --emit llvm-ir -O2 -o "$WORK/arm64.ll" > "$WORK/log" 2>&1; then
  if grep -q 'target triple = "aarch64-linux-android28"' "$WORK/arm64.ll"; then
    ok "aarch64-linux-android normalizes to default API 28 triple"
  else
    bad "aarch64-linux-android triple normalization" "$WORK/arm64.ll"
  fi
  if awk '/define.*@android_const_flags/,/^}/' "$WORK/arm64.ll" | grep -q 'ret i32 31'; then
    ok "OperatingSystem.IsAndroid/IsLinux/IsWindows/IsMacOS/IsWasi fold cleanly for Android"
  else
    bad "Android platform feature-switch folding in IR"
  fi
  if awk '/define.*@android_rid_check/,/^}/' "$WORK/arm64.ll" | grep -q 'ret i32 13097'; then
    ok "RuntimeInformation.RuntimeIdentifier folds to android-arm64"
  else
    bad "RuntimeInformation.RuntimeIdentifier for android-arm64"
  fi
else
  bad "emit LLVM IR for aarch64-linux-android" "$WORK/log"
fi

if "$DOTNET" "$CSHARPC_DLL" "$WORK/platform_check.cs" --target arm64-linux-android30 --nativelib --emit llvm-ir -O0 -o "$WORK/arm64_30.ll" > "$WORK/log" 2>&1 \
   && grep -q 'target triple = "aarch64-linux-android30"' "$WORK/arm64_30.ll"; then
  ok "arm64-linux-android30 normalizes to aarch64-linux-android30"
else
  bad "arm64-linux-android30 normalization" "$WORK/log"
fi

if "$DOTNET" "$CSHARPC_DLL" "$WORK/platform_check.cs" --target x86_64-linux-android --nativelib --emit llvm-ir -O2 -o "$WORK/x64.ll" > "$WORK/log" 2>&1 \
   && grep -q 'target triple = "x86_64-linux-android28"' "$WORK/x64.ll" \
   && awk '/define.*@android_rid_check/,/^}/' "$WORK/x64.ll" | grep -q 'ret i32 11120'; then
  ok "x86_64-linux-android normalizes to x86_64-linux-android28 with RID android-x64"
else
  bad "x86_64-linux-android normalization/RID" "$WORK/log"
fi

# ---- 2b. JavaMarshal + upstream value structs emit Android GC-bridge calls (#1176) ----
cat > "$WORK/java_marshal_ir.cs" <<'CS'
#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Java;

unsafe
{
    JavaMarshal.Initialize(&OnMark);
    var h = JavaMarshal.CreateReferenceTrackingHandle(new object(), (void*)1);
    _ = JavaMarshal.GetContext(h);
    var wr = new WeakReference(new object());
    _ = wr.Target;
    h.Free();
    var ccr = new ComponentCrossReference { SourceGroupIndex = 0, DestinationGroupIndex = 1 };
    var scc = new StronglyConnectedComponent { Count = 0, Contexts = null };
    var margs = new MarkCrossReferencesArgs { ComponentCount = 1, Components = &scc, CrossReferenceCount = 1, CrossReferences = &ccr };
    JavaMarshal.FinishCrossReferenceProcessing(&margs, default);
}

[UnmanagedCallersOnly]
static unsafe void OnMark(MarkCrossReferencesArgs* margs) { }
CS
if "$DOTNET" "$CSHARPC_DLL" "$WORK/java_marshal_ir.cs" --target aarch64-linux-android --emit llvm-ir -O2 -o "$WORK/java_arm64.ll" > "$WORK/log" 2>&1 \
   && grep -q 'csrt_java_initialize' "$WORK/java_arm64.ll" \
   && grep -q 'csrt_java_alloc_handle' "$WORK/java_arm64.ll" \
   && grep -q 'csrt_java_get_context' "$WORK/java_arm64.ll" \
   && grep -q 'csrt_java_finish_cross_references' "$WORK/java_arm64.ll" \
   && grep -q 'csrt_weak_target_bridge_wait' "$WORK/java_arm64.ll"; then
  ok "aarch64-linux-android JavaMarshal lowers to csrt_java_* and csrt_weak_target_bridge_wait"
else
  bad "aarch64-linux-android JavaMarshal IR lowering" "$WORK/log"
fi

# ---- 2c. Android emulated TLS lowering emits __emutls_* and zero __tls_get_addr (no NDK required) ----
cat > "$WORK/emutls_check.cs" <<'CS'
using System;
using System.Runtime.InteropServices;

public static class EmuTlsCheck
{
    [ThreadStatic] public static int Counter;
    [ThreadStatic] public static string? Text;

    [UnmanagedCallersOnly(EntryPoint = "emutls_tick")]
    public static int Tick(int delta)
    {
        Counter += delta;
        Text = "ok";
        return Counter + Text.Length;
    }
}
CS
if "$DOTNET" "$CSHARPC_DLL" "$WORK/emutls_check.cs" --target x86_64-linux-android --nativelib --no-runtime-lto --emit obj -O2 -o "$WORK/emutls_check.o" > "$WORK/log" 2>&1; then
  readelf -sW "$WORK/emutls_check.o" > "$WORK/emutls_syms.txt" 2>&1
  if grep -q '__emutls_get_address' "$WORK/emutls_syms.txt" \
     && grep -q '__emutls_v\.' "$WORK/emutls_syms.txt" \
     && ! grep -q '__tls_get_addr' "$WORK/emutls_syms.txt"; then
    ok "x86_64-linux-android emits __emutls_get_address and __emutls_v.* with zero __tls_get_addr"
  else
    bad "x86_64-linux-android emulated TLS symbols" "$WORK/emutls_syms.txt"
  fi
else
  bad "x86_64-linux-android --emit obj emulated TLS compile" "$WORK/log"
fi

# ---- 2d. Android RNG uses bionic arc4random_buf and OpenSSL 3 init is lazy/fail-closed ----
cat > "$WORK/rng_android.cs" <<'CS'
using System;
using System.Security.Cryptography;

byte[] buf = new byte[32];
RandomNumberGenerator.Fill(buf);
Console.WriteLine(buf.Length);
CS
if "$DOTNET" "$CSHARPC_DLL" "$WORK/rng_android.cs" --target aarch64-linux-android --emit llvm-ir -O2 -o "$WORK/rng_arm64.ll" > "$WORK/log" 2>&1 \
   && grep -q 'call void @arc4random_buf' "$WORK/rng_arm64.ll" \
   && ! grep -q 'RAND_bytes' "$WORK/rng_arm64.ll" \
   && awk '/define.*CryptoInitializer5cctorEv/{f=1} f && /(TryLoadOpenSslLibrary|NativeLibraryImpl7TryLoad|csrt_pinvoke_load_library_from)/{hit=1} f && /PlatformNotSupportedException/{bad=1} f && /^}/{f=0} END{exit (hit && !bad) ? 0 : 1}' "$WORK/rng_arm64.ll"; then
  ok "aarch64-linux-android RandomNumberGenerator.Fill uses arc4random_buf with lazy OpenSSL 3 check"
else
  bad "aarch64-linux-android RandomNumberGenerator.Fill IR (arc4random_buf / lazy OpenSSL 3)" "$WORK/log"
fi

cat > "$WORK/sha_android.cs" <<'CS'
using System;
using System.Security.Cryptography;

byte[] buf = new byte[3];
Console.WriteLine(SHA256.HashData(buf).Length);
CS
if "$DOTNET" "$CSHARPC_DLL" "$WORK/sha_android.cs" --target aarch64-linux-android --emit llvm-ir -O2 -o "$WORK/sha_arm64.ll" > "$WORK/log" 2>&1 \
   && grep -q 'csrt_MT_System_PlatformNotSupportedException' "$WORK/sha_arm64.ll"; then
  ok "aarch64-linux-android SHA256.HashData emits PlatformNotSupportedException guard when OpenSSL 3 is absent"
else
  bad "aarch64-linux-android SHA256.HashData IR (RequireOpenSsl PlatformNotSupportedException)" "$WORK/log"
fi

# ---- 2e. --openssl-path diagnostics and static OpenSSL 3 pack IR lowering (no NDK required) ----
if "$DOTNET" "$CSHARPC_DLL" "$WORK/sha_android.cs" --target aarch64-linux-android --openssl-path "$WORK/missing-openssl" --emit llvm-ir -o "$WORK/o.ll" > "$WORK/log" 2>&1; then
  bad "--openssl-path missing directory should fail" "$WORK/log"
elif grep -q "not found" "$WORK/log" && grep -q -- "--openssl-path" "$WORK/log"; then
  ok "--openssl-path reports missing directory cleanly"
else
  bad "--openssl-path missing directory diagnostic" "$WORK/log"
fi

mkdir -p "$WORK/empty-openssl"
if "$DOTNET" "$CSHARPC_DLL" "$WORK/sha_android.cs" --target aarch64-linux-android --openssl-path "$WORK/empty-openssl" --emit llvm-ir -o "$WORK/o.ll" > "$WORK/log" 2>&1; then
  bad "--openssl-path empty directory should fail" "$WORK/log"
elif grep -q "libssl.a" "$WORK/log" && grep -q "libssl.so.3" "$WORK/log"; then
  ok "--openssl-path reports missing static/shared OpenSSL 3 archives cleanly"
else
  bad "--openssl-path empty directory diagnostic" "$WORK/log"
fi

if "$DOTNET" "$CSHARPC_DLL" "$WORK/sha_android.cs" --target wasm32-wasip1 --openssl-path "$WORK/empty-openssl" --emit llvm-ir -o "$WORK/o.ll" > "$WORK/log" 2>&1; then
  bad "--openssl-path on WASI should fail" "$WORK/log"
elif grep -q "only supported on Linux and Android" "$WORK/log"; then
  ok "--openssl-path rejects unsupported WASI target"
else
  bad "--openssl-path WASI target diagnostic" "$WORK/log"
fi

mkdir -p "$WORK/static-openssl"
: > "$WORK/static-openssl/libssl.a"
: > "$WORK/static-openssl/libcrypto.a"
cat > "$WORK/x509_root_android.cs" <<'CS'
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

Console.WriteLine(SHA256.HashData(new byte[] { 1, 2, 3 }).Length);
using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
store.Open(OpenFlags.ReadOnly);
Console.WriteLine(store.Certificates.Count);
CS
if "$DOTNET" "$CSHARPC_DLL" "$WORK/x509_root_android.cs" --target aarch64-linux-android --openssl-path "$WORK/static-openssl" --emit llvm-ir -O2 -o "$WORK/static_ssl_arm64.ll" > "$WORK/log" 2>&1 \
   && grep -q 'declare.*@EVP_sha256' "$WORK/static_ssl_arm64.ll" \
   && grep -q 'declare.*@OPENSSL_init_ssl' "$WORK/static_ssl_arm64.ll" \
   && grep -q '/apex/com.android.conscrypt/cacerts' "$WORK/static_ssl_arm64.ll" \
   && grep -q '/system/etc/security/cacerts' "$WORK/static_ssl_arm64.ll" \
   && ! grep -q 'OpenSSL 3 (libcrypto.so.3' "$WORK/static_ssl_arm64.ll" \
   && awk '/define.*CryptoInitializer5cctorEv/{f=1} f && /(TryLoadOpenSslLibrary|NativeLibraryImpl7TryLoad)/{bad=1} f && /^}/{f=0} END{exit bad ? 1 : 0}' "$WORK/static_ssl_arm64.ll" \
   && awk '/define.*CryptoNative.*OpenSslAvailable/{f=1} f && /(TryLoadOpenSslLibrary|NativeLibraryImpl7TryLoad)/{bad=1} f && /^}/{f=0} END{exit bad ? 1 : 0}' "$WORK/static_ssl_arm64.ll"; then
  ok "aarch64-linux-android --openssl-path static pack links EVP directly, skips TryLoad, and embeds Android CA paths"
else
  bad "aarch64-linux-android --openssl-path static pack IR" "$WORK/log"
fi

# ---- 3. Clear error when no NDK is configured ----
echo 'System.Console.WriteLine("hi");' > "$WORK/hello.cs"
if [[ ! -d /usr/local/lib/android/sdk/ndk ]]; then
  if env -u ANDROID_NDK_HOME -u ANDROID_NDK_ROOT -u ANDROID_NDK_LATEST_HOME -u ANDROID_HOME -u ANDROID_SDK_ROOT -u CSHARPC_CC \
       "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target aarch64-linux-android -o "$WORK/no_ndk" > "$WORK/log" 2>&1; then
    bad "missing NDK should fail" "$WORK/log"
  elif grep -q "ANDROID_NDK_HOME" "$WORK/log" && ! grep -q "Unhandled exception" "$WORK/log"; then
    ok "missing NDK produces clear ANDROID_NDK_HOME diagnostic"
  else
    bad "missing NDK diagnostic text" "$WORK/log"
  fi
fi

# ---- 4-8. Full NDK cross-compile & ELF verification (when an Android NDK is installed) ----
has_ndk=0
for d in "${ANDROID_NDK_HOME:-}" "${ANDROID_NDK_ROOT:-}" "${ANDROID_NDK_LATEST_HOME:-}"; do
  [[ -n "$d" && -d "$d/toolchains/llvm/prebuilt" ]] && { has_ndk=1; break; }
done
if [[ $has_ndk == 0 ]]; then
  for sdk in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" /usr/local/lib/android/sdk; do
    if [[ -n "$sdk" && -d "$sdk/ndk" ]] && find "$sdk/ndk" -maxdepth 4 -type d -name prebuilt 2>/dev/null | grep -q .; then
      has_ndk=1; break
    fi
  done
fi

if [[ $has_ndk == 0 ]]; then
  echo "SKIP Android NDK link checks: no Android NDK installed on this host"
  echo
  echo "$pass passed, $fail failed"
  [[ $fail == 0 ]]
  exit $?
fi

check_android_elf() {
  local bin="$1" arch="$2" kind="$3" label="$4"
  readelf -W -h -l -d "$bin" > "$WORK/elf.txt" 2>&1 || { bad "$label (readelf failed)"; return; }
  local ok_elf=1
  grep -q "Machine:.*$arch" "$WORK/elf.txt" || { echo "     wrong Machine (expected $arch)"; ok_elf=0; }
  grep -q "Type:.*DYN" "$WORK/elf.txt" || { echo "     expected ET_DYN (PIE/shared)"; ok_elf=0; }
  if [[ "$kind" == "exe" ]]; then
    grep -q "/system/bin/linker64" "$WORK/elf.txt" || { echo "     missing /system/bin/linker64 interpreter"; ok_elf=0; }
  fi
  grep -q "GNU_RELRO" "$WORK/elf.txt" || { echo "     missing GNU_RELRO"; ok_elf=0; }
  grep -q "BIND_NOW" "$WORK/elf.txt" || { echo "     missing BIND_NOW"; ok_elf=0; }
  grep -q "GNU_STACK.*RW " "$WORK/elf.txt" || { echo "     stack not NX"; ok_elf=0; }
  grep -q "Shared library: \[libc.so\]" "$WORK/elf.txt" || { echo "     missing bionic libc.so"; ok_elf=0; }
  if grep -q "libc.so.6" "$WORK/elf.txt"; then echo "     unexpected glibc libc.so.6"; ok_elf=0; fi
  if [[ "$arch" == "AArch64" ]]; then
    # Android 15+ requires 16 KiB-aligned LOAD segments (0x4000 or 0x10000).
    local align load_count=0
    while read -r align; do
      load_count=$((load_count + 1))
      if (( align < 16384 )); then
        echo "     AArch64 LOAD segment alignment $align < 16 KiB"
        ok_elf=0
      fi
    done < <(awk '/^[[:space:]]*LOAD /{ print $NF }' "$WORK/elf.txt")
    if (( load_count == 0 )); then
      echo "     no LOAD segments found"
      ok_elf=0
    fi
  fi
  if [[ $ok_elf == 1 ]]; then ok "$label"; else bad "$label" "$WORK/elf.txt"; fi
}

# 4. Hello world (aarch64-linux-android default API 28, auto NDK, auto LTO fallback)
if env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target aarch64-linux-android -O2 -o "$WORK/hello_arm64" > "$WORK/log" 2>&1; then
  check_android_elf "$WORK/hello_arm64" "AArch64" "exe" "aarch64-linux-android hello world (auto NDK, API 28, 16 KiB align, bionic)"
else
  bad "aarch64-linux-android hello world compile/link" "$WORK/log"
fi

# 5. API 24 build (proves arc4random_buf avoids API-28 getentropy floor)
if env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target aarch64-linux-android24 -O2 -o "$WORK/hello_api24" > "$WORK/log" 2>&1; then
  check_android_elf "$WORK/hello_api24" "AArch64" "exe" "aarch64-linux-android24 (API < 28 without getentropy)"
else
  bad "aarch64-linux-android24 compile/link" "$WORK/log"
fi

# 6. Threads, GC, exceptions, and Android runtime checks
cat > "$WORK/stress.cs" <<'CS'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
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
GC.Collect();
try { throw new InvalidOperationException("android-eh"); }
catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); }
CS
if env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/stress.cs" --target aarch64-linux-android -O2 -o "$WORK/stress_arm64" > "$WORK/log" 2>&1; then
  check_android_elf "$WORK/stress_arm64" "AArch64" "exe" "aarch64-linux-android threads/GC/exceptions/IsAndroidVersionAtLeast"
else
  bad "aarch64-linux-android stress app compile/link" "$WORK/log"
fi

# 7. NativeLib shared library (.so) for JNI / dlopen hosting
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
if env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/nativelib.cs" --target aarch64-linux-android --nativelib -O2 -o "$WORK/libandroidtest.so" > "$WORK/log" 2>&1; then
  check_android_elf "$WORK/libandroidtest.so" "AArch64" "so" "aarch64-linux-android --nativelib shared library (.so)"
  readelf -W --dyn-syms "$WORK/libandroidtest.so" > "$WORK/dynsyms.txt" 2>&1
  if grep -Eq '[[:space:]]android_add($|@@)' "$WORK/dynsyms.txt" && grep -Eq '[[:space:]]android_sb_len($|@@)' "$WORK/dynsyms.txt"; then
    ok "aarch64-linux-android --nativelib exports [UnmanagedCallersOnly] symbols"
  else
    bad "aarch64-linux-android --nativelib missing expected exports" "$WORK/dynsyms.txt"
  fi
else
  bad "aarch64-linux-android --nativelib compile/link" "$WORK/log"
fi

# 8. x86_64-linux-android (Android emulator ABI)
if env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target x86_64-linux-android -O2 -o "$WORK/hello_x64" > "$WORK/log" 2>&1; then
  check_android_elf "$WORK/hello_x64" "X86-64" "exe" "x86_64-linux-android hello world (emulator ABI)"
else
  bad "x86_64-linux-android hello world compile/link" "$WORK/log"
fi

# 9. Direct NDK ld.lld link matching dotnet/android's LinkNativeAotSharedLibrary (#1202, #1203)
find_aarch64_ndk_clang() {
  local base found=""
  for base in "${ANDROID_NDK_HOME:-}" "${ANDROID_NDK_ROOT:-}" "${ANDROID_NDK_LATEST_HOME:-}"; do
    if [[ -n "$base" && -d "$base/toolchains/llvm/prebuilt" ]]; then
      found="$(find "$base/toolchains/llvm/prebuilt" -maxdepth 4 -type f -name 'aarch64-linux-android28-clang' 2>/dev/null | head -n 1 || true)"
      [[ -n "$found" ]] && { echo "$found"; return 0; }
    fi
  done
  for base in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" /usr/local/lib/android/sdk; do
    if [[ -n "$base" && -d "$base/ndk" ]]; then
      found="$(find "$base/ndk" -maxdepth 6 -type f -name 'aarch64-linux-android28-clang' 2>/dev/null | sort -V | tail -n 1 || true)"
      [[ -n "$found" ]] && { echo "$found"; return 0; }
    fi
  done
  return 1
}

NDK_ARM64_CLANG="$(find_aarch64_ndk_clang || true)"
if [[ -n "$NDK_ARM64_CLANG" && -x "$NDK_ARM64_CLANG" ]]; then
  mkdir -p "$WORK/objlib"
  cat > "$WORK/objlib/ObjLib.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
PROJ
  cat > "$WORK/objlib/Exports.cs" <<'CS'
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
  if "$DOTNET" build "$WORK/objlib/ObjLib.csproj" -c Release -m:1 --disable-build-servers -v quiet -nologo > "$WORK/objbuild.log" 2>&1; then
    NDK_LLD="$("$NDK_ARM64_CLANG" --print-prog-name=ld.lld)"
    CRTBEGIN="$("$NDK_ARM64_CLANG" --print-file-name=crtbegin_so.o)"
    CRTEND="$("$NDK_ARM64_CLANG" --print-file-name=crtend_so.o)"
    LIBUNWIND="$("$NDK_ARM64_CLANG" --print-file-name=libunwind.a)"
    CRT_LIB_DIR="$(dirname "$CRTBEGIN")"
    LIBBUILTINS="$("$NDK_ARM64_CLANG" --print-file-name=libclang_rt.builtins-aarch64-android.a)"
    if [[ ! -f "$LIBBUILTINS" ]]; then
      LIBBUILTINS="$(find "$(dirname "$NDK_ARM64_CLANG")/.." -name 'libclang_rt.builtins-aarch64-android.a' 2>/dev/null | head -n 1 || true)"
    fi
    cat > "$WORK/objlib/sections.ld" <<'LD'
OVERWRITE_SECTIONS { __modules : { KEEP(*(__modules)) } }
LD
    for mode in lto nolto; do
      extra_flag=()
      label_suffix="runtime-LTO"
      if [[ "$mode" == "nolto" ]]; then
        extra_flag=(--no-runtime-lto)
        label_suffix="--no-runtime-lto CombineObjects"
      fi
      obj_out="$WORK/objlib/ObjLib.$mode.o"
      exp_out="$WORK/objlib/ObjLib.$mode.exports"
      so_out="$WORK/objlib/libObjLib.$mode.so"
      if env -u CSHARPC_CC "$DOTNET" "$CSHARPC_DLL" --ilc \
           "$WORK/objlib/bin/Release/net11.0/ObjLib.dll" \
           --target aarch64-linux-android --emit:obj --nativelib:shared \
           --exportsfile:"$exp_out" --export-unmanaged-entrypoints \
           "${extra_flag[@]}" -O2 -o:"$obj_out" > "$WORK/obj.$mode.log" 2>&1; then
        if [[ -x "$NDK_LLD" && -f "$CRTBEGIN" && -f "$CRTEND" && -f "$LIBUNWIND" && -f "$LIBBUILTINS" ]]; then
          if "$NDK_LLD" \
               --shared --gc-sections -z relro -z noexecstack -z now \
               --enable-new-dtags --build-id=sha1 --warn-shared-textrel \
               --fatal-warnings --no-rosegment --export-dynamic --no-undefined \
               --eh-frame-hdr -EL --hash-style=both --discard-all --as-needed -e 0x0 \
               -soname "libObjLib.$mode.so" -m aarch64linux -z max-page-size=16384 \
               --fix-cortex-a53-843419 \
               --version-script="$exp_out" -T "$WORK/objlib/sections.ld" \
               -L "$CRT_LIB_DIR" -L "$(dirname "$CRT_LIB_DIR")" \
               "$CRTBEGIN" "$obj_out" -ldl -lz -llog -lm -lc \
               "$LIBUNWIND" "$LIBBUILTINS" --exclude-libs=libunwind.a \
               "$CRTEND" -o "$so_out" > "$WORK/lld.$mode.log" 2>&1; then
            check_android_elf "$so_out" "AArch64" "so" "aarch64-linux-android --emit:obj + LinkNativeAotSharedLibrary ld.lld ($label_suffix)"
            readelf -W --dyn-syms "$so_out" > "$WORK/dynsyms.$mode.txt" 2>&1
            if grep -Eq '[[:space:]]android_add($|@@)' "$WORK/dynsyms.$mode.txt" \
               && grep -Eq '[[:space:]]android_sb_len($|@@)' "$WORK/dynsyms.$mode.txt" \
               && ! grep -Eq '[[:space:]]_Unwind_' "$WORK/dynsyms.$mode.txt"; then
              ok "aarch64-linux-android --emit:obj exports JNI symbols without leaking _Unwind_* ($label_suffix)"
            else
              bad "aarch64-linux-android --emit:obj dynamic symbol table ($label_suffix)" "$WORK/dynsyms.$mode.txt"
            fi
          else
            bad "aarch64-linux-android LinkNativeAotSharedLibrary ld.lld link ($label_suffix)" "$WORK/lld.$mode.log"
          fi
        else
          bad "aarch64-linux-android NDK ld.lld / crt / libunwind / builtins discovery ($label_suffix)" "$WORK/obj.$mode.log"
        fi
      else
        bad "aarch64-linux-android --emit:obj compile ($label_suffix)" "$WORK/obj.$mode.log"
      fi
    done
  else
    bad "ObjLib.csproj build for --emit:obj test" "$WORK/objbuild.log"
  fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
