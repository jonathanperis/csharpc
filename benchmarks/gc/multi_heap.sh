#!/usr/bin/env bash
# Multi-size live-heap GC benchmark (100 MiB / 1 GiB / 4 GiB) comparing STW, --gc-nursery, --gc-concurrent, and optional NativeAOT.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SRC="$ROOT/benchmarks/gc/multi_heap_bench.cs"
CSHARPC="${CSHARPC:-$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll}"
SIZES="${GC_HEAP_SIZES:-100 1024 4096}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

for mode in stw nursery concurrent; do
  flag=""
  [[ $mode == nursery ]] && flag="--gc-nursery"
  [[ $mode == concurrent ]] && flag="--gc-concurrent"
  dotnet "$CSHARPC" "$SRC" -O2 $flag -o "$WORK/bench-$mode" >/dev/null
done

for mb in $SIZES; do
  echo "=== GC_HEAP_MB=$mb ==="
  for mode in stw nursery concurrent; do
    GC_HEAP_MB="$mb" "$WORK/bench-$mode"
  done
done
