#!/usr/bin/env bash
# End-to-end tests for genuine `dotnet publish -c Release -p:PublishAot=true`
# wired to `csharpc --ilc` through .NET 11's Microsoft.NETCore.Native.targets.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
CC="${CC:-clang}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$WORK"' EXIT
source "$ROOT/tests/platform.sh"

FILTER="${1:-}"
pass=0
fail=0

should_run() {
  [[ -z "$FILTER" || "$1" == *"$FILTER"* ]]
}

win_path() {
  if [[ $HOST_OS == windows ]]; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

case "$HOST_OS:$TARGET_ARCH" in
  linux:x86-64)   RID=linux-x64 ;;
  linux:arm64)    RID=linux-arm64 ;;
  macos:arm64)    RID=osx-arm64 ;;
  macos:x86-64)   RID=osx-x64 ;;
  windows:x86-64) RID=win-x64 ;;
  *) echo "unsupported host $HOST_OS:$TARGET_ARCH"; exit 1 ;;
esac

NONEXISTENT_ILC="/nonexistent-ilc-check"
[[ $HOST_OS == windows ]] && NONEXISTENT_ILC='C:\nonexistent-ilc-check'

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
  local leftovers allowed="${3:-}"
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
}

run_publish() { # log args...
  local log="$1"; shift
  pub_rc=0
  "$DOTNET" publish "$@" > "$log" 2>&1 || pub_rc=$?
  return "$pub_rc"
}

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }

CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets"
CSHARPC_DLL_MSBUILD="$(win_path "$CSHARPC_DLL")"
TARGETS_MSBUILD="$(win_path "$TARGETS")"

COMMON_PROPS=(
  "-p:IlcToolsPath=$NONEXISTENT_ILC"
  "-p:CustomAfterMicrosoftCommonTargets=$TARGETS_MSBUILD"
  "-p:CsharpcCompilerPath=$CSHARPC_DLL_MSBUILD"
)

# ---------------------------------------------------------------------------
# 1. Multi-project + LINQ + System.Text.Json source-gen + GZipStream +
#    exceptions + non-zero exit + incremental rebuild + zero .dlls
# ---------------------------------------------------------------------------
if should_run "multi"; then
  mkdir -p "$WORK/multi/CoreLib" "$WORK/multi/MultiApp"
  cat > "$WORK/multi/CoreLib/CoreLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsAotCompatible>true</IsAotCompatible>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/multi/CoreLib/Payload.cs" <<'CS'
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CoreLib;

public record Payload(string Label, int[] Numbers);

[JsonSerializable(typeof(Payload))]
public partial class PayloadJsonContext : JsonSerializerContext;

public static class PayloadHelpers
{
    public static string Process(Payload p)
    {
        var filtered = p.Numbers.Where(x => x % 2 == 0).Select(x => x * 3).ToArray();
        var updated = new Payload(p.Label + "-ok", filtered);
        var json = JsonSerializer.Serialize(updated, PayloadJsonContext.Default.Payload);

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            gz.Write(bytes, 0, bytes.Length);
        }
        ms.Position = 0;
        using var outMs = new MemoryStream();
        using (var gzIn = new GZipStream(ms, CompressionMode.Decompress))
            gzIn.CopyTo(outMs);
        return Encoding.UTF8.GetString(outMs.ToArray());
    }

    public static string ProbeException()
    {
        try
        {
            throw new InvalidOperationException("expected-failure");
        }
        catch (InvalidOperationException ex)
        {
            return $"{ex.GetType().Name}:{ex.Message}";
        }
    }
}
CS
  noop_linker_arg="-Wl,--as-needed"
  [[ $HOST_OS == macos ]] && noop_linker_arg="-Wl,-dead_strip"
  [[ $HOST_OS == windows ]] && noop_linker_arg="-Wl,--gc-sections"
  cat > "$WORK/multi/MultiApp/MultiApp.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\\CoreLib\\CoreLib.csproj" />
  </ItemGroup>
  <ItemGroup Condition="'\$(TestExtraLinkerArg)' == 'true'">
    <LinkerArg Include="$noop_linker_arg" />
  </ItemGroup>
</Project>
XML
  cat > "$WORK/multi/MultiApp/Program.cs" <<'CS'
using CoreLib;

var input = new Payload("m8", [1, 2, 3, 4, 5, 6]);
Console.WriteLine(PayloadHelpers.Process(input));
Console.WriteLine(PayloadHelpers.ProbeException());
return 5;
CS

  exp_rc=0
  "$DOTNET" build "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -v quiet -nologo > /dev/null
  (cd "$WORK/multi/MultiApp" && "$DOTNET" run -c Release --no-build -v quiet 2>/dev/null) > "$WORK/multi.expected" || exp_rc=$?

  pub_multi="$WORK/multi/pub"
  if run_publish "$WORK/multi.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_multi")"; then
    rsp="$WORK/multi/MultiApp/obj/Release/net11.0/$RID/native/MultiApp.ilc.rsp"
    [[ -f "$rsp" ]]
    check_true "multi: real WriteIlcRspFileForCompilation produced MultiApp.ilc.rsp" "$?" "$rsp missing"

    act_rc=0
    "$pub_multi/MultiApp$EXE_SUFFIX" > "$WORK/multi.actual" 2>&1 || act_rc=$?
    check_diff "multi: stdout matches dotnet run" "$WORK/multi.expected" "$WORK/multi.actual"
    [[ "$act_rc" == "$exp_rc" && "$act_rc" == 5 ]]
    check_true "multi: exit code == $exp_rc" "$?" "got $act_rc"
    check_no_dlls "multi" "$pub_multi"

    if run_publish "$WORK/multi-inc.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" -o "$(win_path "$pub_multi")"; then
      if grep -q "Generating native code (csharpc)" "$WORK/multi-inc.log"; then
        check_true "multi: incremental publish skips LinkNative" 1 "LinkNative ran again"
      else
        check_true "multi: incremental publish skips LinkNative" 0
      fi
    else
      echo "FAIL multi: incremental publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-inc.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_publish "$WORK/multi-link-add.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" -p:TestExtraLinkerArg=true -o "$(win_path "$pub_multi")"; then
      grep -q "Generating native code (csharpc)" "$WORK/multi-link-add.log"
      check_true "multi: LinkerArg addition invalidates LinkNative" "$?" "LinkNative was skipped"
    else
      echo "FAIL multi: LinkerArg addition publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-link-add.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_publish "$WORK/multi-link-same.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" -p:TestExtraLinkerArg=true -o "$(win_path "$pub_multi")"; then
      if grep -q "Generating native code (csharpc)" "$WORK/multi-link-same.log"; then
        check_true "multi: unchanged LinkerArg skips LinkNative" 1 "LinkNative ran again"
      else
        check_true "multi: unchanged LinkerArg skips LinkNative" 0
      fi
    else
      echo "FAIL multi: unchanged LinkerArg publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-link-same.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_publish "$WORK/multi-link-rem.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" -o "$(win_path "$pub_multi")"; then
      grep -q "Generating native code (csharpc)" "$WORK/multi-link-rem.log"
      check_true "multi: LinkerArg removal invalidates LinkNative" "$?" "LinkNative was skipped"
    else
      echo "FAIL multi: LinkerArg removal publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-link-rem.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  else
    echo "FAIL multi: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/multi.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 2. OptimizationPreference=Size, StackTraceSupport=false,
#    InvariantGlobalization=true, plus StripSymbols=false debug-info check
# ---------------------------------------------------------------------------
if should_run "options"; then
  mkdir -p "$WORK/options"
  cat > "$WORK/options/OptApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <OptimizationPreference>Size</OptimizationPreference>
    <StackTraceSupport>false</StackTraceSupport>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/options/Program.cs" <<'CS'
using System.Globalization;

AppContext.TryGetSwitch("System.Globalization.Invariant", out bool inv);
Console.WriteLine($"inv={inv};culture={CultureInfo.CurrentCulture.Name == ""}");
try
{
    throw new InvalidOperationException("boom");
}
catch (Exception ex)
{
    Console.WriteLine($"hasTrace={ex.StackTrace != null};msg={ex.Message}");
}
CS

  pub_opt="$WORK/options/pub"
  if run_publish "$WORK/opt.log" "$WORK/options/OptApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_opt")"; then
    rsp="$WORK/options/obj/Release/net11.0/$RID/native/OptApp.ilc.rsp"
    grep -q -- "--Os" "$rsp" \
      && grep -q -- "--feature:System.Globalization.Invariant=true" "$rsp" \
      && grep -q -- "--feature:System.Diagnostics.StackTrace.IsSupported=false" "$rsp"
    check_true "options: .ilc.rsp carries Size/Invariant/StackTrace=false flags" "$?"

    run_expect_zero_raw "$WORK/opt.actual" "$pub_opt/OptApp$EXE_SUFFIX" || true
    cat > "$WORK/opt.expected" <<'EOF'
