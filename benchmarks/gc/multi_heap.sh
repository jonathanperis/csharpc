#!/usr/bin/env bash
# Multi-size steady-state live-heap GC benchmark (100 MiB / 1 GiB / 4 GiB) comparing STW,
# --gc-nursery, --gc-concurrent, and .NET 11 NativeAOT (set NO_AOT=1 to skip NativeAOT).
#
# Usage:
#   benchmarks/gc/multi_heap.sh
#   GC_HEAP_SIZES="100 1024" benchmarks/gc/multi_heap.sh
#   GC_THREADS=1 GC_HEAP_SIZES="100 1024" NO_AOT=1 benchmarks/gc/multi_heap.sh
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SRC="$ROOT/benchmarks/gc/multi_heap_bench.cs"
DOTNET="${DOTNET:-dotnet}"
CSHARPC="${CSHARPC:-$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll}"
SIZES="${GC_HEAP_SIZES:-100 1024 4096}"
THREADS="${GC_THREADS:-4}"
WARMUP="${GC_WARMUP:-1}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

modes=(stw nursery concurrent)
for mode in "${modes[@]}"; do
  flag=""
  [[ $mode == nursery ]] && flag="--gc-nursery"
  [[ $mode == concurrent ]] && flag="--gc-concurrent"
  "$DOTNET" "$CSHARPC" "$SRC" -O2 $flag -o "$WORK/bench-$mode" >/dev/null
done

if [[ "${NO_AOT:-0}" != "1" ]]; then
  mkdir -p "$WORK/aot"
  cp "$SRC" "$WORK/aot/Program.cs"
  cat > "$WORK/aot/bench.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <InvariantGlobalization>true</InvariantGlobalization>
    <OptimizationPreference>Speed</OptimizationPreference>
  </PropertyGroup>
</Project>
EOF
  "$DOTNET" publish "$WORK/aot/bench.csproj" -c Release -o "$WORK/aot/out" -m:1 --disable-build-servers -v quiet -nologo >/dev/null
  cp "$WORK/aot/out/bench" "$WORK/bench-nativeaot"
  modes+=(nativeaot)
fi

run_env() {
  local mb="$1"
  shift
  if [[ -n "${GC_CHURN_MB:-}" ]]; then
    GC_HEAP_MB="$mb" GC_THREADS="$THREADS" GC_CHURN_MB="$GC_CHURN_MB" "$@"
  else
    GC_HEAP_MB="$mb" GC_THREADS="$THREADS" "$@"
  fi
}

run_mode() {
  local mode="$1" mb="$2"
  local out="$WORK/out-$mode-$mb" err="$WORK/err-$mode-$mb" tfile="$WORK/time-$mode-$mb"
  if [[ -x /usr/bin/time ]]; then
    run_env "$mb" /usr/bin/time -v -o "$tfile" "$WORK/bench-$mode" > "$out" 2> "$err"
  else
    : > "$tfile"
    run_env "$mb" "$WORK/bench-$mode" > "$out" 2> "$err"
  fi
  local rss metric frag
  rss="$(awk -F': ' '/Maximum resident set size/ { gsub(/[^0-9]/, "", $2); print $2 }' "$tfile")"
  metric="$(grep '^gc_multi_heap ' "$err" | tail -n 1)"
  frag="$(awk -v rss="${rss:-0}" '
    {
      for (i = 1; i <= NF; i++) {
        if ($i ~ /^live_mib=/) {
          split($i, a, "=");
          if (a[2] + 0 > 0 && rss + 0 > 0) printf "%.2fx", (rss / 1024.0) / a[2];
          else print "n/a";
          exit;
        }
      }
      print "n/a";
    }
  ' <<< "$metric")"
  printf "  %-11s %s rss_kib=%s frag=%s\n" "$mode" "$metric" "${rss:-n/a}" "$frag"
  if [[ "${CSRT_GC_STATS:-0}" == "1" ]]; then
    grep '^csrt gc:' "$err" | sed 's/^/              /' || true
  fi
}

# Warm up Linux page-cache reclaim / THP compaction on the largest heap size once so the first
# measured engine is not penalized by cold allocation ordering.
if [[ "$WARMUP" == "1" ]]; then
  max_mb=0
  for mb in $SIZES; do
    (( mb > max_mb )) && max_mb="$mb"
  done
  if (( max_mb > 0 )); then
    echo "=== warmup GC_HEAP_MB=$max_mb (discarded) ===" >&2
    run_env "$max_mb" "$WORK/bench-stw" >/dev/null 2>/dev/null
  fi
fi

for mb in $SIZES; do
  echo "=== GC_HEAP_MB=$mb GC_THREADS=$THREADS ==="
  ref=""
  for mode in "${modes[@]}"; do
    run_mode "$mode" "$mb"
    if [[ -z "$ref" ]]; then
      ref="$WORK/out-$mode-$mb"
    elif ! cmp -s "$ref" "$WORK/out-$mode-$mb"; then
      echo "CHECKSUM MISMATCH ($mode vs stw, GC_HEAP_MB=$mb):" >&2
      cat "$ref" >&2
      cat "$WORK/out-$mode-$mb" >&2
      exit 1
    fi
  done
done
