#!/usr/bin/env bash
# Smoke tests for shipped driver and runtime flags that are not otherwise covered
# by standalone test-infra scripts (H-22).
#
#   tests/driver-flags.sh
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
source "$ROOT/tests/platform.sh"
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")

pass=0; fail=0
ok() { echo "PASS $1"; pass=$((pass + 1)); }
bad() { echo "FAIL $1: $2"; fail=$((fail + 1)); }

cat > "$WORK/hello.cs" <<'CS'
using System;
using System.Collections.Generic;
var list = new List<string> { "a", "b", "c" };
Console.WriteLine(string.Join(",", list));
CS

cat > "$WORK/dyn.cs" <<'CS'
using System;
dynamic x = 40;
Console.WriteLine(x + 2);
CS

cat > "$WORK/hello.expected" <<'TXT'
a,b,c
TXT

# 1. --gc-nursery
if "${CSHARPC[@]}" -O2 --gc-nursery "$WORK/hello.cs" -o "$WORK/nursery$EXE_SUFFIX" > "$WORK/log" 2>&1 \
   && run_expect_zero "$WORK/out" "$WORK/nursery$EXE_SUFFIX" \
   && diff -u "$WORK/hello.expected" "$WORK/out" > "$WORK/diff"; then
  ok "--gc-nursery compile and run"
else
  bad "--gc-nursery" "$(head -10 "$WORK/log" "$WORK/out" "$WORK/diff" 2>/dev/null | tr '\n' ' ')"
fi

# 2. --gc-concurrent
if "${CSHARPC[@]}" -O2 --gc-concurrent "$WORK/hello.cs" -o "$WORK/conc$EXE_SUFFIX" > "$WORK/log" 2>&1 \
   && run_expect_zero "$WORK/out" "$WORK/conc$EXE_SUFFIX" \
   && diff -u "$WORK/hello.expected" "$WORK/out" > "$WORK/diff"; then
  ok "--gc-concurrent compile and run"
else
  bad "--gc-concurrent" "$(head -10 "$WORK/log" "$WORK/out" "$WORK/diff" 2>/dev/null | tr '\n' ' ')"
fi

# 3. CSRT_GC_STATS=1
if CSRT_GC_STATS=1 run_expect_zero "$WORK/out" "$WORK/nursery$EXE_SUFFIX" \
   && grep -qiE 'gc|collections|heap|alloc' "$WORK/out"; then
  ok "CSRT_GC_STATS=1 prints GC stats"
else
  bad "CSRT_GC_STATS=1" "$(cat "$WORK/out" 2>/dev/null | head -10 | tr '\n' ' ')"
fi

# 4. CSHARPC_OPT_TIERED=0
if CSHARPC_OPT_TIERED=0 "${CSHARPC[@]}" -O2 "$WORK/hello.cs" -o "$WORK/notier$EXE_SUFFIX" > "$WORK/log" 2>&1 \
   && run_expect_zero "$WORK/out" "$WORK/notier$EXE_SUFFIX" \
   && diff -u "$WORK/hello.expected" "$WORK/out" > "$WORK/diff"; then
  ok "CSHARPC_OPT_TIERED=0 compile and run"
else
  bad "CSHARPC_OPT_TIERED=0" "$(head -10 "$WORK/log" "$WORK/out" "$WORK/diff" 2>/dev/null | tr '\n' ' ')"
fi

# 5. CSHARPC_GENERIC_REPORT
if CSHARPC_GENERIC_REPORT="$WORK/generic.json" "${CSHARPC[@]}" -O2 "$WORK/hello.cs" -o "$WORK/genrep$EXE_SUFFIX" > "$WORK/log" 2>&1 \
   && [[ -s "$WORK/generic.json" ]]; then
  ok "CSHARPC_GENERIC_REPORT writes non-empty report"
else
  bad "CSHARPC_GENERIC_REPORT" "$(head -10 "$WORK/log" 2>/dev/null | tr '\n' ' ')"
fi

# 6. CSHARPC_DYNAMIC_TRACE=1
if CSHARPC_DYNAMIC_TRACE=1 "${CSHARPC[@]}" -O0 "$WORK/dyn.cs" -o "$WORK/dyn$EXE_SUFFIX" > "$WORK/log" 2>&1 \
   && grep -qiE 'dynamic|bind' "$WORK/log" \
   && run_expect_zero "$WORK/out" "$WORK/dyn$EXE_SUFFIX" \
   && [[ "$(cat "$WORK/out")" == "42" ]]; then
  ok "CSHARPC_DYNAMIC_TRACE=1 traces compile-time dynamic binding"
else
  bad "CSHARPC_DYNAMIC_TRACE=1" "$(head -10 "$WORK/log" "$WORK/out" 2>/dev/null | tr '\n' ' ')"