inv=True;culture=True
hasTrace=False;msg=boom
EOF
    if [[ $HOST_OS == windows ]]; then
      perl -pi -e 's/\n/\r\n/g' "$WORK/opt.expected"
    fi
    check_diff "options: InvariantGlobalization + StackTraceSupport=false output" "$WORK/opt.expected" "$WORK/opt.actual"
    check_no_dlls "options" "$pub_opt"
  else
    echo "FAIL options: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/opt.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  if [[ $HOST_OS == linux ]]; then
    pub_unstripped="$WORK/options/pub-unstripped"
    if run_publish "$WORK/opt-nostrip.log" "$WORK/options/OptApp.csproj" -c Release -r "$RID" \
        "${COMMON_PROPS[@]}" -p:StripSymbols=false -o "$(win_path "$pub_unstripped")"; then
      readelf -S "$pub_unstripped/OptApp" | grep -q '\.debug_info' \
        && readelf -S "$pub_unstripped/OptApp" | grep -q '\.symtab'
      check_true "options: StripSymbols=false preserves DWARF .debug_info and .symtab" "$?"
    else
      echo "FAIL options: StripSymbols=false publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/opt-nostrip.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  fi
fi

# ---------------------------------------------------------------------------
# 3. DirectPInvoke + NativeLibrary (C static archive) + NativeSystemLibrary
# ---------------------------------------------------------------------------
if should_run "direct-pinvoke"; then
  mkdir -p "$WORK/dp"
  cat > "$WORK/dp/native_math.c" <<'C'
int native_add(int a, int b) { return a + b; }
int native_scale(int x, int factor) { return x * factor; }
C
  dp_obj_ext=".o"
  dp_lib_name="libnativemath.a"
  dp_define_prop=""
  dp_syslib_item=""
  if [[ $HOST_OS == windows ]]; then
    dp_obj_ext=".obj"
    dp_lib_name="nativemath.lib"
    dp_define_prop='<DefineConstants>$(DefineConstants);WINDOWS</DefineConstants>'
  else
    dp_syslib_item='<NativeSystemLibrary Include="m" />'
  fi
  ar_tool="ar"; command -v llvm-ar > /dev/null 2>&1 && ar_tool="llvm-ar"
  "$CC" -c "$WORK/dp/native_math.c" -o "$WORK/dp/native_math$dp_obj_ext"
  "$ar_tool" rcs "$WORK/dp/$dp_lib_name" "$WORK/dp/native_math$dp_obj_ext"

  cat > "$WORK/dp/DirectPInvokeApp.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    $dp_define_prop
  </PropertyGroup>
  <ItemGroup>
    <DirectPInvoke Include="nativemath" />
    <NativeLibrary Include="$dp_lib_name" />
    $dp_syslib_item
  </ItemGroup>
</Project>
XML
  cat > "$WORK/dp/Program.cs" <<'CS'
using System.Runtime.InteropServices;

#if WINDOWS
Console.WriteLine($"add={Native.native_add(19, 23)} scale={Native.native_scale(5, 5)}");
#else
Console.WriteLine($"add={Native.native_add(19, 23)} scale={Native.native_scale(5, 5)} floor={(int)Native.floor(3.75)}");
#endif

static partial class Native
{
    [DllImport("nativemath")]
    internal static extern int native_add(int a, int b);

    [DllImport("nativemath")]
    internal static extern int native_scale(int x, int factor);

#if !WINDOWS
    [DllImport("m")]
    internal static extern double floor(double x);
#endif
}
CS

  pub_dp="$WORK/dp/pub"
  if run_publish "$WORK/dp.log" "$WORK/dp/DirectPInvokeApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_dp")"; then
    run_expect_zero "$WORK/dp.actual" "$pub_dp/DirectPInvokeApp$EXE_SUFFIX" || true
    if [[ $HOST_OS == windows ]]; then
      printf 'add=42 scale=25\n' > "$WORK/dp.expected"
    else
      printf 'add=42 scale=25 floor=3\n' > "$WORK/dp.expected"
    fi
    check_diff "direct-pinvoke: static NativeLibrary + NativeSystemLibrary" "$WORK/dp.expected" "$WORK/dp.actual"
    check_no_dlls "direct-pinvoke" "$pub_dp"
  else
    echo "FAIL direct-pinvoke: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/dp.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 4. NativeLib=Shared and NativeLib=Static (Linux, macOS, Windows)
# ---------------------------------------------------------------------------
if should_run "nativelib" && [[ $HOST_OS == linux || $HOST_OS == macos || $HOST_OS == windows ]]; then
  mkdir -p "$WORK/nativelib"
  SHARED_NAME="libNativeExports.so"
  STATIC_NAME="libNativeExports.a"
  if [[ $HOST_OS == macos ]]; then
    SHARED_NAME="libNativeExports.dylib"
  elif [[ $HOST_OS == windows ]]; then
    SHARED_NAME="NativeExports.dll"
    STATIC_NAME="NativeExports.lib"
  fi

  cat > "$WORK/nativelib/NativeExports.csproj" <<'XML'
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

public static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "cs_add")]
    public static int Add(int a, int b) => a + b;

    [UnmanagedCallersOnly(EntryPoint = "cs_fib")]
    public static int Fib(int n)
    {
        if (n <= 1) return n;
        int a = 0, b = 1;
        for (int i = 2; i <= n; i++)
        {
            int next = a + b;
            a = b;
            b = next;
        }
        return b;
    }

    [UnmanagedCallersOnly(EntryPoint = "cs_log_sum")]
    public static int LogSum(int a, int b)
    {
        int sum = a + b;
        Console.WriteLine($"managed:{a}+{b}={sum}");
        return sum;
    }
}
CS

  cat > "$WORK/nativelib/host_shared.c" <<'C'
#include <stdio.h>
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <dlfcn.h>
#endif

typedef int (*fn2)(int, int);
typedef int (*fn1)(int);

int main(int argc, char **argv) {
    (void)argc;
#ifdef _WIN32
    HMODULE h = LoadLibraryA(argv[1]);
    if (!h) { fprintf(stderr, "LoadLibraryA failed: %lu\n", GetLastError()); return 1; }
    fn2 cs_add = (fn2)(void*)GetProcAddress(h, "cs_add");
    fn1 cs_fib = (fn1)(void*)GetProcAddress(h, "cs_fib");
    fn2 cs_log_sum = (fn2)(void*)GetProcAddress(h, "cs_log_sum");
    if (!cs_add || !cs_fib || !cs_log_sum) { fprintf(stderr, "GetProcAddress failed\n"); return 2; }
#else
    void *h = dlopen(argv[1], RTLD_NOW);
    if (!h) { fprintf(stderr, "dlopen: %s\n", dlerror()); return 1; }
    fn2 cs_add = (fn2)dlsym(h, "cs_add");
    fn1 cs_fib = (fn1)dlsym(h, "cs_fib");
    fn2 cs_log_sum = (fn2)dlsym(h, "cs_log_sum");
    if (!cs_add || !cs_fib || !cs_log_sum) { fprintf(stderr, "dlsym failed\n"); return 2; }
#endif
    int s = cs_log_sum(10, 32);
    printf("add=%d fib=%d sum=%d\n", cs_add(7, 8), cs_fib(10), s);
    fflush(stdout);
#ifndef _WIN32
    dlclose(h);
#endif
    return 0;
}
C

  cat > "$WORK/nativelib/host_static.c" <<'C'
#include <stdio.h>

extern int cs_add(int a, int b);
extern int cs_fib(int n);
extern int cs_log_sum(int a, int b);

int main(void) {
    int s = cs_log_sum(10, 32);
    printf("add=%d fib=%d sum=%d\n", cs_add(7, 8), cs_fib(10), s);
    fflush(stdout);
    return 0;
}
C

  cat > "$WORK/nativelib/expected" <<'EOF'
managed:10+32=42
add=15 fib=55 sum=42
EOF

  pub_shared="$WORK/nativelib/pub-shared"
  if run_publish "$WORK/nl-shared.log" "$WORK/nativelib/NativeExports.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -p:NativeLib=Shared -o "$(win_path "$pub_shared")"; then
    [[ -f "$pub_shared/$SHARED_NAME" ]]
    check_true "nativelib-shared: produced $SHARED_NAME" "$?"
    printf '%s\n' cs_add cs_fib cs_log_sum > "$WORK/nativelib/exports.expected"
    platform_exported_syms "$pub_shared/$SHARED_NAME" > "$WORK/nativelib/exports.actual"
    check_diff "nativelib-shared: export table matches [UnmanagedCallersOnly] entries" "$WORK/nativelib/exports.expected" "$WORK/nativelib/exports.actual"

    shared_host_flags=()
    [[ $HOST_OS == linux ]] && shared_host_flags=(-ldl)
    if "$CC" "$WORK/nativelib/host_shared.c" "${shared_host_flags[@]}" -o "$WORK/nativelib/host_shared$EXE_SUFFIX" > "$WORK/nl-shared-cc.log" 2>&1; then
      run_expect_zero "$WORK/nl-shared.actual" "$WORK/nativelib/host_shared$EXE_SUFFIX" "$(win_path "$pub_shared/$SHARED_NAME")" || true
      check_diff "nativelib-shared: dynamic load host output" "$WORK/nativelib/expected" "$WORK/nl-shared.actual"
    else
      echo "FAIL nativelib-shared: building host_shared failed"
      sed 's/^/     /' "$WORK/nl-shared-cc.log" | head -20
      fail=$((fail + 1))
    fi
    allowed_dll=""; [[ $HOST_OS == windows ]] && allowed_dll="$SHARED_NAME"
    check_no_dlls "nativelib-shared" "$pub_shared" "$allowed_dll"
  else
    echo "FAIL nativelib-shared: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/nl-shared.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  pub_static="$WORK/nativelib/pub-static"
  if run_publish "$WORK/nl-static.log" "$WORK/nativelib/NativeExports.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -p:NativeLib=Static -o "$(win_path "$pub_static")"; then
    [[ -f "$pub_static/$STATIC_NAME" ]]
    check_true "nativelib-static: produced $STATIC_NAME" "$?"
    static_link_ok=0
    case "$HOST_OS" in
      linux) "$CC" "$WORK/nativelib/host_static.c" "$pub_static/$STATIC_NAME" -lpthread -ldl -lm -o "$WORK/nativelib/host_static" > "$WORK/nl-static-cc.log" 2>&1 && static_link_ok=1 ;;
      macos) "$CC" "$WORK/nativelib/host_static.c" "$pub_static/$STATIC_NAME" -lm -ldl -pthread -o "$WORK/nativelib/host_static" > "$WORK/nl-static-cc.log" 2>&1 && static_link_ok=1 ;;
      windows) "$CC" "$WORK/nativelib/host_static.c" "$(win_path "$pub_static/$STATIC_NAME")" -fuse-ld=lld -rtlib=compiler-rt -unwindlib=libunwind -static -lole32 -lws2_32 -lntdll -lbcrypt -lssp -o "$WORK/nativelib/host_static.exe" > "$WORK/nl-static-cc.log" 2>&1 && static_link_ok=1 ;;
    esac
    if [[ $static_link_ok == 1 ]]; then
      run_expect_zero "$WORK/nl-static.actual" "$WORK/nativelib/host_static$EXE_SUFFIX" || true
      check_diff "nativelib-static: linked C host output" "$WORK/nativelib/expected" "$WORK/nl-static.actual"
    else
      echo "FAIL nativelib-static: linking host_static failed"
      sed 's/^/     /' "$WORK/nl-static-cc.log" | head -20
      fail=$((fail + 1))
    fi
    check_no_dlls "nativelib-static" "$pub_static"
  else
    echo "FAIL nativelib-static: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/nl-static.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 5. CustomNativeMain=true (--splitinit): host main calls __managed__Main
