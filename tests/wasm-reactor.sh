#!/usr/bin/env bash
# WASI reactor (-mexec-model=reactor) exports and WASI Preview 2 Component Model packaging (#1063).
# Builds a C# library with [UnmanagedCallersOnly(EntryPoint = ...)] exports (both from source at -O0/-O2
# and from a compiled IL .dll, plus a hidden export that must stay unexported), verifies core reactor
# exports and GC-stress execution under wasmtime, embeds a WIT world, wraps it into a Preview 2
# component via wasm-tools + wasi_snapshot_preview1.reactor.wasm, validates it, and invokes it.
source "$(dirname "${BASH_SOURCE[0]}")/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
WASMTIME="${WASMTIME:-wasmtime}"
WASM_TOOLS="${WASM_TOOLS:-wasm-tools}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false

if ! command -v "$WASMTIME" >/dev/null 2>&1; then
  echo "SKIP wasm-reactor: wasmtime not on PATH"
  exit 0
fi
if ! command -v "$WASM_TOOLS" >/dev/null 2>&1; then
  echo "SKIP wasm-reactor: wasm-tools not on PATH"
  exit 0
fi

ADAPTER="${WASI_REACTOR_ADAPTER:-}"
if [[ -z "$ADAPTER" ]]; then
  for cand in "$HOME/.local/wasm-20/wasi_snapshot_preview1.reactor.wasm" "$HOME/.local/wasm-18/wasi_snapshot_preview1.reactor.wasm" /opt/wasi-sdk/wasi_snapshot_preview1.reactor.wasm; do
    if [[ -f "$cand" ]]; then ADAPTER="$cand"; break; fi
  done
fi
if [[ -z "$ADAPTER" || ! -f "$ADAPTER" ]]; then
  echo "SKIP wasm-reactor: WASI_REACTOR_ADAPTER not set or missing"
  exit 0