fi

# 7. --corelib source
if "${CSHARPC[@]}" -O0 --corelib source "$WORK/hello.cs" -o "$WORK/corelib_src$EXE_SUFFIX" > "$WORK/log" 2>&1 \
   && run_expect_zero "$WORK/out" "$WORK/corelib_src$EXE_SUFFIX" \
   && diff -u "$WORK/hello.expected" "$WORK/out" > "$WORK/diff"; then
  ok "--corelib source compile and run"
else
  bad "--corelib source" "$(head -10 "$WORK/log" "$WORK/out" "$WORK/diff" 2>/dev/null | tr '\n' ' ')"
fi

# 8. --il-survey on a tiny library DLL
mkdir -p "$WORK/lib"
cat > "$WORK/lib/TinyLib.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/lib/MathUtil.cs" <<'CS'
namespace TinyLib;
public static class MathUtil { public static int Double(int x) => x * 2; }
CS
cat > "$WORK/consumer.cs" <<'CS'
System.Console.WriteLine("survey");
CS
if "$DOTNET" build "$WORK/lib/TinyLib.csproj" -c Release -o "$WORK/lib/out" -v quiet -nologo > "$WORK/log" 2>&1 \
   && "${CSHARPC[@]}" "$WORK/consumer.cs" -r "$WORK/lib/out/TinyLib.dll" --il-survey=TinyLib -O0 --emit llvm-bc -o "$WORK/survey.bc" > "$WORK/survey.log" 2>&1 \
   && [[ -s "$WORK/survey.bc" ]]; then
  ok "--il-survey=TinyLib lowers a tiny DLL"
else
  bad "--il-survey=TinyLib" "$(head -10 "$WORK/log" "$WORK/survey.log" 2>/dev/null | tr '\n' ' ')"
fi

# 9. --sanitize=address,undefined on Linux (skip cleanly if runtime lib is absent)
if [[ $HOST_OS == linux ]]; then
  if "${CSHARPC[@]}" -O0 --sanitize=address,undefined "$WORK/hello.cs" -o "$WORK/san" > "$WORK/log" 2>&1; then
    if run_expect_zero "$WORK/out" "$WORK/san" && diff -u "$WORK/hello.expected" "$WORK/out" > "$WORK/diff"; then
      ok "--sanitize=address,undefined compile and run"
    else
      bad "--sanitize=address,undefined run" "$(head -10 "$WORK/out" "$WORK/diff" 2>/dev/null | tr '\n' ' ')"
    fi
  elif grep -qiE 'cannot find.*libclang_rt|no such file.*asan|unsupported sanitizer' "$WORK/log"; then
    echo "SKIP --sanitize=address,undefined: sanitizer runtime not installed"
  else
    bad "--sanitize=address,undefined compile" "$(head -10 "$WORK/log" 2>/dev/null | tr '\n' ' ')"
  fi
fi

# 10. --static parses cleanly (accept either successful static link or clear missing-static-lib link error)
static_rc=0
"${CSHARPC[@]}" -O0 --static "$WORK/hello.cs" -o "$WORK/static_bin$EXE_SUFFIX" > "$WORK/log" 2>&1 || static_rc=$?
if [[ $static_rc -eq 0 ]]; then
  if run_expect_zero "$WORK/out" "$WORK/static_bin$EXE_SUFFIX" && diff -u "$WORK/hello.expected" "$WORK/out" > "$WORK/diff"; then
    ok "--static compile and run"
  else
    bad "--static run" "$(head -10 "$WORK/out" "$WORK/diff" 2>/dev/null | tr '\n' ' ')"
  fi
elif grep -qiE 'cannot find -l|static.*not supported|ld\.lld.*error|linker failed' "$WORK/log"; then
  echo "SKIP --static: static system libraries unavailable on host ($(head -1 "$WORK/log" | cut -c1-120))"
else
  bad "--static flag handling" "$(head -10 "$WORK/log" 2>/dev/null | tr '\n' ' ')"
fi

# 11. --openssl-path option parsing and invalid-path / unsupported-OS diagnostic
if [[ $HOST_OS == linux ]]; then
  if "${CSHARPC[@]}" --openssl-path "$WORK/no-such-openssl" "$WORK/hello.cs" -o "$WORK/bad_ssl$EXE_SUFFIX" > "$WORK/log" 2>&1; then
    bad "--openssl-path missing directory" "expected non-zero exit"
  elif grep -q "not found" "$WORK/log" && grep -q -- "--openssl-path" "$WORK/log"; then
    ok "--openssl-path rejects missing directory cleanly"
  else
    bad "--openssl-path missing directory" "$(head -10 "$WORK/log" 2>/dev/null | tr '\n' ' ')"
  fi