#    and [UnmanagedCallersOnly(EntryPoint)] (Linux, macOS, Windows)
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
  if run_publish "$WORK/splitinit.log" "$WORK/splitinit/SplitInitApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -p:HostMainObject="$(win_path "$split_host_obj")" -o "$(win_path "$pub_split")"; then
    rsp_split="$WORK/splitinit/obj/Release/net11.0/$RID/native/SplitInitApp.ilc.rsp"
    grep -q -- "--splitinit" "$rsp_split"
    check_true "splitinit: real WriteIlcRspFileForCompilation emitted --splitinit" "$?"

    split_rc=0
    "$pub_split/SplitInitApp$EXE_SUFFIX" first second > "$WORK/splitinit.raw" 2>&1 || split_rc=$?
    tr -d '\r' < "$WORK/splitinit.raw" > "$WORK/splitinit.actual"
    cat > "$WORK/splitinit.expected" <<'EOF'
host: start
managed: static init
managed: callback(3) call=1 state=ready
host: before=30
managed: Main args=[first,second] cmd=3
host: main_rc=4
managed: callback(5) call=2 state=ready
host: after=50
EOF
    check_diff "splitinit: host main calls __managed__Main and export" "$WORK/splitinit.expected" "$WORK/splitinit.actual"
    [[ "$split_rc" == 14 ]]
    check_true "splitinit: exit code == 14" "$?" "got $split_rc"
    check_no_dlls "splitinit" "$pub_split"
  else
    echo "FAIL splitinit: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/splitinit.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 6. Small ASP.NET Core minimal API app under PublishAot=true (Linux: Kestrel)
# ---------------------------------------------------------------------------
if should_run "webapi" && [[ $HOST_OS == linux ]]; then
  mkdir -p "$WORK/web"
  cat > "$WORK/web/WebApi.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/web/Program.cs" <<'CS'
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
var app = builder.Build();
app.MapGet("/ping", () => "pong");
app.MapGet("/sum/{a:int}/{b:int}", (int a, int b) => $"{a + b}");
await app.StartAsync();
var port = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
    .Addresses.Select(a => new Uri(a).Port).Single();

foreach (var path in new[] { "/ping", "/sum/19/23", "/missing" })
    Console.WriteLine(path + " -> " + await Get(port, path));

await app.StopAsync();

static async Task<string> Get(int port, string path)
{
    using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port));
    await s.SendAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"), SocketFlags.None);
    using var ms = new MemoryStream();
    var buf = new byte[4096];
    int n;
    while ((n = await s.ReceiveAsync(buf, SocketFlags.None)) > 0)
        ms.Write(buf, 0, n);
    var text = Encoding.UTF8.GetString(ms.ToArray());
    var parts = text.Split("\r\n\r\n", 2);
    return parts[0].Split("\r\n")[0] + "|" + (parts.Length > 1 ? parts[1] : "");
}
CS

  "$DOTNET" build "$WORK/web/WebApi.csproj" -c Release -v quiet -nologo > /dev/null
  (cd "$WORK/web" && "$DOTNET" run -c Release --no-build -v quiet 2>/dev/null) > "$WORK/web.expected" || {
    echo "FAIL webapi: dotnet run failed"
    fail=$((fail + 1))
  }
  pub_web="$WORK/web/pub"
  if run_publish "$WORK/web.log" "$WORK/web/WebApi.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_web")"; then
    run_expect_zero_raw "$WORK/web.actual" "$pub_web/WebApi$EXE_SUFFIX" || true
    check_diff "webapi: Kestrel MapGet self-request matches dotnet run" "$WORK/web.expected" "$WORK/web.actual"
    check_no_dlls "webapi" "$pub_web"
  else
    echo "FAIL webapi: dotnet publish failed (rc=$pub_rc)"
    cat "$WORK/web.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 7. NuGet package integration (<UseCsharpcPublishAot>true</UseCsharpcPublishAot>)
# ---------------------------------------------------------------------------
if should_run "nuget"; then
  mkdir -p "$WORK/nuget/feed" "$WORK/nuget/pkgs" "$WORK/nuget/app"
  VER="0.1.0-publishaot.$$"
  pack_ok=0
  if [[ -n "${CSHARPC_SDK_FEED:-}" ]]; then
    sdk_feed="$CSHARPC_SDK_FEED"
    [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1 && sdk_feed="$(cygpath -u "$sdk_feed")"
    if cp "$sdk_feed"/Csharpc.Sdk.*.nupkg "$WORK/nuget/feed/" 2>/dev/null; then
      VER="$(ls "$WORK/nuget/feed" | sed -n 's/^Csharpc\.Sdk\.\(.*\)\.nupkg$/\1/p' | head -n 1)"
      [[ -n "$VER" ]] && pack_ok=1
    fi
    (( pack_ok == 1 )) || echo "CSHARPC_SDK_FEED '$CSHARPC_SDK_FEED' has no Csharpc.Sdk.*.nupkg" > "$WORK/nuget-pack.log"
  elif "$DOTNET" pack "$ROOT/src/Csharpc.Sdk/Csharpc.Sdk.csproj" -c Release \
      -p:PackageVersion="$VER" -o "$(win_path "$WORK/nuget/feed")" -v quiet > "$WORK/nuget-pack.log" 2>&1; then
    pack_ok=1
  fi
  if (( pack_ok == 1 )); then
    cat > "$WORK/nuget/nuget.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="csharpc-local" value="$(win_path "$WORK/nuget/feed")" />
  </packageSources>
</configuration>
XML
    cat > "$WORK/nuget/app/NugetPublishAot.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="$VER" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML
    cat > "$WORK/nuget/app/Program.cs" <<'CS'
using System.Text.Json;
using System.Text.Json.Serialization;

var item = new Item("pkg", [10, 20, 30]);
Console.WriteLine(JsonSerializer.Serialize(item, AppJsonContext.Default.Item));

record Item(string Name, int[] Values);

[JsonSerializable(typeof(Item))]
partial class AppJsonContext : JsonSerializerContext;
CS

    pkgs_win="$(win_path "$WORK/nuget/pkgs")"
    feed_win="$(win_path "$WORK/nuget/feed")"
    cache_win="$(win_path "${NUGET_PACKAGES:-$HOME/.nuget/packages}")"
    if "$DOTNET" restore "$WORK/nuget/app/NugetPublishAot.csproj" \
        --configfile "$(win_path "$WORK/nuget/nuget.config")" \
        -r "$RID" -p:RestorePackagesPath="$pkgs_win" \
        --source "$feed_win" --source "$cache_win" -v quiet > "$WORK/nuget-restore.log" 2>&1; then
      (cd "$WORK/nuget/app" && "$DOTNET" run -c Release -r "$RID" --no-restore -v quiet \
        -p:RestorePackagesPath="$pkgs_win" 2>/dev/null) > "$WORK/nuget.expected"
      pub_nuget="$WORK/nuget/pub"
      if run_publish "$WORK/nuget-pub.log" "$WORK/nuget/app/NugetPublishAot.csproj" -c Release -r "$RID" \
          --no-restore -p:RestorePackagesPath="$pkgs_win" \
          -p:IlcToolsPath="$NONEXISTENT_ILC" \
          -o "$(win_path "$pub_nuget")"; then
        run_expect_zero_raw "$WORK/nuget.actual" "$pub_nuget/NugetPublishAot$EXE_SUFFIX" || true
        check_diff "nuget: UseCsharpcPublishAot=true matches dotnet run" "$WORK/nuget.expected" "$WORK/nuget.actual"
        check_no_dlls "nuget" "$pub_nuget"
      else
        echo "FAIL nuget: dotnet publish failed (rc=$pub_rc)"
        tail -n 30 "$WORK/nuget-pub.log" | sed 's/^/     /'
        fail=$((fail + 1))
      fi
    else
      echo "FAIL nuget: dotnet restore failed"
      tail -n 30 "$WORK/nuget-restore.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  else
    echo "FAIL nuget: dotnet pack Csharpc.Sdk failed"
    tail -n 30 "$WORK/nuget-pack.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 8. TechEmpower Platform.csproj under PublishAot=true (explicit `platform` filter)
# ---------------------------------------------------------------------------
if [[ -n "$FILTER" && "platform" == *"$FILTER"* ]]; then
  if [[ $HOST_OS != linux ]]; then
    echo "SKIP platform: Platform.csproj PublishAot smoke test runs on Linux only"
  else
    mkdir -p "$WORK/platform"
    cp -r "$ROOT/benchmarks/techempower/app"/. "$WORK/platform/"
    rm -rf "$WORK/platform/bin" "$WORK/platform/obj"
    pub_platform="$WORK/platform-pub"
    if run_publish "$WORK/platform.log" "$WORK/platform/Platform.csproj" -c Release -r "$RID" \
        -p:PublishAot=true \
        -p:DatabaseProvider=Npgsql \
        -p:OptimizationPreference=Speed \
        "${COMMON_PROPS[@]}" -o "$(win_path "$pub_platform")"; then
      rsp_platform="$WORK/platform/obj/Release/net11.0/$RID/native/Platform.ilc.rsp"
      grep -q -- "--Ot" "$rsp_platform" && grep -q -- "--runtimeopt:gcServer=1" "$rsp_platform"
      check_true "platform: real WriteIlcRspFileForCompilation emitted --Ot and gcServer=1" "$?"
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
      echo "FAIL platform: dotnet publish failed (rc=$pub_rc)"
      tail -n 40 "$WORK/platform.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  fi
fi

# ---------------------------------------------------------------------------
# 9. IlcOrderFile, ServerGarbageCollection, and explicit rejection diagnostics
# ---------------------------------------------------------------------------
if should_run "ilc-flags"; then
  mkdir -p "$WORK/flags/order" "$WORK/flags/gc" "$WORK/flags/reject"
  cat > "$WORK/flags/order/OrderPub.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <PublishAot>true</PublishAot>
    <IlcOrderFile>order.txt</IlcOrderFile>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/flags/order/Program.cs" <<'CS'
using System.Runtime.CompilerServices;

unsafe class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Alpha() => 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Beta() => 2;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Gamma() => 3;

    static int Main()
    {
        delegate*<int> a = &Alpha, b = &Beta, c = &Gamma;
        Console.WriteLine($"{(nint)c < (nint)a && (nint)a < (nint)b}:{a() + b() + c()}");
        return 0;
    }
}
CS
  cat > "$WORK/flags/order/order.txt" <<'TXT'
