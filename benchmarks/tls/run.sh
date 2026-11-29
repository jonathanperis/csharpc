#!/usr/bin/env bash
# TLS handshake and RSA-2048 timings: csharpc (-O2) vs NativeAOT (and the .NET JIT for reference) on this machine, for
# the programs in benchmarks/tls (#143, #144; docs/adr/0022-tls.md). Each program measures its own operations with
# Stopwatch and prints "bench <metric> <microseconds>" lines, so process start-up and certificate set-up are not in the
# numbers; the best of $RUNS (default 5) runs is kept. Prints a Markdown table .
# Runs on Linux, macOS (GNU coreutils on PATH, as CI's setup-toolchain provides) and Windows (Git Bash).
#
#   benchmarks/tls/run.sh               every program
#   benchmarks/tls/run.sh rsa           only programs whose name contains "rsa"
# Environment: RUNS=5, NO_AOT=1 (skip NativeAOT), NO_JIT=1 (skip the JIT), DOTNET=path/to/dotnet.
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HERE="$ROOT/benchmarks/tls"
DOTNET="${DOTNET:-dotnet}"
RUNS="${RUNS:-5}"
FILTER="${1:-}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
EXE=""; case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) EXE=".exe" ;; esac

"$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed" >&2; exit 1; }
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" -c Release)
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

size_kb() { [[ -f "$1" ]] && echo "$(( $(wc -c < "$1") / 1024 ))" || echo "-"; }

# best <name> <engine> <cmd...>: runs the command RUNS times; writes "<metric> <best>" lines to $WORK/<name>.<engine>.best and
# the last run's "info" line to $WORK/<name>.<engine>.info. A failed run leaves FAIL in the .best file.
best() {
  local name="$1" engine="$2"; shift 2
  local out="$WORK/$name.$engine"
  : > "$out.all"
  for ((i = 0; i < RUNS; i++)); do
    if ! "$@" > "$out.run" 2> "$out.err"; then echo "FAIL" > "$out.best"; sed 's/^/   /' "$out.err" | head -5 >&2; return; fi
    grep '^bench ' "$out.run" >> "$out.all"
    grep '^info ' "$out.run" | head -1 | cut -d' ' -f2- > "$out.info"
  done
  awk '{ if (!($2 in b) || $3 < b[$2]) b[$2] = $3; if (!($2 in o)) { o[$2] = n++ } }
       END { for (m in o) k[o[m]] = m; for (i = 0; i < n; i++) print k[i], b[k[i]] }' "$out.all" > "$out.best"
}

value() { awk -v m="$2" '$1 == m { print $2 }' "$WORK/$1.best" 2>/dev/null; }

rows=(); sizes=()
for src in "$HERE"/*.cs; do
  name="$(basename "$src" .cs)"
  [[ -n "$FILTER" && "$name" != *"$FILTER"* ]] && continue
  echo "== $name" >&2
  mkdir -p "$WORK/$name-src" && cp "$src" "$WORK/$name-src/"

  t0=$(date +%s)
  if "${CSHARPC[@]}" -O2 "$src" -o "$WORK/$name-csharpc$EXE" > "$WORK/$name.csharpc.log" 2>&1; then
    ctime=$(( $(date +%s) - t0 ))
    best "$name" csharpc "$WORK/$name-csharpc$EXE"
  else
    ctime="-"; echo "FAIL" > "$WORK/$name.csharpc.best"; sed 's/^/   /' "$WORK/$name.csharpc.log" | head -10 >&2
  fi

  if [[ "${NO_AOT:-0}" == 1 ]]; then
    echo "skipped" > "$WORK/$name.aot.best"
  elif t0=$(date +%s); (cd "$WORK/$name-src" && "$DOTNET" publish "$name.cs" -c Release -p:PublishAot=true -p:WarningLevel=0 -o "$WORK/$name-aot") > "$WORK/$name.aot.log" 2>&1; then
    atime=$(( $(date +%s) - t0 ))
    best "$name" aot "$WORK/$name-aot/$name$EXE"
  else
    atime="-"; echo "FAIL" > "$WORK/$name.aot.best"; tail -10 "$WORK/$name.aot.log" | sed 's/^/   /' >&2
  fi

  if [[ "${NO_JIT:-0}" == 1 ]]; then
    echo "skipped" > "$WORK/$name.jit.best"
  elif (cd "$WORK/$name-src" && "$DOTNET" publish "$name.cs" -c Release -p:PublishAot=false -p:WarningLevel=0 -o "$WORK/$name-jit") > "$WORK/$name.jit.log" 2>&1; then
    best "$name" jit "$DOTNET" "$WORK/$name-jit/$name.dll"
  else
    echo "FAIL" > "$WORK/$name.jit.best"
  fi

  metrics=$(awk '{ print $1 }' "$WORK/$name.csharpc.best" "$WORK/$name.aot.best" | grep -v -x -E 'FAIL|skipped' | awk '!seen[$0]++')
  [[ -z "$metrics" ]] && rows+=("| $name | - | $(head -1 "$WORK/$name.csharpc.best") | $(head -1 "$WORK/$name.aot.best") | - | $(head -1 "$WORK/$name.jit.best") |")
  for m in $metrics; do
    c=$(value "$name.csharpc" "$m"); a=$(value "$name.aot" "$m"); j=$(value "$name.jit" "$m")
    ratio="-"; [[ -n "$c" && -n "$a" ]] && ratio=$(awk -v c="$c" -v a="$a" 'BEGIN { if (a > 0) printf "%.2fx", c / a }')
    rows+=("| $name | $m | ${c:-FAIL} | ${a:-$(head -1 "$WORK/$name.aot.best")} | $ratio | ${j:-$(head -1 "$WORK/$name.jit.best")} |")
  done
  ci="$(cat "$WORK/$name.csharpc.info" 2>/dev/null)"; ai="$(cat "$WORK/$name.aot.info" 2>/dev/null)"
  sizes+=("| $name | $(size_kb "$WORK/$name-csharpc$EXE") | $(size_kb "$WORK/$name-aot/$name$EXE") | $ctime | ${atime:--} | ${ci:--} | ${ai:--} |")
done

{
  echo "Mean microseconds per operation, best of $RUNS runs (lower is better); ratio = csharpc / NativeAOT."
  echo
  echo "| program | operation | csharpc -O2 (us) | NativeAOT (us) | ratio | .NET JIT (us) |"
  echo "|---|---|---:|---:|---:|---:|"
  printf '%s\n' "${rows[@]}"
  echo
  echo "| program | csharpc size (KiB) | NativeAOT size (KiB) | csharpc compile (s) | NativeAOT publish (s) | csharpc negotiated / provider | NativeAOT negotiated / provider |"
  echo "|---|---:|---:|---:|---:|---|---|"
  printf '%s\n' "${sizes[@]}"
}