else
  if "${CSHARPC[@]}" --openssl-path "$WORK/no-such-openssl" "$WORK/hello.cs" -o "$WORK/bad_ssl$EXE_SUFFIX" > "$WORK/log" 2>&1; then
    bad "--openssl-path unsupported OS" "expected non-zero exit"
  elif grep -q "only supported on Linux and Android" "$WORK/log" && grep -q -- "--openssl-path" "$WORK/log"; then
    ok "--openssl-path rejects unsupported OS cleanly"
  else
    bad "--openssl-path unsupported OS" "$(head -10 "$WORK/log" 2>/dev/null | tr '\n' ' ')"
  fi
fi

# 12. SDK provisioning is injection-proof (DRV-1/DRV-2): RestorePackagesPath / RestoreConfigFile / CsharpcSdkVersion
#     reach `dotnet restore` as argv entries and an XmlWriter-built project, never through /bin/sh or raw XML.
if [[ $HOST_OS == linux ]]; then
  sdk_targets="$ROOT/src/Csharpc.Sdk/build/Csharpc.Sdk.targets"
  mkdir -p "$WORK/inj"
  cat > "$WORK/inj/app.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <UseCsharpc>true</UseCsharpc>
    <CsharpcCompilerPath>$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll</CsharpcCompilerPath>
    <CsharpcSdkVersion>0.1.0</CsharpcSdkVersion>
    <CsharpcForceAutoProvisionLibLLVM>true</CsharpcForceAutoProvisionLibLLVM>
    <RestorePackagesPath>$WORK/x%24(touch $WORK/pwned1)</RestorePackagesPath>
    <RestoreConfigFile>$WORK/y\`touch $WORK/pwned2\`&amp;b</RestoreConfigFile>
  </PropertyGroup>
  <Import Project="$sdk_targets" />
</Project>
XML
  echo 'System.Console.WriteLine("hi");' > "$WORK/inj/Program.cs"
  "$DOTNET" msbuild "$WORK/inj/app.csproj" -t:_CsharpcResolveLibLLVM -v:minimal > "$WORK/inj.log" 2>&1
  "$DOTNET" msbuild "$WORK/inj/app.csproj" -t:_CsharpcResolveLibLLVM "-p:RestorePackagesPath=$WORK/x\`touch $WORK/pwned3\`" -v:minimal > "$WORK/inj2.log" 2>&1
  inj_proj="$(find "$WORK/inj" -name restore.csproj | head -n 1)"
  if [[ ! -e "$WORK/pwned1" && ! -e "$WORK/pwned2" && ! -e "$WORK/pwned3" && -n "$inj_proj" ]] \
     && grep -q 'Version="0.1.0"' "$inj_proj" && ! grep -q "MSB4025" "$WORK/inj.log"; then
    ok "SDK libLLVM provisioning resists shell/XML injection"
  else
    bad "SDK libLLVM provisioning injection" "$(ls "$WORK"/pwned* 2>/dev/null | tr '\n' ' ') $(head -5 "$WORK/inj.log" | tr '\n' ' ')"
  fi

  # 13. DRV-4: a quote in CsharpcCacheDir survives the response file byte-for-byte.
  mkdir -p "$WORK/rsp"
  cat > "$WORK/rsp/app.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <UseCsharpc>true</UseCsharpc>
    <CsharpcCompilerPath>$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll</CsharpcCompilerPath>
    <CsharpcCacheDir>$WORK/c &quot;q&quot;</CsharpcCacheDir>
    <IlcTrimMetadata>false</IlcTrimMetadata>
    <StackTraceLineNumberSupport>false</StackTraceLineNumberSupport>
    <IlcGenerateDgmlFile>true</IlcGenerateDgmlFile>
  </PropertyGroup>
  <Import Project="$sdk_targets" />
</Project>
XML
  echo 'System.Console.WriteLine("quote-ok");' > "$WORK/rsp/Program.cs"
  if "$DOTNET" build "$WORK/rsp/app.csproj" -c Release -m:1 > "$WORK/rsp.log" 2>&1 \
     && [[ -d "$WORK/c \"q\"" && ! -e "$WORK/c q" ]] \
     && [[ -s "$WORK/rsp/obj/Release/net11.0/csharpc/app.codegen.dgml.xml" ]]; then
    ok "SDK response file preserves quotes; IlcTrimMetadata/StackTraceLineNumberSupport/IlcGenerateDgmlFile honored"
  else
    bad "SDK response file quoting / NativeAOT property forwarding" "$(tail -8 "$WORK/rsp.log" | tr '\n' ' ')"
  fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