OrderPub_Program__Gamma
OrderPub_Program__Alpha
OrderPub_Program__Beta
TXT
  pub_order="$WORK/flags/order-pub"
  if run_publish "$WORK/flags/order.log" "$WORK/flags/order/OrderPub.csproj" -c Release -r "$RID" \
      -p:PublishAot=true "${COMMON_PROPS[@]}" -o "$(win_path "$pub_order")"; then
    grep -q -- "--order:" "$WORK/flags/order/obj/Release/net11.0/$RID/native/OrderPub.ilc.rsp"
    check_true "ilc-flags: IlcRspFile forwards --order" "$?"
    run_expect_zero "$WORK/flags/order.actual" "$pub_order/OrderPub$EXE_SUFFIX" || true
    order_out="$(cat "$WORK/flags/order.actual")"
    [[ "$order_out" == "True:6" ]]
    check_true "ilc-flags: PublishAot IlcOrderFile orders functions" "$?" "got '$order_out'"
  else
    echo "FAIL ilc-flags: OrderPub publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/flags/order.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  cat > "$WORK/flags/gc/ServerGcPub.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <PublishAot>true</PublishAot>
    <ServerGarbageCollection>true</ServerGarbageCollection>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/flags/gc/Program.cs" <<'CS'
using System.Runtime;
Console.WriteLine($"{GCSettings.IsServerGC == (Environment.ProcessorCount > 1)}:{GCSettings.IsServerGC}");
CS
  pub_gc="$WORK/flags/gc-pub"
  if run_publish "$WORK/flags/gc.log" "$WORK/flags/gc/ServerGcPub.csproj" -c Release -r "$RID" \
      -p:PublishAot=true "${COMMON_PROPS[@]}" -o "$(win_path "$pub_gc")"; then
    run_expect_zero "$WORK/flags/gc.actual" "$pub_gc/ServerGcPub$EXE_SUFFIX" || true
    gc_out="$(cat "$WORK/flags/gc.actual")"
    run_expect_zero "$WORK/flags/gc-off.actual" env DOTNET_gcServer=0 "$pub_gc/ServerGcPub$EXE_SUFFIX" || true
    gc_off="$(cat "$WORK/flags/gc-off.actual")"
    [[ "$gc_out" == True:* && "$gc_off" == *:False ]]
    check_true "ilc-flags: PublishAot ServerGarbageCollection toggles GCSettings.IsServerGC" "$?" "got '$gc_out' / '$gc_off'"
  else
    echo "FAIL ilc-flags: ServerGcPub publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/flags/gc.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  # Csharpc.Sdk.targets forwarding via UseCsharpc=true -p:ServerGarbageCollection=true, -p:IlcOrderFile, and -p:UseSystemResourceKeys=true
  SDK_TARGETS_MSBUILD="$(win_path "$ROOT/src/Csharpc.Sdk/build/Csharpc.Sdk.targets")"
  mkdir -p "$WORK/flags/sdk-fwd" "$WORK/flags/reskeys"
  cat > "$WORK/flags/sdk-fwd/SdkFwd.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
XML
  cp "$WORK/flags/order/Program.cs" "$WORK/flags/sdk-fwd/Program.cs"
  cp "$WORK/flags/order/order.txt" "$WORK/flags/sdk-fwd/order.txt"
  cat > "$WORK/flags/sdk-fwd/order.txt" <<'TXT'
SdkFwd_Program__Gamma
SdkFwd_Program__Alpha
SdkFwd_Program__Beta
TXT
  if "$DOTNET" build "$WORK/flags/sdk-fwd/SdkFwd.csproj" -c Release -r "$RID" \
      -p:UseCsharpc=true -p:CustomAfterMicrosoftCommonTargets="$SDK_TARGETS_MSBUILD" \
      -p:CsharpcCompilerPath="$CSHARPC_DLL_MSBUILD" \
      -p:IlcOrderFile=order.txt \
      -p:ServerGarbageCollection=true > "$WORK/flags/sdk-fwd.log" 2>&1; then
    run_expect_zero "$WORK/flags/sdk-fwd.actual" "$WORK/flags/sdk-fwd/bin/Release/net11.0/$RID/SdkFwd$EXE_SUFFIX" || true
    sdk_fwd_out="$(cat "$WORK/flags/sdk-fwd.actual")"
    [[ "$sdk_fwd_out" == "True:6" ]]
    check_true "ilc-flags: Csharpc.Sdk forwards -p:IlcOrderFile and -p:ServerGarbageCollection" "$?" "got '$sdk_fwd_out'"
  else
    echo "FAIL ilc-flags: Csharpc.Sdk forwarding build failed"
    tail -n 30 "$WORK/flags/sdk-fwd.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  cat > "$WORK/flags/reskeys/ResKeys.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/flags/reskeys/Program.cs" <<'CS'
using System;
using System.Collections.Generic;
Console.WriteLine(new NullReferenceException().Message);
try { typeof(int[]).GetInterfaceMap(typeof(IEnumerable<int>)); }
catch (ArgumentException e) { Console.WriteLine(e.Message); }
Console.WriteLine(typeof(object).Assembly.GetManifestResourceNames().Length);
CS
  if "$DOTNET" build "$WORK/flags/reskeys/ResKeys.csproj" -c Release -r "$RID" \
      -p:UseCsharpc=true -p:CustomAfterMicrosoftCommonTargets="$SDK_TARGETS_MSBUILD" \
      -p:CsharpcCompilerPath="$CSHARPC_DLL_MSBUILD" \
      -p:UseSystemResourceKeys=true > "$WORK/flags/reskeys.log" 2>&1; then
    run_expect_zero "$WORK/flags/reskeys.actual" "$WORK/flags/reskeys/bin/Release/net11.0/$RID/ResKeys$EXE_SUFFIX" || true
    reskeys_out="$(paste -sd '|' "$WORK/flags/reskeys.actual")"
    [[ "$reskeys_out" == "Arg_NullReferenceException|Argument_ArrayGetInterfaceMap|0" ]]
    check_true "ilc-flags: Csharpc.Sdk -p:UseSystemResourceKeys=true outputs exact resource keys" "$?" "got '$reskeys_out'"
  else
    echo "FAIL ilc-flags: Csharpc.Sdk -p:UseSystemResourceKeys=true build failed"
    tail -n 30 "$WORK/flags/reskeys.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  mkdir -p "$WORK/flags/desc/AllLib"
  cat > "$WORK/flags/desc/AllLib/AllLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
