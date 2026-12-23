#!/usr/bin/env bash
# Reproducible WASI WebAssembly benchmark harness (#1063):
# Compares csharpc (--target wasm32-wasip1 -O2) against NativeAOT-LLVM (wasi-wasm) under wasmtime
# on stripped .wasm size, compile time, cold start, and runtime across deterministic workloads.
#
# Usage:
#   benchmarks/wasm/run.sh [--runs N] [--nativeaot-llvm] [--nativeaot-llvm-dir DIR]
#
# When --nativeaot-llvm is passed (or auto-probed), the harness tries to restore/publish using the
# dotnet-experimental NativeAOT-LLVM feed; if no compatible package resolves for the installed SDK,
# it records the exact restore error and reports csharpc numbers honestly without fabricating data.
source "$(dirname "${BASH_SOURCE[0]}")/../../tests/require-bash.sh"
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
WASMTIME="${WASMTIME:-wasmtime}"
RUNS=3
TRY_LLVM_AOT=0
LLVM_AOT_DIR=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --runs) RUNS="$2"; shift 2 ;;
    --nativeaot-llvm) TRY_LLVM_AOT=1; shift ;;
    --nativeaot-llvm-dir) LLVM_AOT_DIR="$2"; TRY_LLVM_AOT=1; shift 2 ;;
    *) echo "usage: $0 [--runs N] [--nativeaot-llvm] [--nativeaot-llvm-dir DIR]" >&2; exit 2 ;;
  esac
done

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -m:1 -v quiet -nologo >/dev/null
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

now_ms() { python3 -c 'import time; print(f"{time.monotonic()*1000:.2f}")'; }
median_ms() {
  python3 - "$1" << 'PY'
import statistics, sys
vals = [float(x) for x in sys.argv[1].split()]
print(f"{statistics.median(vals):.1f}")
PY
}

# Workloads: name|source_path|expected_path (optional)
WORKLOADS=(
  "hello|$ROOT/tests/size/hello.cs|"
  "fib|$ROOT/benchmarks/programs/fib.cs|$ROOT/benchmarks/programs/fib.expected"
  "nbody|$ROOT/benchmarks/programs/nbody.cs|$ROOT/benchmarks/programs/nbody.expected"
  "binarytrees|$ROOT/benchmarks/programs/binarytrees.cs|$ROOT/benchmarks/programs/binarytrees.expected"
  "sieve|$ROOT/benchmarks/programs/sieve.cs|$ROOT/benchmarks/programs/sieve.expected"
)

LLVM_AOT_STATUS="not requested"
LLVM_AOT_AVAILABLE=0
if [[ $TRY_LLVM_AOT -eq 1 ]]; then
  mkdir -p "$WORK/probe"
  cat > "$WORK/probe/NuGet.Config" << 'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="dotnet-experimental" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-experimental/nuget/v3/index.json" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
  cat > "$WORK/probe/Probe.csproj" << 'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <RuntimeIdentifier>wasi-wasm</RuntimeIdentifier>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.DotNet.ILCompiler.LLVM" Version="*-*" />
  </ItemGroup>
</Project>
EOF
  printf 'System.Console.WriteLine("ok");\n' > "$WORK/probe/Program.cs"
  if [[ -n "$LLVM_AOT_DIR" && -d "$LLVM_AOT_DIR" ]]; then
    LLVM_AOT_STATUS="custom dir: $LLVM_AOT_DIR"
    LLVM_AOT_AVAILABLE=1
  elif "$DOTNET" restore "$WORK/probe/Probe.csproj" --configfile "$WORK/probe/NuGet.Config" >"$WORK/probe.log" 2>&1; then
    LLVM_AOT_STATUS="available via dotnet-experimental"
    LLVM_AOT_AVAILABLE=1
  else
    LLVM_AOT_STATUS="unavailable for net11.0: $({ grep -E 'error ' "$WORK/probe.log" || tail -n 2 "$WORK/probe.log"; } | head -n 2 | tr '\n' ' ' | sed 's/  */ /g')"
  fi
fi

