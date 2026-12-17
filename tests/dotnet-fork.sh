#!/usr/bin/env bash
# End-to-end verification of the patched .NET 11 fork SDK (tools/dotnet-fork/build-sdk.sh)
# where Microsoft ILCompiler is removed and plain `dotnet publish -p:PublishAot=true`
# runs csharpc without any extra MSBuild properties or Csharpc.Sdk PackageReferences.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
CC="${CC:-clang}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
WORK="$(cd "$(mktemp -d)" && pwd -P)"
cleanup() {
  kill $(jobs -p) 2>/dev/null || true
  if [[ -n "${FORK_DOTNET:-}" && -x "${FORK_DOTNET:-}" ]]; then
    DOTNET_ROOT="${FORK_DOTNET_ROOT:-}" "$FORK_DOTNET" build-server shutdown >/dev/null 2>&1 || true
  fi
  rm -rf "$WORK" 2>/dev/null || true
}
trap cleanup EXIT
source "$ROOT/tests/platform.sh"

FILTER="${1:-}"
pass=0
fail=0

should_run() {
  if [[ "$1" == "platform" ]]; then
    [[ -n "$FILTER" && "$1" == *"$FILTER"* ]]
  else
    [[ -z "$FILTER" || "$1" == *"$FILTER"* ]]
  fi
}

win_path() {
  if [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1; then
    cygpath -w "$1"
  else
    printf '%s' "$1"
  fi
}

posix_path() {
  if [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1; then
    cygpath -u "$1"
  else
    printf '%s' "$1"
  fi
}

case "$HOST_OS:$TARGET_ARCH" in
  linux:x86-64)   RID=linux-x64 ;;
  linux:arm64)    RID=linux-arm64 ;;
  macos:arm64)    RID=osx-arm64 ;;
  macos:x86-64)   RID=osx-x64 ;;
  windows:x86-64) RID=win-x64 ;;
  *) echo "unsupported host $HOST_OS:$TARGET_ARCH"; exit 1 ;;
esac

check_diff() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then
    echo "PASS $1"
    pass=$((pass + 1))
  else
    echo "FAIL $1"
    sed 's/^/     /' "$WORK/diff" | head -30
    fail=$((fail + 1))
  fi
}

check_true() { # name condition-result(0=ok) [detail]
  if [[ "$2" == 0 ]]; then
    echo "PASS $1"
    pass=$((pass + 1))
  else
    echo "FAIL $1${3:+: $3}"
    fail=$((fail + 1))
  fi
}

check_no_dlls() { # name dir [allowed_dll_basename]
  local leftovers runtime_leftovers allowed="${3:-}"
  if [[ -n "$allowed" ]]; then
    leftovers="$(find "$2" -maxdepth 1 -type f -name '*.dll' ! -name "$allowed" | sort)"
  else
    leftovers="$(find "$2" -maxdepth 1 -type f -name '*.dll' | sort)"
  fi
  if [[ -z "$leftovers" ]]; then
    echo "PASS $1: zero managed .dlls in publish dir"
    pass=$((pass + 1))
  else
    echo "FAIL $1: unexpected .dlls in publish dir: $leftovers"
    fail=$((fail + 1))
  fi
  runtime_leftovers="$(find "$2" -maxdepth 1 -type f \( -name 'libcoreclr*' -o -name 'coreclr.dll' -o -name 'libclrjit*' -o -name 'clrjit.dll' -o -name 'createdump*' \) | sort)"
  if [[ -z "$runtime_leftovers" ]]; then
    echo "PASS $1: zero CoreCLR runtime binaries in publish dir"
    pass=$((pass + 1))
  else
    echo "FAIL $1: unexpected CoreCLR binaries in publish dir: $runtime_leftovers"
    fail=$((fail + 1))
  fi
}

# Build the patched fork SDK into $WORK/sdk BEFORE isolating NUGET_PACKAGES.
BUILD_SDK_ARGS=(--out "$WORK/sdk")
if [[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]]; then
  BUILD_SDK_ARGS+=(--no-build)
fi
if ! "$ROOT/tools/dotnet-fork/build-sdk.sh" "${BUILD_SDK_ARGS[@]}" > "$WORK/build-sdk.log" 2>&1; then
  echo "FAIL build-sdk: tools/dotnet-fork/build-sdk.sh failed"
  sed 's/^/     /' "$WORK/build-sdk.log" | tail -40
  exit 1