</Project>
XML
  echo 'public class AllLibType { public static void Hi() {} }' > "$WORK/flags/desc/AllLib/AllLib.cs"
  cat > "$WORK/flags/desc/DescApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>DescApp</AssemblyName>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <PublishAot>true</PublishAot>
    <IlcExportUnmanagedEntrypoints>true</IlcExportUnmanagedEntrypoints>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="AllLib/AllLib.csproj" GlobalPropertiesToRemove="PublishAot" />
    <EmbeddedResource Include="ILLink.Descriptors.xml"><LogicalName>ILLink.Descriptors.xml</LogicalName></EmbeddedResource>
    <TrimmerRootDescriptor Include="NonEmbedded.xml" />
    <RuntimeHostConfigurationOption Include="DescFeature.On" Value="true" />
    <RuntimeHostConfigurationOption Include="DescFeature.Off" Value="false" />
  </ItemGroup>
</Project>
XML
  cat > "$WORK/flags/desc/ILLink.Descriptors.xml" <<'XML'
<linker>
  <type fullname="DescTarget">
    <method name="KeptViaEmbedded" />
    <method signature="System.Void Overload(System.Int32)" />
    <method name="KeptFeatureOn" feature="DescFeature.On" featurevalue="true" />
    <method name="SkippedFeatureOff" feature="DescFeature.Off" featurevalue="true" />
    <field name="KeptField" />
    <property signature="System.Int32 KeptProp" />
    <event signature="System.EventHandler KeptEvent" />
  </type>
  <type fullname="DescTarget/KeptNested" />
  <type fullname="OnlyMethodType">
    <method name="OnlyMethod" />
  </type>
  <type fullname="NothingType" preserve="nothing" />
</linker>
XML
  cat > "$WORK/flags/desc/NonEmbedded.xml" <<'XML'
<linker>
  <assembly fullname="AllLib" />
  <assembly fullname="DescApp">
    <type fullname="DescTarget">
      <method name="KeptViaStandalone" />
    </type>
    <type fullname="AllType" preserve="all" />
    <type fullname="OpenGen`1">
      <method name=".ctor" />
    </type>
  </assembly>
</linker>
XML
  cat > "$WORK/flags/desc/Program.cs" <<'CS'
using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

static bool HasMember(Type t, string name) => t.GetMembers().Any(m => m.Name == name);
static int DeclaredMemberCount(Type t) => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Length;
static bool HasNested(Type t, string name) => t.GetNestedType(name, BindingFlags.NonPublic | BindingFlags.Public) != null;
static int CtorCount(Type t) => t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length;
static bool HasOverloadInt(Type t) => t.GetMethods().Any(m => m.Name == "Overload" && m.GetParameters() is [{ ParameterType: var p }] && p == typeof(int));
static bool HasOverloadString(Type t) => t.GetMethods().Any(m => m.Name == "Overload" && m.GetParameters() is [{ ParameterType: var p }] && p == typeof(string));

var allLibT = Type.GetType("AllLibType, AllLib");
Console.WriteLine($"alllib:{allLibT != null && HasMember(allLibT, "Hi")}");
Console.WriteLine($"embedded:{HasMember(typeof(DescTarget), nameof(DescTarget.KeptViaEmbedded))}");
Console.WriteLine($"standalone:{HasMember(typeof(DescTarget), nameof(DescTarget.KeptViaStandalone))}");
Console.WriteLine($"unkept:{HasMember(typeof(DescTarget), nameof(DescTarget.NotKept))}");
Console.WriteLine($"overload-int:{HasOverloadInt(typeof(DescTarget))}");
Console.WriteLine($"overload-str:{HasOverloadString(typeof(DescTarget))}");
Console.WriteLine($"feat-on:{HasMember(typeof(DescTarget), nameof(DescTarget.KeptFeatureOn))}");
Console.WriteLine($"feat-off:{HasMember(typeof(DescTarget), nameof(DescTarget.SkippedFeatureOff))}");
Console.WriteLine($"field:{HasMember(typeof(DescTarget), nameof(DescTarget.KeptField))}");
Console.WriteLine($"prop:{HasMember(typeof(DescTarget), nameof(DescTarget.KeptProp))}");
Console.WriteLine($"event:{HasMember(typeof(DescTarget), nameof(DescTarget.KeptEvent))}");
Console.WriteLine($"nested-kept:{HasNested(typeof(DescTarget), "KeptNested")}");
Console.WriteLine($"nested-unkept:{HasNested(typeof(DescTarget), "UnkeptNested")}");
Console.WriteLine($"only-method:{HasMember(typeof(OnlyMethodType), nameof(OnlyMethodType.OnlyMethod))}");
Console.WriteLine($"nothing-type:{Type.GetType("NothingType") != null}");
Console.WriteLine($"nothing-members:{DeclaredMemberCount(typeof(NothingType))}");
Console.WriteLine($"all-type:{HasMember(typeof(AllType), nameof(AllType.Alpha))}");
Console.WriteLine($"all-nested:{HasNested(typeof(AllType), "AllNested")}");
GC.KeepAlive(new OpenGen<int>(1));
Console.WriteLine($"opengen-ctors:{CtorCount(typeof(OpenGen<int>))}");

GC.KeepAlive(new DirectClass[0]);
GC.KeepAlive(new DerivedClass());
GC.KeepAlive((object)new BoxedStruct { V = 7 });
GC.KeepAlive(typeof(StructTypeofOnly));
GC.KeepAlive(new UsedGeneric<Atom>());
unsafe
{
    IntPtr self = NativeLibrary.GetMainProgramHandle();
    foreach (var name in new[] { "pub_uncond", "pub_base", "pub_open", "pub_closed", "pub_boxed_struct", "pub_typeof_struct", "pub_unused", "pub_unused_struct_arr", "pub_direct_arr" })
    {
        if (NativeLibrary.TryGetExport(self, name, out IntPtr p))
            Console.WriteLine($"{name}:{((delegate* unmanaged<int>)p)()}");
        else
            Console.WriteLine($"{name}:missing");
    }
}

class DescTarget
{
    public static void KeptViaEmbedded() { }
    public static void KeptViaStandalone() { }
    public static void NotKept() { }
    public static void Overload(int x) { }
    public static void Overload(string s) { }
    public static void KeptFeatureOn() { }
    public static void SkippedFeatureOff() { }
    public int KeptField;
    public int KeptProp { get; set; }
    public event EventHandler? KeptEvent { add { } remove { } }
    class KeptNested { }
    class UnkeptNested { }
}

class OnlyMethodType
{
    public static void OnlyMethod() { }
}

class NothingType
{
    public void Unused() { }
}

class AllType
{
    public void Alpha() { }
    class AllNested { }
}

class OpenGen<T>
{
    public OpenGen() { }
    public OpenGen(int x) { }
}

class DirectClass { }
class BaseClass { }
class DerivedClass : BaseClass { }
struct BoxedStruct { public int V; }
struct StructTypeofOnly { }
class UsedGeneric<T> { }
class Atom { }
class UnusedClass { }
struct UnusedStruct { }

static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "pub_uncond")] static int Uncond() => 1;
    [UnmanagedCallersOnly(EntryPoint = "pub_base", AssociatedSourceType = typeof(BaseClass))] static int BaseFn() => 2;
    [UnmanagedCallersOnly(EntryPoint = "pub_open", AssociatedSourceType = typeof(UsedGeneric<>))] static int OpenFn() => 3;
    [UnmanagedCallersOnly(EntryPoint = "pub_closed", AssociatedSourceType = typeof(UsedGeneric<Atom>))] static int ClosedFn() => 4;
    [UnmanagedCallersOnly(EntryPoint = "pub_boxed_struct", AssociatedSourceType = typeof(BoxedStruct))] static int BoxedStructFn() => 5;
    [UnmanagedCallersOnly(EntryPoint = "pub_typeof_struct", AssociatedSourceType = typeof(StructTypeofOnly))] static int TypeofStructFn() => 6;
    [UnmanagedCallersOnly(EntryPoint = "pub_unused", AssociatedSourceType = typeof(UnusedClass))] static int UnusedFn() => 7;
    [UnmanagedCallersOnly(EntryPoint = "pub_unused_struct_arr", AssociatedSourceType = typeof(UnusedStruct[]))] static int UnusedStructArrFn() => 8;
    [UnmanagedCallersOnly(EntryPoint = "pub_direct_arr", AssociatedSourceType = typeof(DirectClass[]))] static int DirectArrFn() => 9;
}
CS
  cat > "$WORK/flags/desc.expected" <<'OUT'
alllib:True
embedded:True
standalone:True
unkept:False
overload-int:True
overload-str:False
feat-on:True
feat-off:False
field:True
prop:True
event:True
nested-kept:True
nested-unkept:False
only-method:True
nothing-type:True
nothing-members:0
all-type:True
all-nested:True
opengen-ctors:2
pub_uncond:1
pub_base:2
pub_open:3
pub_closed:4
pub_boxed_struct:5
pub_typeof_struct:6
pub_unused:missing
pub_unused_struct_arr:missing
pub_direct_arr:missing
OUT
  run_publish "$WORK/flags/desc-pub.log" "$WORK/flags/desc/DescApp.csproj" -c Release -r "$RID" \
      -p:PublishAot=true "${COMMON_PROPS[@]}" -o "$(win_path "$WORK/flags/desc-pub")"
  pub_rc=$?
  check_true "ilc-flags: PublishAot TrimmerRootDescriptor + ILLink.Descriptors.xml + AssociatedSourceType builds" "$pub_rc" "$(tail -5 "$WORK/flags/desc-pub.log")"
  if [[ $pub_rc == 0 ]]; then
    run_expect_zero "$WORK/flags/desc.actual" "$WORK/flags/desc-pub/DescApp$EXE_SUFFIX" || true
    check_diff "ilc-flags: PublishAot descriptors and AssociatedSourceType runtime parity" "$WORK/flags/desc.expected" "$WORK/flags/desc.actual"
  fi
  cat > "$WORK/flags/desc/cli.cs" <<'CS'