fi

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -m:1 -v quiet -nologo >/dev/null \
  || { echo "FAIL wasm-reactor: compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
pass=0
fail=0

ok() { echo "PASS $1"; pass=$((pass + 1)); }
bad() { echo "FAIL $1: $2"; fail=$((fail + 1)); }

cat > "$WORK/Reactor.cs" << 'EOF'
using System;
using System.Runtime.InteropServices;

public static class ReactorExports
{
    private static int s_seq = 10;

    [UnmanagedCallersOnly(EntryPoint = "add")]
    public static int Add(int a, int b) => a + b;

    [UnmanagedCallersOnly(EntryPoint = "next_seq")]
    public static int NextSeq() => ++s_seq;

    [UnmanagedCallersOnly(EntryPoint = "alloc_sum")]
    public static int AllocSum(int n)
    {
        int total = 0;
        for (int i = 1; i <= n; i++)
        {
            string s = i.ToString();
            int[] arr = new int[s.Length];
            for (int j = 0; j < arr.Length; j++) arr[j] = s[j] - '0';
            for (int j = 0; j < arr.Length; j++) total += arr[j];
        }
        return total;
    }

    [UnmanagedCallersOnly(EntryPoint = "example:calc/ops@0.1.0#add")]
    public static int WitAdd(int a, int b) => a + b;
}
EOF

mkdir -p "$WORK/hidden-lib"
cat > "$WORK/hidden-lib/HiddenLib.csproj" << 'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>HiddenLib</AssemblyName>
  </PropertyGroup>
</Project>
EOF

cat > "$WORK/hidden-lib/HiddenLib.cs" << 'EOF'
using System.Runtime.InteropServices;
public static class HiddenExports
{
    [UnmanagedCallersOnly(EntryPoint = "secret_hidden_export")]
    public static int Secret() => 99;
}
EOF

cat > "$WORK/calc.wit" << 'EOF'
package example:calc@0.1.0;

interface ops {
  add: func(a: s32, b: s32) -> s32;
}

world calc {
  export ops;
}
EOF

"$DOTNET" build "$WORK/hidden-lib/HiddenLib.csproj" -c Release -m:1 -v quiet -nologo >/dev/null \
  || { echo "FAIL wasm-reactor: building HiddenLib failed"; exit 1; }
HIDDEN_DLL="$WORK/hidden-lib/bin/Release/net11.0/HiddenLib.dll"

# Also compile Reactor.cs into an IL assembly for the IL-frontend reactor check.
cat > "$WORK/ReactorLib.csproj" << 'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>ReactorLib</AssemblyName>
  </PropertyGroup>
</Project>
EOF
mkdir -p "$WORK/reactor-il"
cp "$WORK/Reactor.cs" "$WORK/ReactorLib.csproj" "$WORK/reactor-il/"
"$DOTNET" build "$WORK/reactor-il/ReactorLib.csproj" -c Release -m:1 -v quiet -nologo >/dev/null \
  || { echo "FAIL wasm-reactor: building ReactorLib.dll failed"; exit 1; }
REACTOR_DLL="$WORK/reactor-il/bin/Release/net11.0/ReactorLib.dll"

check_reactor() {
  local label="$1" wasm="$2"
  if [[ ! -f "$wasm" ]]; then bad "$label" "missing $wasm"; return; fi

  if ! "$WASM_TOOLS" validate --features all "$wasm" >"$WORK/log" 2>&1; then
    bad "$label validate" "$(cat "$WORK/log")"; return
  fi

  local exports
  exports="$("$WASM_TOOLS" print "$wasm" | grep '(export ' || true)"
  for sym in '"_initialize"' '"memory"' '"add"' '"next_seq"' '"alloc_sum"' '"example:calc/ops@0.1.0#add"'; do
    if ! grep -q "$sym" <<< "$exports"; then
      bad "$label export $sym" "not found in exports: $exports"; return
    fi
  done
  if grep -q '"secret_hidden_export"' <<< "$exports"; then
    bad "$label hidden export" "secret_hidden_export leaked into exports"; return
  fi

  local got
  got="$("$WASMTIME" run --invoke add "$wasm" 19 23 2>"$WORK/err" | tr -d '\r\n')"
  [[ "$got" == "42" ]] && ok "$label add(19,23)" || bad "$label add(19,23)" "got '$got' err='$(cat "$WORK/err")'"

  got="$("$WASMTIME" run --invoke next_seq "$wasm" 2>"$WORK/err" | tr -d '\r\n')"
  [[ "$got" == "11" ]] && ok "$label next_seq()" || bad "$label next_seq()" "got '$got' err='$(cat "$WORK/err")'"

  got="$(CSRT_GC_STRESS=1 "$WASMTIME" run -S inherit-env=y --invoke alloc_sum "$wasm" 30 2>"$WORK/err" | tr -d '\r\n')"
  # Digit sum of 1..30: 1..9 (45) + 10..19 (10+45=55) + 20..29 (20+45=65) + 30 (3) = 168
  [[ "$got" == "168" ]] && ok "$label alloc_sum(30) [GC stress]" || bad "$label alloc_sum(30) [GC stress]" "got '$got' err='$(cat "$WORK/err")'"
}

for opt in -O2 -O0; do
  wasm="$WORK/reactor${opt}.wasm"
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/Reactor.cs" -r "$HIDDEN_DLL" \
      --target wasm32-wasip1 --nativelib --generateunmanagedentrypoints:HiddenLib,HIDDEN \
      "$opt" -o "$wasm" >"$WORK/log" 2>&1; then
    check_reactor "source ($opt)" "$wasm"
  else
    bad "compile source ($opt)" "$(cat "$WORK/log")"
  fi
done

wasm_il="$WORK/reactor-il.wasm"
if "$DOTNET" "$CSHARPC_DLL" "$REACTOR_DLL" -r "$HIDDEN_DLL" \
    --target wasm32-wasip1 --nativelib --generateunmanagedentrypoints:HiddenLib,HIDDEN \
    --exportsfile:"$WORK/reactor-il.exports" --export-unmanaged-entrypoints \
    -O2 -o "$wasm_il" >"$WORK/log" 2>&1; then
  check_reactor "IL (-O2)" "$wasm_il"
  if grep -Fxq 'example:calc/ops@0.1.0#add' "$WORK/reactor-il.exports"; then
    ok "IL (-O2) --exportsfile WIT symbol"
  else
    bad "IL (-O2) --exportsfile WIT symbol" "missing example:calc/ops@0.1.0#add in $(cat "$WORK/reactor-il.exports")"
  fi
  if ! grep -Fxq 'secret_hidden_export' "$WORK/reactor-il.exports"; then
    ok "IL (-O2) --exportsfile excludes hidden"
  else
    bad "IL (-O2) --exportsfile excludes hidden" "secret_hidden_export leaked into exports file"
  fi
else
  bad "compile IL (-O2)" "$(cat "$WORK/log")"
fi

# Package the -O2 reactor into a WASI Preview 2 component and run it under wasmtime.
if [[ -f "$WORK/reactor-O2.wasm" ]]; then
  if "$WASM_TOOLS" component embed "$WORK/calc.wit" "$WORK/reactor-O2.wasm" -o "$WORK/embedded.wasm" >"$WORK/log" 2>&1 \
     && "$WASM_TOOLS" component new "$WORK/embedded.wasm" --adapt "wasi_snapshot_preview1=$ADAPTER" -o "$WORK/component.wasm" >>"$WORK/log" 2>&1 \
     && "$WASM_TOOLS" validate --features all "$WORK/component.wasm" >>"$WORK/log" 2>&1; then
    ok "component embed/new/validate (Preview 2)"
    comp_out="$("$WASMTIME" run --invoke 'add(19, 23)' "$WORK/component.wasm" 2>"$WORK/err" | tr -d '\r\n')"
    if [[ "$comp_out" == "42" ]]; then
      ok "component invoke add(19, 23)"
    else
      bad "component invoke add(19, 23)" "got '$comp_out' err='$(cat "$WORK/err")'"
    fi
  else
    bad "component packaging" "$(cat "$WORK/log")"
  fi
fi

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