fi

FORK_DOTNET="$WORK/sdk/dotnet$EXE_SUFFIX"
FORK_DOTNET_ROOT="$(win_path "$WORK/sdk")"
NUGET_DIR="$WORK/nuget"
mkdir -p "$NUGET_DIR"
NUGET_DIR_WIN="$(win_path "$NUGET_DIR")"

run_fork_publish() { # log args...
  local log="$1"; shift
  pub_rc=0
  DOTNET_ROOT="$FORK_DOTNET_ROOT" \
  NUGET_PACKAGES="$NUGET_DIR_WIN" \
  MSBUILDDISABLENODEREUSE=1 \
  DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 \
    "$FORK_DOTNET" publish "$@" > "$log" 2>&1 || pub_rc=$?
  return "$pub_rc"
}

run_fork_cmd() { # log subcommand args...
  local log="$1" subcmd="$2"; shift 2
  cmd_rc=0
  DOTNET_ROOT="$FORK_DOTNET_ROOT" \
  NUGET_PACKAGES="$NUGET_DIR_WIN" \
  MSBUILDDISABLENODEREUSE=1 \
  DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 \
    "$FORK_DOTNET" "$subcmd" "$@" > "$log" 2>&1 || cmd_rc=$?
  return "$cmd_rc"
}