using System;
using System.Linq;
static bool HasMethod(Type t, string name) => t.GetMethods().Any(m => m.Name == name);
Console.WriteLine(HasMethod(typeof(CliKeep), nameof(CliKeep.KeepMe)));
Console.WriteLine(HasMethod(typeof(CliKeep), nameof(CliKeep.DropMe)));
class CliKeep { public static void KeepMe() { } public static void DropMe() { } }
CS
  cat > "$WORK/flags/desc/cli.xml" <<'XML'
<linker><type fullname="CliKeep"><method name="KeepMe" /></type></linker>
XML
  "$DOTNET" "$CSHARPC_DLL" "$WORK/flags/desc/cli.cs" --descriptor "$WORK/flags/desc/cli.xml" -o "$WORK/flags/desc/cli$EXE_SUFFIX" > "$WORK/flags/cli-desc.log" 2>&1
  check_true "ilc-flags: standalone CLI --descriptor compiles" "$?" "$(tail -5 "$WORK/flags/cli-desc.log")"
  if [[ -x "$WORK/flags/desc/cli$EXE_SUFFIX" ]]; then
    printf 'True\nFalse\n' > "$WORK/flags/cli.expected"
    run_expect_zero "$WORK/flags/cli.actual" "$WORK/flags/desc/cli$EXE_SUFFIX" || true
    check_diff "ilc-flags: standalone CLI --descriptor output" "$WORK/flags/cli.expected" "$WORK/flags/cli.actual"
  fi
  echo '<linker' > "$WORK/flags/desc/bad.xml"
  ! "$DOTNET" "$CSHARPC_DLL" "$WORK/flags/desc/cli.cs" --descriptor "$WORK/flags/desc/bad.xml" -o "$WORK/flags/desc/bad$EXE_SUFFIX" > "$WORK/flags/cli-bad.log" 2>&1 \
    && grep -q "invalid XML" "$WORK/flags/cli-bad.log"
  check_true "ilc-flags: invalid --descriptor XML fails with explicit diagnostic" "$?"

  cat > "$WORK/flags/desc/subst.cs" <<'CS'
using System;
enum UIntKind : uint { Small = 1, High = 3000000000u }
class SubstProg
{
    static bool IsDisabled() => true;
    static int Cookie() => 1;
    static int Cookie<T>() => 77;
    static uint Flags() => 1u;
    static UIntKind Kind() => UIntKind.Small;
    static bool s_flag = true;
    class DeadBranchType { }
    static void Main()
    {
        if (IsDisabled()) Console.WriteLine(typeof(DeadBranchType).Name);
        if (Flags() < 100u) Console.WriteLine(typeof(DeadBranchType).Name);
        if (Kind() < UIntKind.Small) Console.WriteLine(typeof(DeadBranchType).Name);
        Console.WriteLine($"{IsDisabled()}:{Cookie()}:{Cookie<int>()}:{Flags() > 100u}:{Kind() > UIntKind.Small}:{s_flag}");
    }
}
CS
  cat > "$WORK/flags/desc/subst.xml" <<'XML'
<linker>
  <type fullname="SubstProg">
    <method signature="System.Boolean IsDisabled()" body="stub" />
    <method signature="System.Int32 Cookie()" body="stub" value="99" />
    <method signature="System.UInt32 Flags()" body="stub" value="3000000000" />
    <method signature="UIntKind Kind()" body="stub" value="3000000000" />
    <field name="s_flag" value="false" />
  </type>
</linker>
XML
  "$DOTNET" "$CSHARPC_DLL" "$WORK/flags/desc/subst.cs" --substitution "$WORK/flags/desc/subst.xml" -o "$WORK/flags/desc/subst$EXE_SUFFIX" > "$WORK/flags/cli-subst.log" 2>&1
  check_true "ilc-flags: standalone CLI --substitution compiles" "$?" "$(tail -5 "$WORK/flags/cli-subst.log")"
  if [[ -x "$WORK/flags/desc/subst$EXE_SUFFIX" ]]; then
    run_expect_zero "$WORK/flags/subst.actual" "$WORK/flags/desc/subst$EXE_SUFFIX" || true
    subst_out="$(cat "$WORK/flags/subst.actual")"
    [[ "$subst_out" == "False:99:77:True:True:False" ]]
    check_true "ilc-flags: standalone CLI --substitution output" "$?" "got '$subst_out'"
  fi

  mkdir -p "$WORK/flags/folded/FoldedLib" "$WORK/flags/folded/OtherLib" "$WORK/flags/folded/FoldedApp"
  cat > "$WORK/flags/folded/FoldedLib/FoldedLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
</Project>
XML
  echo 'public class FoldedLibType { public static void KeepLib() {} }' > "$WORK/flags/folded/FoldedLib/FoldedLib.cs"
  cat > "$WORK/flags/folded/OtherLib/OtherLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
</Project>
XML
  echo 'public class OtherLibType { public static void UnusedOther() {} }' > "$WORK/flags/folded/OtherLib/OtherLib.cs"
  cat > "$WORK/flags/folded/FoldedApp/FoldedApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <IlcExportUnmanagedEntrypoints>true</IlcExportUnmanagedEntrypoints>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../FoldedLib/FoldedLib.csproj" />
    <ProjectReference Include="../OtherLib/OtherLib.csproj" />
    <TrimmerRootDescriptor Include="folded.xml" />
  </ItemGroup>
</Project>
XML
  echo '<linker><assembly fullname="FoldedLib" /></linker>' > "$WORK/flags/folded/FoldedApp/folded.xml"
  cat > "$WORK/flags/folded/FoldedApp/Program.cs" <<'CS'
using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

static string HasMethodState(Type? t, string name)
{
    if (t == null) return "no-type";
    try { return t.GetMethods().Any(m => m.Name == name) ? "kept" : "missing"; }
    catch (NotSupportedException) { return "not-rooted"; }
}
Console.WriteLine($"folded-lib:{HasMethodState(Type.GetType("FoldedLibType"), "KeepLib")}");
Console.WriteLine($"folded-other:{HasMethodState(Type.GetType("OtherLibType"), "UnusedOther")}");
Console.WriteLine($"folded-app:{HasMethodState(Type.GetType("AppUnrelated"), "UnusedApp")}");
Console.WriteLine($"exp-other:{NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "folded_other_exp", out _)}");
Console.WriteLine($"exp-app:{NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "folded_app_exp", out _)}");

class AppUnrelated
{
    public static void UnusedApp() { }
    [UnmanagedCallersOnly(EntryPoint = "folded_app_exp", AssociatedSourceType = typeof(AppUnrelated[]))]
    static int AppFn() => 1;
    [UnmanagedCallersOnly(EntryPoint = "folded_other_exp", AssociatedSourceType = typeof(OtherLibType[]))]
    static int OtherFn() => 2;
}
CS
  "$DOTNET" "$CSHARPC_DLL" "$WORK/flags/folded/FoldedApp/FoldedApp.csproj" -o "$WORK/flags/folded/out/" > "$WORK/flags/folded.log" 2>&1
  check_true "ilc-flags: folded multi-project <assembly> descriptor compiles" "$?" "$(tail -5 "$WORK/flags/folded.log")"
  if [[ -x "$WORK/flags/folded/out/FoldedApp$EXE_SUFFIX" ]]; then
    printf 'folded-lib:kept\nfolded-other:not-rooted\nfolded-app:not-rooted\nexp-other:False\nexp-app:False\n' > "$WORK/flags/folded.expected"
    run_expect_zero "$WORK/flags/folded.actual" "$WORK/flags/folded/out/FoldedApp$EXE_SUFFIX" || true
    check_diff "ilc-flags: folded <assembly> roots only declaring project" "$WORK/flags/folded.expected" "$WORK/flags/folded.actual"
  fi
fi

# ---------------------------------------------------------------------------
# Android workload NativeAOT targets contract (#1202, #1203)
# ---------------------------------------------------------------------------
if should_run "android"; then
  mkdir -p "$WORK/android-targets/sdk" "$WORK/android-targets/fw" "$WORK/android-targets/ndk/aarch64" "$WORK/android-targets/obj/native"
  touch "$WORK/android-targets/sdk/libbootstrapperdll.o" \
        "$WORK/android-targets/sdk/libRuntime.WorkstationGC.a" \
        "$WORK/android-targets/sdk/libaotminipal.a" \
        "$WORK/android-targets/sdk/libstdc++compat.a" \
        "$WORK/android-targets/sdk/libilc-future.a" \
        "$WORK/android-targets/fw/libSystem.Security.Cryptography.Native.Android.a" \
        "$WORK/android-targets/ndk/libnaot-android.release-static-release.a" \
        "$WORK/android-targets/ndk/aarch64/libunwind.a"
  at_dir="$(win_path "$WORK/android-targets")"
  cat > "$WORK/android-targets/TestApp.proj" <<XML