echo "# WASI WebAssembly Benchmark Results"
echo
echo "- Date: $(date -u +%Y-%m-%d)"
echo "- Host: $(uname -srm)"
echo "- Commit: \`$(git -C "$ROOT" rev-parse --short HEAD)\`"
echo "- .NET SDK: \`$("$DOTNET" --version)\`"
echo "- WASI SDK: \`${WASI_SDK_PATH:-/opt/wasi-sdk}\`"
echo "- Wasmtime: \`$("$WASMTIME" --version)\`"
echo "- Runs per workload: $RUNS (median wall-clock ms, cold \`wasmtime run\`)"
echo "- NativeAOT-LLVM (\`wasi-wasm\`): $LLVM_AOT_STATUS"
echo
echo "| workload | csharpc bytes | csharpc build (s) | csharpc run (ms) | NativeAOT-LLVM bytes | NativeAOT-LLVM build (s) | NativeAOT-LLVM run (ms) | parity |"
echo "|---|---:|---:|---:|---:|---:|---:|---|"

for entry in "${WORKLOADS[@]}"; do
  IFS='|' read -r name src exp <<< "$entry"
  out="$WORK/${name}.wasm"
  t0="$(now_ms)"
  "$DOTNET" "$CSHARPC_DLL" "$src" --target wasm32-wasip1 -O2 -o "$out" >"$WORK/${name}.build.log" 2>&1
  t1="$(now_ms)"
  c_build="$(python3 -c "print(f'{($t1-$t0)/1000.0:.2f}')")"
  c_bytes="$(stat -c%s "$out")"

  # Record real .NET oracle when no .expected file is present (e.g. tests/size/hello.cs).
  want="$WORK/${name}.want"
  if [[ -n "$exp" && -f "$exp" ]]; then
    cp "$exp" "$want"
  else
    "$DOTNET" run "$src" -v quiet >"$want" 2>&1
  fi

  samples=""
  for ((i = 1; i <= RUNS; i++)); do
    r0="$(now_ms)"
    "$ROOT/tests/wasm-run.sh" "$out" >"$WORK/${name}.out" 2>"$WORK/${name}.err"
    r1="$(now_ms)"
    diff -u "$want" "$WORK/${name}.out" >/dev/null
    samples="$samples $(python3 -c "print(f'{$r1-$r0:.2f}')")"
  done
  c_run="$(median_ms "$samples")"

  if [[ $LLVM_AOT_AVAILABLE -eq 1 ]]; then
    a_dir="$WORK/aot-${name}"
    mkdir -p "$a_dir"
    cat > "$a_dir/${name}.csproj" << EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <RuntimeIdentifier>wasi-wasm</RuntimeIdentifier>
    <PublishAot>true</PublishAot>
    <SelfContained>true</SelfContained>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.DotNet.ILCompiler.LLVM" Version="*-*" />
  </ItemGroup>
</Project>
EOF
    cp "$src" "$a_dir/Program.cs"
    a0="$(now_ms)"
    if "$DOTNET" publish "$a_dir/${name}.csproj" -c Release --configfile "$WORK/probe/NuGet.Config" -o "$a_dir/pub" >"$a_dir/build.log" 2>&1; then
      a1="$(now_ms)"
      a_wasm="$a_dir/pub/${name}.wasm"
      a_build="$(python3 -c "print(f'{($a1-$a0)/1000.0:.2f}')")"
      a_bytes="$(stat -c%s "$a_wasm")"
      a_samples=""
      for ((i = 1; i <= RUNS; i++)); do
        r0="$(now_ms)"
        "$ROOT/tests/wasm-run.sh" "$a_wasm" >"$a_dir/out" 2>"$a_dir/err"
        r1="$(now_ms)"
        diff -u "$want" "$a_dir/out" >/dev/null
        a_samples="$a_samples $(python3 -c "print(f'{$r1-$r0:.2f}')")"
      done
      a_run="$(median_ms "$a_samples")"
      parity="byte-identical"
    else
      a_bytes="n/a"; a_build="n/a"; a_run="n/a"; parity="csharpc=oracle (LLVM-AOT failed)"
    fi
  else
    a_bytes="n/a"; a_build="n/a"; a_run="n/a"; parity="csharpc=oracle"
  fi
  echo "| $name | $c_bytes | $c_build | $c_run | $a_bytes | $a_build | $a_run | $parity |"
done