# ---------------------------------------------------------------------------
# 1. SDK layout: Base Path resolves inside $WORK/sdk and no ilc exists
# ---------------------------------------------------------------------------
if should_run "sdk_layout"; then
  base_path_raw="$(DOTNET_ROOT="$FORK_DOTNET_ROOT" "$FORK_DOTNET" --info | sed -n 's/^[[:space:]]*Base Path:[[:space:]]*//p' | head -n 1 | tr -d '\r')"
  base_path="$(posix_path "$base_path_raw" | tr '\\' '/')"
  work_sdk_posix="$(posix_path "$WORK/sdk" | tr '\\' '/')"
  if [[ -n "$base_path" && "$base_path" == "$work_sdk_posix"/sdk/* ]]; then
    check_true "sdk_layout: fork dotnet resolves Base Path inside $WORK/sdk ($base_path)" 0
  else
    check_true "sdk_layout: fork dotnet resolves Base Path inside $WORK/sdk" 1 "got '$base_path'"
  fi

  ilc_leftovers="$(find "$WORK/sdk" \( -iname 'ilc' -o -iname 'ilc.exe' -o -iname 'ILCompiler.Build.Tasks.dll' \) | sort)"
  if [[ -z "$ilc_leftovers" ]]; then
    check_true "sdk_layout: zero ilc / ILCompiler.Build.Tasks.dll in fork SDK" 0
  else
    check_true "sdk_layout: zero ilc / ILCompiler.Build.Tasks.dll in fork SDK" 1 "$ilc_leftovers"
  fi
fi

# ---------------------------------------------------------------------------
# 2. Console app: System.Text.Json, [GeneratedRegex], GZipStream (PAL zlib),
#    RuntimeHostConfigurationOption, byte-identical output, incremental rebuild
# ---------------------------------------------------------------------------
if should_run "console"; then
  mkdir -p "$WORK/console"
  cat > "$WORK/console/ConsoleApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <ItemGroup>
    <RuntimeHostConfigurationOption Include="ForkSdk.FeatureFlag" Value="enabled-42" />
    <IlcArg Include="--feature:ForkSdk.CustomIlcArg=true" />
  </ItemGroup>
</Project>
XML
  cat > "$WORK/console/Program.cs" <<'CS'
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

var doc = new SampleDoc("fork-sdk", [2, 4, 6, 8]);
var json = JsonSerializer.Serialize(doc, SampleJsonContext.Default.SampleDoc);
Console.WriteLine($"json:{json}");

var m = TokenRegex().Match("id=789;tag=alpha");
Console.WriteLine($"regex:{m.Success}:{m.Groups[1].Value}:{m.Groups[2].Value}");

using var ms = new MemoryStream();
using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
{
    var bytes = Encoding.UTF8.GetBytes("compressed-payload-hello");
    gz.Write(bytes, 0, bytes.Length);
}
ms.Position = 0;
using var ds = new GZipStream(ms, CompressionMode.Decompress);
using var sr = new StreamReader(ds, Encoding.UTF8);
Console.WriteLine($"gzip:{sr.ReadToEnd()}");

Console.WriteLine($"knob:{AppContext.GetData("ForkSdk.FeatureFlag")}");

public record SampleDoc(string Name, int[] Items);

[JsonSerializable(typeof(SampleDoc))]
public partial class SampleJsonContext : JsonSerializerContext;

partial class Program
{
    [GeneratedRegex(@"id=(\d+);tag=(\w+)")]
    private static partial Regex TokenRegex();
}
CS

  platform_oracle_hook || exit 1
  ref_rc=0
  (
    export DOTNET_STARTUP_HOOKS="${ORACLE_HOOK:-}"
    "$DOTNET" run --project "$(win_path "$WORK/console/ConsoleApp.csproj")" -c Release -v quiet
  ) > "$WORK/console/ref.out" 2>&1 || ref_rc=$?

  pub_con="$WORK/console/pub"
  if run_fork_publish "$WORK/console/pub1.log" "$(win_path "$WORK/console/ConsoleApp.csproj")" \
      -c Release -r "$RID" -p:PublishAot=true -o "$(win_path "$pub_con")"; then
    check_true "console: plain fork dotnet publish -p:PublishAot=true succeeded" 0
    check_no_dlls "console" "$pub_con"

    con_bin="$pub_con/ConsoleApp$EXE_SUFFIX"
    [[ -x "$con_bin" ]]
    check_true "console: produced executable ConsoleApp$EXE_SUFFIX" "$?"

    fork_rc=0
    "$con_bin" > "$WORK/console/fork.out" 2>&1 || fork_rc=$?
    check_true "console: exit code matches dotnet run ($fork_rc == $ref_rc)" "$([[ $fork_rc == $ref_rc ]]; echo $?)"
    check_diff "console: stdout byte-identical to dotnet run" "$WORK/console/ref.out" "$WORK/console/fork.out"

    # Incremental rebuild check: changing OptimizationPreference triggers relink with --Ot,
    # and repeating with the same options skips LinkNative.
    if run_fork_publish "$WORK/console/pub2.log" "$(win_path "$WORK/console/ConsoleApp.csproj")" \
        -c Release -r "$RID" -p:PublishAot=true -p:OptimizationPreference=Speed -o "$(win_path "$pub_con")"; then
      grep -q "Generating native code (csharpc)" "$WORK/console/pub2.log"
      check_true "console: property change (-p:OptimizationPreference=Speed) triggers LinkNative" "$?"
      rsp_con="$WORK/console/obj/Release/net11.0/$RID/native/ConsoleApp.ilc.rsp"
      grep -q -- "--Ot" "$rsp_con"
      check_true "console: updated .ilc.rsp includes --Ot" "$?"
      grep -q -- "--feature:ForkSdk.CustomIlcArg=true" "$rsp_con"
      check_true "console: .ilc.rsp preserves project-defined IlcArg" "$?"
      grep -q -- "--feature:System.Diagnostics.Tracing.EventSource.IsSupported=false" "$rsp_con" \
        && grep -q -- "--feature:System.Linq.Enumerable.IsSizeOptimized=true" "$rsp_con" \
        && grep -q -- "--feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported=false" "$rsp_con"
      check_true "console: .ilc.rsp emits NativeAOT default feature switches" "$?"
      if [[ $HOST_OS == windows ]]; then
        grep -q -- "--feature:System.Threading.ThreadPool.UseWindowsThreadPool=true" "$rsp_con"
        check_true "console: .ilc.rsp emits Windows thread pool feature switch" "$?"
      fi
    else
      echo "FAIL console: rebuild with OptimizationPreference=Speed failed (rc=$pub_rc)"
      tail -n 30 "$WORK/console/pub2.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_fork_publish "$WORK/console/pub3.log" "$(win_path "$WORK/console/ConsoleApp.csproj")" \
        -c Release -r "$RID" -p:PublishAot=true -p:OptimizationPreference=Speed -o "$(win_path "$pub_con")"; then
      ! grep -q "Generating native code (csharpc)" "$WORK/console/pub3.log"
      check_true "console: unchanged rebuild skips LinkNative incrementally" "$?"
    else
      echo "FAIL console: no-op rebuild failed (rc=$pub_rc)"
      tail -n 30 "$WORK/console/pub3.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    # Guard against double-activation if Csharpc.PublishAot.targets is also imported
    # via CustomAfterMicrosoftCommonTargets on a patched fork SDK.
    mkdir -p "$WORK/console-mixed"
    cp "$WORK/console/ConsoleApp.csproj" "$WORK/console/Program.cs" "$WORK/console-mixed/"
    pub_mixed="$WORK/console-mixed/pub"
    if run_fork_publish "$WORK/console-mixed/pub.log" "$(win_path "$WORK/console-mixed/ConsoleApp.csproj")" \
        -c Release -r "$RID" -p:PublishAot=true \
        -p:CustomAfterMicrosoftCommonTargets="$(win_path "$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets")" \
        -o "$(win_path "$pub_mixed")"; then
      [[ -x "$pub_mixed/ConsoleApp$EXE_SUFFIX" ]]
      check_true "console: CustomAfterMicrosoftCommonTargets does not disable LinkNative on fork SDK" "$?"
      [[ ! -f "$WORK/console-mixed/obj/Release/net11.0/$RID/native/ConsoleApp.csharpc.rsp" ]]
      check_true "console: Csharpc.PublishAot.Overrides.targets skipped when Csharpc.NativeAot.targets imported" "$?"
    else
      echo "FAIL console: mixed Csharpc.PublishAot.targets publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/console-mixed/pub.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    # NativeCompilationDuringPublish=false skips NativeCompile during publish while
    # still allowing explicit build-time LinkNative invocation.
    mkdir -p "$WORK/console-nopub"
    cp "$WORK/console/ConsoleApp.csproj" "$WORK/console/Program.cs" "$WORK/console-nopub/"
    pub_nopub="$WORK/console-nopub/pub"
    if run_fork_publish "$WORK/console-nopub/pub.log" "$(win_path "$WORK/console-nopub/ConsoleApp.csproj")" \
        -c Release -r "$RID" -p:PublishAot=true -p:NativeCompilationDuringPublish=false \
        -o "$(win_path "$pub_nopub")"; then
      ! grep -q "Generating native code (csharpc)" "$WORK/console-nopub/pub.log" \
        && [[ -f "$pub_nopub/ConsoleApp.dll" ]] \
        && [[ ! -f "$WORK/console-nopub/bin/Release/net11.0/$RID/native/ConsoleApp$EXE_SUFFIX" ]]
      check_true "console: NativeCompilationDuringPublish=false skips LinkNative and NativeCompile on publish" "$?"
    else
      echo "FAIL console: publish with NativeCompilationDuringPublish=false failed (rc=$pub_rc)"
      tail -n 30 "$WORK/console-nopub/pub.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_fork_cmd "$WORK/console-nopub/build-link.log" msbuild "$(win_path "$WORK/console-nopub/ConsoleApp.csproj")" \
        -nologo -t:LinkNative -p:Configuration=Release -p:RuntimeIdentifier="$RID" \
        -p:PublishAot=true -p:NativeCompilationDuringPublish=false; then
      grep -q "Generating native code (csharpc)" "$WORK/console-nopub/build-link.log" \
        && [[ -x "$WORK/console-nopub/bin/Release/net11.0/$RID/native/ConsoleApp$EXE_SUFFIX" ]]
      check_true "console: explicit -t:LinkNative compiles native binary with NativeCompilationDuringPublish=false" "$?"
    else
      echo "FAIL console: explicit -t:LinkNative failed (rc=$cmd_rc)"
      tail -n 30 "$WORK/console-nopub/build-link.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  else
    echo "FAIL console: fork dotnet publish failed (rc=$pub_rc)"
    tail -n 40 "$WORK/console/pub1.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 3 & 4. NativeLib=Shared (fork_add) and NativeLib=Static (fork_mul)
# ---------------------------------------------------------------------------
if (should_run "nativelib_shared" || should_run "nativelib_static") && [[ $HOST_OS == linux || $HOST_OS == macos || $HOST_OS == windows ]]; then
  mkdir -p "$WORK/nativelib"
  SHARED_NAME="libForkNative.so"
  STATIC_NAME="libForkNative.a"
  if [[ $HOST_OS == macos ]]; then
    SHARED_NAME="libForkNative.dylib"
  elif [[ $HOST_OS == windows ]]; then
    SHARED_NAME="ForkNative.dll"
    STATIC_NAME="ForkNative.lib"
  fi

  cat > "$WORK/nativelib/ForkNative.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/nativelib/Exports.cs" <<'CS'
using System.Runtime.InteropServices;

public static class ForkExports
{
    [UnmanagedCallersOnly(EntryPoint = "fork_add")]
    public static int ForkAdd(int a, int b) => a + b;

    [UnmanagedCallersOnly(EntryPoint = "fork_mul")]
    public static int ForkMul(int a, int b) => a * b;
}
CS

  if should_run "nativelib_shared"; then
    cat > "$WORK/nativelib/host_shared.c" <<'C'
#include <stdio.h>
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <dlfcn.h>
#endif

typedef int (*fn2)(int, int);

int main(int argc, char **argv) {
    (void)argc;
#ifdef _WIN32
    HMODULE h = LoadLibraryA(argv[1]);
    if (!h) { fprintf(stderr, "LoadLibraryA failed: %lu\n", GetLastError()); return 1; }
    fn2 fork_add = (fn2)(void*)GetProcAddress(h, "fork_add");
    if (!fork_add) { fprintf(stderr, "GetProcAddress failed\n"); return 2; }
#else
    void *h = dlopen(argv[1], RTLD_NOW);
    if (!h) { fprintf(stderr, "dlopen: %s\n", dlerror()); return 1; }
    fn2 fork_add = (fn2)dlsym(h, "fork_add");
    if (!fork_add) { fprintf(stderr, "dlsym failed\n"); return 2; }
#endif
    printf("fork_add=%d\n", fork_add(19, 23));
    fflush(stdout);
#ifndef _WIN32
    dlclose(h);
#endif
    return 0;
}
C
    pub_shared="$WORK/nativelib/pub-shared"
    if run_fork_publish "$WORK/nativelib/shared.log" "$(win_path "$WORK/nativelib/ForkNative.csproj")" \
        -c Release -r "$RID" -p:PublishAot=true -p:NativeLib=Shared -o "$(win_path "$pub_shared")"; then
      [[ -f "$pub_shared/$SHARED_NAME" ]]
      check_true "nativelib_shared: produced $SHARED_NAME" "$?"

      shared_host_flags=()
      [[ $HOST_OS == linux ]] && shared_host_flags=(-ldl)
      if "$CC" "$WORK/nativelib/host_shared.c" "${shared_host_flags[@]}" -o "$WORK/nativelib/host_shared$EXE_SUFFIX" > "$WORK/nativelib/shared-cc.log" 2>&1; then
        "$WORK/nativelib/host_shared$EXE_SUFFIX" "$(win_path "$pub_shared/$SHARED_NAME")" 2>&1 | tr -d '\r' > "$WORK/nativelib/shared.actual"
        printf 'fork_add=42\n' > "$WORK/nativelib/shared.expected"
        check_diff "nativelib_shared: dlopen/LoadLibrary fork_add output" "$WORK/nativelib/shared.expected" "$WORK/nativelib/shared.actual"
      else
        echo "FAIL nativelib_shared: compiling host_shared failed"
        sed 's/^/     /' "$WORK/nativelib/shared-cc.log" | head -20
        fail=$((fail + 1))
      fi
      allowed_dll=""; [[ $HOST_OS == windows ]] && allowed_dll="$SHARED_NAME"
      check_no_dlls "nativelib_shared" "$pub_shared" "$allowed_dll"
    else
      echo "FAIL nativelib_shared: fork dotnet publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/nativelib/shared.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  fi

  if should_run "nativelib_static"; then
    cat > "$WORK/nativelib/host_static.c" <<'C'
#include <stdio.h>

extern int fork_mul(int a, int b);

int main(void) {
    printf("fork_mul=%d\n", fork_mul(6, 7));
    fflush(stdout);
    return 0;
}
C
    pub_static="$WORK/nativelib/pub-static"
    if run_fork_publish "$WORK/nativelib/static.log" "$(win_path "$WORK/nativelib/ForkNative.csproj")" \
        -c Release -r "$RID" -p:PublishAot=true -p:NativeLib=Static -o "$(win_path "$pub_static")"; then
      [[ -f "$pub_static/$STATIC_NAME" ]]
      check_true "nativelib_static: produced $STATIC_NAME" "$?"
      static_link_ok=0
      case "$HOST_OS" in
        linux)   "$CC" "$WORK/nativelib/host_static.c" "$pub_static/$STATIC_NAME" -lpthread -ldl -lm -o "$WORK/nativelib/host_static" > "$WORK/nativelib/static-cc.log" 2>&1 && static_link_ok=1 ;;
        macos)   "$CC" "$WORK/nativelib/host_static.c" "$pub_static/$STATIC_NAME" -lm -ldl -pthread -o "$WORK/nativelib/host_static" > "$WORK/nativelib/static-cc.log" 2>&1 && static_link_ok=1 ;;
        windows) "$CC" "$WORK/nativelib/host_static.c" "$(win_path "$pub_static/$STATIC_NAME")" -fuse-ld=lld -rtlib=compiler-rt -unwindlib=libunwind -static -lole32 -lws2_32 -lntdll -lbcrypt -lssp -o "$WORK/nativelib/host_static.exe" > "$WORK/nativelib/static-cc.log" 2>&1 && static_link_ok=1 ;;
      esac
      if [[ $static_link_ok == 1 ]]; then
        "$WORK/nativelib/host_static$EXE_SUFFIX" 2>&1 | tr -d '\r' > "$WORK/nativelib/static.actual"
        printf 'fork_mul=42\n' > "$WORK/nativelib/static.expected"
        check_diff "nativelib_static: linked C host fork_mul output" "$WORK/nativelib/static.expected" "$WORK/nativelib/static.actual"
      else
        echo "FAIL nativelib_static: linking host_static failed"
        sed 's/^/     /' "$WORK/nativelib/static-cc.log" | head -20
        fail=$((fail + 1))
      fi
      check_no_dlls "nativelib_static" "$pub_static"
    else
      echo "FAIL nativelib_static: fork dotnet publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/nativelib/static.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  fi
fi

# ---------------------------------------------------------------------------
# 5. CustomNativeMain=true (--splitinit)
# ---------------------------------------------------------------------------
if should_run "splitinit" && [[ $HOST_OS == linux || $HOST_OS == macos || $HOST_OS == windows ]]; then
  mkdir -p "$WORK/splitinit"
  cat > "$WORK/splitinit/hostmain.c" <<'C'
#include <stdio.h>

int __managed__Main(int argc, char **argv);
int split_callback(int x);

int main(int argc, char **argv) {
    printf("host: start\n"); fflush(stdout);
    printf("host: before=%d\n", split_callback(3)); fflush(stdout);
    int rc = __managed__Main(argc, argv);
    printf("host: main_rc=%d\n", rc); fflush(stdout);
    printf("host: after=%d\n", split_callback(5)); fflush(stdout);
    return rc + 10;
}
C
  split_obj_ext=".o"; [[ $HOST_OS == windows ]] && split_obj_ext=".obj"
  split_host_obj="$WORK/splitinit/hostmain$split_obj_ext"
  "$CC" -O1 -c "$WORK/splitinit/hostmain.c" -o "$split_host_obj"

  cat > "$WORK/splitinit/SplitInitApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <CustomNativeMain>true</CustomNativeMain>
  </PropertyGroup>
  <ItemGroup>
    <UnmanagedEntryPointsAssembly Include="SplitInitApp" />
    <NativeLibrary Include="$(HostMainObject)" Condition="'$(HostMainObject)' != ''" />
  </ItemGroup>
</Project>
XML
  cat > "$WORK/splitinit/Program.cs" <<'CS'
using System.Runtime.InteropServices;

public static class Program
{
    static int s_calls;
    static readonly string s_state = Init();

    static string Init()
    {
        Console.WriteLine("managed: static init");
        return "ready";
    }

    [UnmanagedCallersOnly(EntryPoint = "split_callback")]
    public static int Callback(int x)
    {
        s_calls++;
        Console.WriteLine($"managed: callback({x}) call={s_calls} state={s_state}");
        return x * 10;
    }

    static int Main(string[] args)
    {
        Console.WriteLine($"managed: Main args=[{string.Join(",", args)}] cmd={Environment.GetCommandLineArgs().Length}");
        return 4;
    }
}
CS

  pub_split="$WORK/splitinit/pub"
  if run_fork_publish "$WORK/splitinit/pub.log" "$(win_path "$WORK/splitinit/SplitInitApp.csproj")" \
      -c Release -r "$RID" -p:PublishAot=true -p:HostMainObject="$(win_path "$split_host_obj")" -o "$(win_path "$pub_split")"; then
    split_rc=0
    "$pub_split/SplitInitApp$EXE_SUFFIX" first second > "$WORK/splitinit/raw" 2>&1 || split_rc=$?
    tr -d '\r' < "$WORK/splitinit/raw" > "$WORK/splitinit/actual"
    cat > "$WORK/splitinit/expected" <<'EOF'
host: start
managed: static init
managed: callback(3) call=1 state=ready
host: before=30
managed: Main args=[first,second] cmd=3
host: main_rc=4
managed: callback(5) call=2 state=ready
host: after=50
EOF
    check_diff "splitinit: host main calls __managed__Main and export" "$WORK/splitinit/expected" "$WORK/splitinit/actual"
    check_true "splitinit: exit code equals 14 (4 + 10)" "$([[ $split_rc == 14 ]]; echo $?)" "got $split_rc"
    check_no_dlls "splitinit" "$pub_split"
  else
    echo "FAIL splitinit: fork dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/splitinit/pub.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 6. NativeAOT validation / diagnostic parity
# ---------------------------------------------------------------------------
if should_run "diagnostics"; then
  mkdir -p "$WORK/diag/exe" "$WORK/diag/lib"
  cat > "$WORK/diag/exe/DiagExe.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
  echo 'System.Console.WriteLine("diag-exe");' > "$WORK/diag/exe/Program.cs"

  ! run_fork_publish "$WORK/diag/trim-false.log" "$(win_path "$WORK/diag/exe/DiagExe.csproj")" \
    -c Release -r "$RID" -p:PublishAot=true -p:PublishTrimmed=false -o "$(win_path "$WORK/diag/out-trim")" \
    && grep -q "PublishTrimmed is implied by native compilation" "$WORK/diag/trim-false.log"
  check_true "diagnostics: PublishTrimmed=false errors like NativeAOT" "$?"

  ! run_fork_publish "$WORK/diag/dyncode.log" "$(win_path "$WORK/diag/exe/DiagExe.csproj")" \
    -c Release -r "$RID" -p:PublishAot=true -p:DynamicCodeSupport=true -o "$(win_path "$WORK/diag/out-dyn")" \
    && grep -q "DynamicCodeSupport property cannot be set to true" "$WORK/diag/dyncode.log"
  check_true "diagnostics: DynamicCodeSupport=true errors like NativeAOT" "$?"

  ! run_fork_publish "$WORK/diag/exe-nativelib.log" "$(win_path "$WORK/diag/exe/DiagExe.csproj")" \
    -c Release -r "$RID" -p:PublishAot=true -p:NativeLib=Shared -o "$(win_path "$WORK/diag/out-exelib")" \
    && grep -q "NativeLib requires OutputType=Library" "$WORK/diag/exe-nativelib.log"
  check_true "diagnostics: NativeLib=Shared with OutputType=Exe errors like NativeAOT" "$?"

  echo '{}' > "$WORK/diag/exe/runtimeconfig.template.json"
  run_fork_publish "$WORK/diag/rtcfg.log" "$(win_path "$WORK/diag/exe/DiagExe.csproj")" \
    -c Release -r "$RID" -p:PublishAot=true -o "$(win_path "$WORK/diag/out-rtcfg")" \
    && grep -q "runtimeconfig.template.json that is not supported by PublishAot" "$WORK/diag/rtcfg.log"
  check_true "diagnostics: runtimeconfig.template.json emits NativeAOT warning" "$?"

  cat > "$WORK/diag/lib/DiagLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
  echo 'public static class Lib { public static int X() => 1; }' > "$WORK/diag/lib/Lib.cs"

  run_fork_publish "$WORK/diag/evsrc.log" "$(win_path "$WORK/diag/lib/DiagLib.csproj")" \
    -c Release -r "$RID" -p:PublishAot=true -p:NativeLib=Shared -p:EventSourceSupport=true -o "$(win_path "$WORK/diag/out-evsrc")" \
    && grep -q "EventSource is not supported or recommended" "$WORK/diag/evsrc.log"
  check_true "diagnostics: NativeLib=Shared with EventSourceSupport=true emits NativeAOT warning" "$?"
fi

# ---------------------------------------------------------------------------
# 8. TechEmpower Platform.csproj under patched fork SDK (explicit `platform` filter)
# ---------------------------------------------------------------------------
if should_run "platform"; then
  if [[ $HOST_OS != linux ]]; then
    echo "SKIP platform: Platform.csproj PublishAot smoke test runs on Linux only"
  else
    mkdir -p "$WORK/platform"
    cp -r "$ROOT/benchmarks/techempower/app"/. "$WORK/platform/"
    rm -rf "$WORK/platform/bin" "$WORK/platform/obj"
    pub_platform="$WORK/platform-pub"
    if run_fork_publish "$WORK/platform.log" "$WORK/platform/Platform.csproj" -c Release -r "$RID" \
        -p:PublishAot=true \
        -p:DatabaseProvider=Npgsql \
        -p:OptimizationPreference=Speed \
        -o "$(win_path "$pub_platform")"; then
      rsp_platform="$WORK/platform/obj/Release/net11.0/$RID/native/Platform.ilc.rsp"
      grep -q -- "--Ot" "$rsp_platform" && grep -q -- "--runtimeopt:gcServer=1" "$rsp_platform"
      check_true "platform: fork WriteIlcRspFileForCompilation emitted --Ot and gcServer=1" "$?"
      check_no_dlls "platform" "$pub_platform"

      if python3 - "$pub_platform" > "$WORK/platform-http.log" 2>&1 <<'PY'; then
import os, socket, subprocess, sys, time, urllib.request

pub_dir = sys.argv[1]
s = socket.socket()
s.bind(("127.0.0.1", 0))
port = s.getsockname()[1]
s.close()

env = dict(
    os.environ,
    URLS=f"http://127.0.0.1:{port}",
    ConnectionString="Host=127.0.0.1;Port=1;Database=hello_world;User Id=benchmarkdbuser;Password=benchmarkdbpass;SSL Mode=Disable",
)
proc = subprocess.Popen(
    [os.path.join(pub_dir, "Platform")],
    cwd=pub_dir,
    env=env,
    stdout=subprocess.PIPE,
    stderr=subprocess.STDOUT,
    text=True,
)
try:
    deadline = time.time() + 15
    last_err = None
    while time.time() < deadline:
        if proc.poll() is not None:
            out, _ = proc.communicate()
            raise RuntimeError(f"Platform exited early ({proc.returncode}):\n{out}")
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/plaintext", timeout=2) as r:
                plain_status, plain_body = r.status, r.read().decode("utf-8")
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/json", timeout=2) as r:
                json_status, json_body = r.status, r.read().decode("utf-8")
            break
        except Exception as e:
            last_err = e
            time.sleep(0.1)
    else:
        raise RuntimeError(f"Timed out waiting for Platform on port {port}: {last_err}")

    assert plain_status == 200 and plain_body == "Hello, World!", f"unexpected /plaintext: {plain_status} {plain_body!r}"
    assert json_status == 200 and json_body == '{"message":"Hello, World!"}', f"unexpected /json: {json_status} {json_body!r}"
finally:
    proc.terminate()
    try:
        proc.communicate(timeout=5)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.communicate()
PY
        check_true "platform: GET /plaintext and GET /json match TechEmpower responses" 0
      else
        check_true "platform: GET /plaintext and GET /json match TechEmpower responses" 1 "$(cat "$WORK/platform-http.log")"
      fi
    else
      echo "FAIL platform: fork dotnet publish failed (rc=$pub_rc)"
      tail -n 40 "$WORK/platform.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  fi
fi

# ---------------------------------------------------------------------------
# 7. Zero ILCompiler or NativeAOT NuGet packages downloaded during any test
# ---------------------------------------------------------------------------
if should_run "zero_ilcompiler_nuget" || [[ "$FILTER" == "platform" ]]; then
  ilc_pkgs="$(find "$NUGET_DIR" \( -iname '*ilcompiler*' -o -iname '*nativeaot*' \) | sort)"
  if [[ -z "$ilc_pkgs" ]]; then
    check_true "zero_ilcompiler_nuget: isolated NUGET_PACKAGES contains zero ILCompiler/NativeAOT packages" 0
  else
    check_true "zero_ilcompiler_nuget: isolated NUGET_PACKAGES contains zero ILCompiler/NativeAOT packages" 1 "$ilc_pkgs"
  fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