<Project>
  <PropertyGroup>
    <TargetName>TestApp</TargetName>
    <PublishAot>true</PublishAot>
    <_AndroidRuntime>NativeAOT</_AndroidRuntime>
    <NativeLib>static</NativeLib>
    <StripSymbols>false</StripSymbols>
    <_targetOS>android</_targetOS>
    <_targetArchitectureWithAbi>arm64</_targetArchitectureWithAbi>
    <NativeIntermediateOutputPath>$at_dir/obj/native/</NativeIntermediateOutputPath>
    <NativeObject>$at_dir/obj/native/TestApp.o</NativeObject>
    <NativeBinary>$at_dir/libTestApp.a</NativeBinary>
    <IlcSdkPath>$at_dir/sdk</IlcSdkPath>
    <IlcFrameworkNativePath>$at_dir/fw</IlcFrameworkNativePath>
    <LinkNativeDependsOn></LinkNativeDependsOn>
    <_CsharpcPublishAotActive>true</_CsharpcPublishAotActive>
    <_AndroidNdkClangRuntimeDirectory>$at_dir/ndk</_AndroidNdkClangRuntimeDirectory>
    <_NdkAbi>aarch64</_NdkAbi>
  </PropertyGroup>
  <ItemGroup>
    <NativeLibrary Include="$at_dir/sdk/libbootstrapperdll.o" />
    <NativeLibrary Include="$at_dir/sdk/libRuntime.WorkstationGC.a" />
    <NativeLibrary Include="$at_dir/sdk/libaotminipal.a" />
    <NativeLibrary Include="$at_dir/sdk/libstdc++compat.a" />
    <NativeLibrary Include="$at_dir/sdk/libilc-future.a" />
    <NativeLibrary Include="$at_dir/fw/libSystem.Security.Cryptography.Native.Android.a" />
    <_NativeAotLinkLibraries Include="@(NativeLibrary);$at_dir/ndk/libnaot-android.release-static-release.a" />
  </ItemGroup>
  <Import Project="$(win_path "$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.Implementation.targets")" />
  <Target Name="_Verify" DependsOnTargets="_CsharpcPreparePublishAotRsp;_CsharpcAndroidFilterNativeAotLinkInputs">
    <WriteLinesToFile File="$at_dir/link-libs.txt" Lines="@(_NativeAotLinkLibraries)" Overwrite="true" />
    <WriteLinesToFile File="$at_dir/native-libs.txt" Lines="@(NativeLibrary)" Overwrite="true" />
    <WriteLinesToFile File="$at_dir/crt-libs.txt" Lines="@(_NativeAotCompilerRtLibs->'%(Identity)|%(NativeDontExportSymbols)')" Overwrite="true" />
  </Target>
</Project>
XML
  "$DOTNET" msbuild "$(win_path "$WORK/android-targets/TestApp.proj")" -t:_Verify -nologo -v:quiet > "$WORK/android-targets.log" 2>&1
  check_true "android-targets: MSBuild _CsharpcPreparePublishAotRsp + _CsharpcAndroidFilterNativeAotLinkInputs succeed" "$?" "$(tail -20 "$WORK/android-targets.log")"
  rsp_out="$WORK/android-targets/obj/native/TestApp.csharpc.rsp"
  if [[ -f "$rsp_out" ]]; then
    tr '\\' '/' < "$rsp_out" > "$WORK/android-targets/rsp.norm"
    grep -Fq -- "-o:$(printf '%s' "$at_dir" | tr '\\' '/')/obj/native/TestApp.o" "$WORK/android-targets/rsp.norm" \
      && grep -Fxq -- "--emit:obj" "$WORK/android-targets/rsp.norm" \
      && grep -Fxq -- "--nativelib:shared" "$WORK/android-targets/rsp.norm" \
      && ! grep -Fxq -- "--emit:exe" "$WORK/android-targets/rsp.norm" \
      && ! grep -Fxq -- "--nativelib:static" "$WORK/android-targets/rsp.norm"
    check_true "android-targets: rsp emits --emit:obj --nativelib:shared -o:TestApp.o (no exe/static)" "$?" "$(cat "$rsp_out")"
  else
    check_true "android-targets: rsp file generated" 1 "$rsp_out missing"
  fi
  if [[ -f "$WORK/android-targets/link-libs.txt" ]]; then
    ! grep -qE "libbootstrapperdll\.o|libRuntime\.WorkstationGC\.a|libaotminipal\.a|libstdc\+\+compat\.a|libilc-future\.a" "$WORK/android-targets/link-libs.txt" \
      && grep -q "libSystem.Security.Cryptography.Native.Android.a" "$WORK/android-targets/link-libs.txt" \
      && grep -q "libnaot-android.release-static-release.a" "$WORK/android-targets/link-libs.txt"
    check_true "android-targets: filters ILCompiler SDK libs while preserving BCL shims and libnaot-android" "$?" "$(cat "$WORK/android-targets/link-libs.txt")"
  else
    check_true "android-targets: link-libs.txt generated" 1 "missing"
  fi
  if [[ -f "$WORK/android-targets/native-libs.txt" ]]; then
    ! grep -qE "libbootstrapperdll\.o|libRuntime\.WorkstationGC\.a|libaotminipal\.a|libstdc\+\+compat\.a|libilc-future\.a" "$WORK/android-targets/native-libs.txt" \
      && grep -q "libSystem.Security.Cryptography.Native.Android.a" "$WORK/android-targets/native-libs.txt"
    check_true "android-targets: filters ILCompiler SDK libs from NativeLibrary too (.NET 11 37.2.65)" "$?" "$(cat "$WORK/android-targets/native-libs.txt")"
  else
    check_true "android-targets: native-libs.txt generated" 1 "missing"
  fi
  if [[ -f "$WORK/android-targets/crt-libs.txt" ]]; then
    grep -q "libunwind\.a|true" "$WORK/android-targets/crt-libs.txt"
    check_true "android-targets: adds NDK libunwind.a with NativeDontExportSymbols=true" "$?" "$(cat "$WORK/android-targets/crt-libs.txt")"
  else
    check_true "android-targets: crt-libs.txt generated" 1 "missing"
  fi

  # .NET 11 (37.2.65) unified pack layout: IlcSdkPath and IlcFrameworkNativePath share runtimes/<rid>/native/,
  # relative CppCompilerAndLinker resolved via _NdkBinDir, NativeLibrary read directly by _AndroidLinkNativeAotSharedLibrary,
  # and libunwind.a under lib/clang/<ver>/lib/linux/<abi>.
  mkdir -p "$WORK/android-targets-37/native" "$WORK/android-targets-37/obj/native" \
           "$WORK/android-targets-37/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin" \
           "$WORK/android-targets-37/ndk/toolchains/llvm/prebuilt/linux-x86_64/lib/clang/19/lib/linux/x86_64"
  touch "$WORK/android-targets-37/native/libbootstrapperdll.o" \
        "$WORK/android-targets-37/native/libRuntime.WorkstationGC.a" \
        "$WORK/android-targets-37/native/libRuntime.VxsortDisabled.a" \
        "$WORK/android-targets-37/native/libeventpipe-disabled.a" \
        "$WORK/android-targets-37/native/libstandalonegc-disabled.a" \
        "$WORK/android-targets-37/native/libaotminipal.a" \
        "$WORK/android-targets-37/native/libstdc++compat.a" \
        "$WORK/android-targets-37/native/libSystem.Security.Cryptography.Native.Android.a" \
        "$WORK/android-targets-37/native/libSystem.Native.a" \
        "$WORK/android-targets-37/native/libz.a" \
        "$WORK/android-targets-37/ndk/libnaot-android.release-static-release.a" \
        "$WORK/android-targets-37/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin/x86_64-linux-android28-clang" \
        "$WORK/android-targets-37/ndk/toolchains/llvm/prebuilt/linux-x86_64/lib/clang/19/lib/linux/x86_64/libunwind.a"
  at37_dir="$(win_path "$WORK/android-targets-37")"
  cat > "$WORK/android-targets-37/TestApp.proj" <<XML
