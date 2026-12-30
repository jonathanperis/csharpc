#!/usr/bin/env bash
# Executed instructions (valgrind callgrind) of every benchmark compiled by csharpc at -O2.
# Unlike wall-clock times this is deterministic, so CI runs are comparable across machines and
# runs; it doesn't cover the .NET JIT or NativeAOT (a JIT's count is mostly the JIT itself).
#   benchmarks/instructions.sh [filter]     prints a Markdown table
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROGRAMS="$ROOT/benchmarks/programs"
DOTNET="${DOTNET:-dotnet}"
FILTER="${1:-}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
command -v valgrind > /dev/null || { echo "valgrind is required" >&2; exit 1; }
"$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed" >&2; exit 1; }
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
echo "| benchmark | csharpc -O2 instructions |"
echo "|---|---:|"
EXTRA_FLAGS=()
if [[ "$(uname -m)" == "aarch64" ]]; then
  # Valgrind 3.22 on Ubuntu 24.04 arm64 does not decode Armv8.3+ RCPC (ldapr) or SVE/MOPS/CSSC/FLAGM.
  EXTRA_FLAGS=(--features "-sve,-sve2,-rcpc,-rcpc-immo,-mops,-cssc,-flagm")
fi
failed=0
for src in "$PROGRAMS"/*.cs; do
  name="$(basename "$src" .cs)"
  [[ -n "$FILTER" && "$name" != *"$FILTER"* ]] && continue
  input="$src"
  if grep -q '^// csharpc-benchmark: via-il' "$src"; then # compiled from its csc Release build (benchmarks/run.sh)
    mkdir -p "$WORK/$name-ilsrc" && cp "$src" "$WORK/$name-ilsrc/"
    (cd "$WORK/$name-ilsrc" && "$DOTNET" build "$name.cs" -c Release -p:WarningLevel=0 -o "$WORK/$name-il") > "$WORK/$name-il.log" 2>&1 \
      || { echo "| $name | csc build error |"; failed=1; continue; }
    input="$WORK/$name-il/$name.dll"
  fi
  if ! "$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" -c Release -O2 "${EXTRA_FLAGS[@]}" "$input" -o "$WORK/$name" 2> "$WORK/$name.log"; then
    echo "| $name | compile error |"; failed=1; continue
  fi
  stdin="$PROGRAMS/$name.stdin"; [[ -f "$stdin" ]] || stdin=/dev/null
  if ! (cd "$WORK" && valgrind --tool=callgrind --callgrind-out-file=/dev/null "./$name" < "$stdin" >/dev/null 2> "$WORK/$name.vg"); then
    printf '| %s | ERR |\n' "$name"
    cat "$WORK/$name.vg" >&2
    failed=1
    continue
  fi
  count=$(sed -n 's/.*Collected : \([0-9]*\).*/\1/p' "$WORK/$name.vg")
  if [[ -z "$count" ]]; then
    printf '| %s | ERR |\n' "$name"
    cat "$WORK/$name.vg" >&2
    failed=1
    continue
  fi
  printf '| %s | %s |\n' "$name" "$count"
done
exit $failed