<Project>
  <PropertyGroup>
    <TargetName>TestApp</TargetName>
    <PublishAot>true</PublishAot>
    <_AndroidRuntime>NativeAOT</_AndroidRuntime>
    <NativeLib>static</NativeLib>
    <StripSymbols>false</StripSymbols>
    <_targetOS>android</_targetOS>
    <_targetArchitectureWithAbi>x64</_targetArchitectureWithAbi>
    <NativeIntermediateOutputPath>$at37_dir/obj/native/</NativeIntermediateOutputPath>
    <NativeObject>$at37_dir/obj/native/TestApp.o</NativeObject>
    <NativeBinary>$at37_dir/libTestApp.a</NativeBinary>
    <IlcSdkPath>$at37_dir/native</IlcSdkPath>
    <IlcFrameworkNativePath>$at37_dir/native</IlcFrameworkNativePath>
    <LinkNativeDependsOn></LinkNativeDependsOn>
    <_CsharpcPublishAotActive>true</_CsharpcPublishAotActive>
    <CppCompilerAndLinker>x86_64-linux-android28-clang</CppCompilerAndLinker>
    <_NdkBinDir>$at37_dir/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin/</_NdkBinDir>
    <_AndroidNdkDirectory>$at37_dir/ndk/</_AndroidNdkDirectory>
    <_NdkAbi>x86_64</_NdkAbi>
  </PropertyGroup>
  <ItemGroup>
    <NativeLibrary Include="$at37_dir/native/libbootstrapperdll.o" />
    <NativeLibrary Include="$at37_dir/native/libRuntime.WorkstationGC.a" />
    <NativeLibrary Include="$at37_dir/native/libRuntime.VxsortDisabled.a" />
    <NativeLibrary Include="$at37_dir/native/libeventpipe-disabled.a" />
    <NativeLibrary Include="$at37_dir/native/libstandalonegc-disabled.a" />
    <NativeLibrary Include="$at37_dir/native/libaotminipal.a" />
    <NativeLibrary Include="$at37_dir/native/libstdc++compat.a" />
    <NativeLibrary Include="$at37_dir/native/libSystem.Security.Cryptography.Native.Android.a" />
    <NativeLibrary Include="$at37_dir/native/libSystem.Native.a" />
    <NativeLibrary Include="$at37_dir/native/libz.a" />
    <_NativeAotLinkLibraries Include="@(NativeLibrary);$at37_dir/ndk/libnaot-android.release-static-release.a" />
  </ItemGroup>
  <Import Project="$(win_path "$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.Implementation.targets")" />
  <Target Name="_Verify" DependsOnTargets="_CsharpcPreparePublishAotRsp;_CsharpcAndroidFilterNativeAotLinkInputs">
    <WriteLinesToFile File="$at37_dir/native-libs.txt" Lines="@(NativeLibrary)" Overwrite="true" />
    <WriteLinesToFile File="$at37_dir/link-libs.txt" Lines="@(_NativeAotLinkLibraries)" Overwrite="true" />
    <WriteLinesToFile File="$at37_dir/crt-libs.txt" Lines="@(_NativeAotCompilerRtLibs->'%(Identity)|%(NativeDontExportSymbols)')" Overwrite="true" />
  </Target>
</Project>
XML
  "$DOTNET" msbuild "$(win_path "$WORK/android-targets-37/TestApp.proj")" -t:_Verify -nologo -v:quiet > "$WORK/android-targets-37.log" 2>&1
  check_true "android-targets-37: .NET 11 37.2.65 contract succeeds" "$?" "$(tail -20 "$WORK/android-targets-37.log")"
  rsp37_out="$WORK/android-targets-37/obj/native/TestApp.csharpc.rsp"
  if [[ -f "$rsp37_out" ]]; then
    tr '\\' '/' < "$rsp37_out" > "$WORK/android-targets-37/rsp.norm"
    grep -Fq -- "--cc:$(printf '%s' "$at37_dir" | tr '\\' '/')/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin/x86_64-linux-android28-clang" "$WORK/android-targets-37/rsp.norm"
    check_true "android-targets-37: resolves relative CppCompilerAndLinker via _NdkBinDir for --cc" "$?" "$(cat "$rsp37_out")"
  else
    check_true "android-targets-37: rsp file generated" 1 "$rsp37_out missing"
  fi
  for list_name in native-libs link-libs; do
    list_file="$WORK/android-targets-37/$list_name.txt"
    if [[ -f "$list_file" ]]; then
      extra_ok=1
      if [[ "$list_name" == "link-libs" ]]; then
        grep -q "libnaot-android.release-static-release.a" "$list_file" || extra_ok=0
      fi
      [[ $extra_ok == 1 ]] \
        && ! grep -qE "libbootstrapperdll\.o|libRuntime\.WorkstationGC\.a|libRuntime\.VxsortDisabled\.a|libeventpipe-disabled\.a|libstandalonegc-disabled\.a|libaotminipal\.a|libstdc\+\+compat\.a" "$list_file" \
        && grep -q "libSystem.Security.Cryptography.Native.Android.a" "$list_file" \
        && grep -q "libSystem.Native.a" "$list_file" \
        && grep -q "libz.a" "$list_file"
      check_true "android-targets-37: unified pack keeps BCL shims and drops ILCompiler libs ($list_name)" "$?" "$(cat "$list_file")"
    else
      check_true "android-targets-37: $list_name.txt generated" 1 "missing"
    fi
  done
  if [[ -f "$WORK/android-targets-37/crt-libs.txt" ]]; then
    tr '\\' '/' < "$WORK/android-targets-37/crt-libs.txt" > "$WORK/android-targets-37/crt.norm"
    grep -q "lib/clang/19/lib/linux/x86_64/libunwind\.a|true" "$WORK/android-targets-37/crt.norm"
    check_true "android-targets-37: discovers libunwind.a from NDK clang resource dir" "$?" "$(cat "$WORK/android-targets-37/crt-libs.txt")"
  else
    check_true "android-targets-37: crt-libs.txt generated" 1 "missing"
  fi

  cat > "$WORK/android-targets-37/TestNativeAot.proj" <<XML
<Project>
  <PropertyGroup>
    <TargetName>TestNativeAot</TargetName>
    <PublishAot>true</PublishAot>
    <_AndroidRuntime>NativeAOT</_AndroidRuntime>
    <NativeLib>static</NativeLib>
    <StripSymbols>false</StripSymbols>
    <_targetOS>android</_targetOS>
    <_targetArchitectureWithAbi>x64</_targetArchitectureWithAbi>
    <NativeIntermediateOutputPath>$at37_dir/obj/native/</NativeIntermediateOutputPath>
    <NativeObject>$at37_dir/obj/native/TestNativeAot.o</NativeObject>
    <NativeBinary>$at37_dir/libTestNativeAot.a</NativeBinary>
    <IlcSdkPath>$at37_dir/native</IlcSdkPath>
    <IlcFrameworkNativePath>$at37_dir/native</IlcFrameworkNativePath>
    <LinkNativeDependsOn></LinkNativeDependsOn>
    <_CsharpcNativeAotActive>true</_CsharpcNativeAotActive>
    <CppCompilerAndLinker>x86_64-linux-android28-clang</CppCompilerAndLinker>
    <_NdkBinDir>$at37_dir/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin/</_NdkBinDir>
    <_AndroidNdkDirectory>$at37_dir/ndk/</_AndroidNdkDirectory>
    <_NdkAbi>x86_64</_NdkAbi>
  </PropertyGroup>
  <ItemGroup>
    <NativeLibrary Include="$at37_dir/native/libbootstrapperdll.o" />
    <NativeLibrary Include="$at37_dir/native/libRuntime.WorkstationGC.a" />
    <NativeLibrary Include="$at37_dir/native/libRuntime.VxsortDisabled.a" />
    <NativeLibrary Include="$at37_dir/native/libeventpipe-disabled.a" />
    <NativeLibrary Include="$at37_dir/native/libstandalonegc-disabled.a" />
    <NativeLibrary Include="$at37_dir/native/libaotminipal.a" />
    <NativeLibrary Include="$at37_dir/native/libstdc++compat.a" />
    <NativeLibrary Include="$at37_dir/native/libSystem.Security.Cryptography.Native.Android.a" />
    <NativeLibrary Include="$at37_dir/native/libSystem.Native.a" />
    <NativeLibrary Include="$at37_dir/native/libz.a" />
    <_NativeAotLinkLibraries Include="@(NativeLibrary);$at37_dir/ndk/libnaot-android.release-static-release.a" />
  </ItemGroup>
  <Import Project="$(win_path "$ROOT/src/Csharpc.Sdk/build/Csharpc.NativeAot.targets")" />
  <Target Name="_Verify" DependsOnTargets="_CsharpcAndroidFilterNativeAotLinkInputs">
    <WriteLinesToFile File="$at37_dir/naot-native-libs.txt" Lines="@(NativeLibrary)" Overwrite="true" />
    <WriteLinesToFile File="$at37_dir/naot-link-libs.txt" Lines="@(_NativeAotLinkLibraries)" Overwrite="true" />
  </Target>
</Project>
XML
  "$DOTNET" msbuild "$(win_path "$WORK/android-targets-37/TestNativeAot.proj")" -t:_Verify -nologo -v:quiet > "$WORK/android-targets-37-naot.log" 2>&1
  check_true "android-targets-37: Csharpc.NativeAot.targets unified pack filter succeeds" "$?" "$(tail -20 "$WORK/android-targets-37-naot.log")"
  for list_name in naot-native-libs naot-link-libs; do
    list_file="$WORK/android-targets-37/$list_name.txt"
    if [[ -f "$list_file" ]]; then
      extra_ok=1
      if [[ "$list_name" == "naot-link-libs" ]]; then
        grep -q "libnaot-android.release-static-release.a" "$list_file" || extra_ok=0
      fi
      [[ $extra_ok == 1 ]] \
        && ! grep -qE "libbootstrapperdll\.o|libRuntime\.WorkstationGC\.a|libRuntime\.VxsortDisabled\.a|libeventpipe-disabled\.a|libstandalonegc-disabled\.a|libaotminipal\.a|libstdc\+\+compat\.a" "$list_file" \
        && grep -q "libSystem.Security.Cryptography.Native.Android.a" "$list_file" \
        && grep -q "libSystem.Native.a" "$list_file" \
        && grep -q "libz.a" "$list_file"
      check_true "android-targets-37: Csharpc.NativeAot.targets keeps BCL shims and drops ILCompiler libs ($list_name)" "$?" "$(cat "$list_file")"
    else
      check_true "android-targets-37: $list_name.txt generated" 1 "missing"
    fi
  done
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
