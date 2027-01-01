#!/usr/bin/env bash
# Differential test runner.
#
#   tests/run.sh              compile every tests/samples/*.cs with csharpc, run it, and compare
#                             stdout + exit code against the recorded .NET results
#   tests/run.sh --regen      (re)record the expected results by running each sample on real .NET
#                             (its PublishAot build when it has a NAME.aot file: NativeAOT is its oracle)
#                             (`dotnet run file.cs`), which is the oracle for C# semantics
#   tests/run.sh --opt -O0    run the suite at a specific optimization level (default -O2)
#   tests/run.sh --all-opts   run the suite at -O0 and -O2
#   tests/run.sh --shard 0/4  deterministic slice of the filtered sample list (CI shards)
#   tests/run.sh --repeat 20  run the selection N times (flake hunting; fails if any pass fails)
#   tests/run.sh --list       print the selected sample names, one per line, and do not build
#   tests/run.sh 06           only samples whose name contains "06" ('06|12_' : either)
#   tests/run.sh --via-il     the program as IL (ADR 0010, "The program as IL"): build each sample with the
#                             SDK (`dotnet build NAME.cs`, the csc build `dotnet run` uses), compile the
#                             resulting NAME.dll with csharpc, and compare against the same recordings.
#                             Samples with a .diagnostics file must be rejected (any explicit diagnostic).
#                             CSHARPC_IL_BUILD=dir keeps the csc builds between runs (rebuilt when the .cs
#                             is newer); CSHARPC_IL_JOBS=N builds N samples at a time (default 2).
#   CSHARPC_JOBS=N tests/run.sh   run up to N samples at once (default 1). Output order, PASS/FAIL/SKIP lines,
#                             timeouts and the exit code are those of a sequential run; samples in
#                             tests/serial-samples.txt run alone. Ignored with --repeat; --regen and
#                             --via-il builds keep their own sequencing.
#
# A sample with a NAME.diagnostics file is one csharpc must reject cleanly (explicit diagnostics, no
# crash): the compiler's stderr, with the samples directory stripped from paths, must equal that file.
#
# Environment: CSHARPC_SKIP_LIST=file (skip the samples named in it, one per line: another job runs them),
#              CSHARPC_NATIVE=path/to/csharpc-native (run the suite with the compiler csharpc built from itself,
#              tools/bootstrap/selfhost.sh, instead of the managed one; no build),
#              CSHARPC_FLAGS="-g" (extra compiler flags, e.g. run the suite with debug info), CSHARPC_OPT=-O0 (same as --opt), CSHARPC_TEST_TIMEOUT=20 (seconds per binary),
#              DOTNET=path/to/dotnet, CSHARPC_TEST_TARGET=wasm32-wasip1 (compile for WebAssembly and run with
#              wasmtime; see tests/platform.sh).
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail
export NuGetAudit=false # NU1903 about Microsoft.DotNet.ILCompiler (file-based apps) would land in recorded stdout

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SAMPLES="$ROOT/tests/samples"
DOTNET="${DOTNET:-dotnet}"
OPTS=("${CSHARPC_OPT:--O2}")
REGEN=0
LIST_ONLY=0
FILTER=""
EXACT=0
SHARD_INDEX=0
SHARD_COUNT=1
REPEAT=1
VIA_IL=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --regen) REGEN=1 ;;
    --list) LIST_ONLY=1 ;;
    --via-il) VIA_IL=1 ;;
    --exact) EXACT=1 ;;
    --opt) shift; OPTS=("$1") ;;
    --all-opts) OPTS=(-O0 -O2) ;;
    --shard)
      shift
      [[ "$1" =~ ^([0-9]+)/([1-9][0-9]*)$ ]] || { echo "bad --shard '$1' (want INDEX/COUNT)" >&2; exit 2; }
      SHARD_INDEX="${BASH_REMATCH[1]}"
      SHARD_COUNT="${BASH_REMATCH[2]}"
      if (( SHARD_INDEX >= SHARD_COUNT )); then
        echo "bad --shard $SHARD_INDEX/$SHARD_COUNT (index must be < count)" >&2
        exit 2
      fi
      ;;
    --repeat)
      shift
      [[ "$1" =~ ^[1-9][0-9]*$ ]] || { echo "bad --repeat '$1'" >&2; exit 2; }
      REPEAT="$1"
      ;;
    -O0|-O1|-O2|-O3) OPTS=("$1") ;;
    *) FILTER="$1" ;;
  esac
  shift
done

source "$ROOT/tests/platform.sh"

# LC_ALL=C so every runner slices the same names the same way. The test runs themselves keep the
# culture pin from platform.sh; this sort is a separate process.
# When sharded (SHARD_COUNT > 1), assign samples by deterministic longest-processing-time (LPT)
# bin-packing using tests/sample-weights.txt (default 180 for tests/heavy-samples.txt, 10 otherwise)
# so slow reflection-JSON and networking samples spread evenly instead of clustering in one shard.
filtered=()
while IFS= read -r src; do
  [[ -z "$src" ]] && continue
  name="${src##*/}"
  name="${name%.cs}"
  if [[ -n "$FILTER" ]]; then
    matched=0
    IFS='|' read -ra alternatives <<< "$FILTER"
    for alternative in "${alternatives[@]}"; do
      if (( EXACT == 1 )); then
        [[ "$name" == "$alternative" ]] && { matched=1; break; }
      else
        [[ "$name" == *"$alternative"* ]] && { matched=1; break; }
      fi
    done
    [[ $matched == 1 ]] || continue
  fi
  filtered+=("$name")
done < <(printf '%s\n' "$SAMPLES"/*.cs | LC_ALL=C sort)

selected=()
if (( SHARD_COUNT == 1 || ${#filtered[@]} == 0 )); then
  selected=("${filtered[@]}")
else
  while IFS= read -r name; do
    [[ -n "$name" ]] && selected+=("$name")
  done < <(
    printf '%s\n' "${filtered[@]}" \
      | awk -v heavy_file="$ROOT/tests/heavy-samples.txt" -v serial_file="$ROOT/tests/serial-samples.txt" -v weight_file="$ROOT/tests/sample-weights.txt" '
          BEGIN {
            while ((getline line < heavy_file) > 0) {
              sub(/#.*/, "", line); gsub(/[[:space:]]/, "", line)
              if (line != "") heavy[line] = 1
            }
            close(heavy_file)
            while ((getline line < serial_file) > 0) {
              sub(/#.*/, "", line); gsub(/[[:space:]]/, "", line)
              if (line != "") serial[line] = 1
            }
            close(serial_file)
            while ((getline line < weight_file) > 0) {
              sub(/#.*/, "", line); sub(/^[[:space:]]+/, "", line); sub(/[[:space:]]+$/, "", line)
              if (line != "" && split(line, f, /[[:space:]]+/) >= 2) weight[f[1]] = f[2] + 0
            }
            close(weight_file)
          }
          {
            tier = ($1 in heavy) ? 0 : (($1 in serial) ? 1 : 2)
            base_w = ($1 in weight) ? weight[$1] : (tier == 0 ? 180 : 10)
            # Serial samples run alone (1x concurrency instead of 3-4x), so weight them 3x for shard wall-time balance (#671).
            w = (tier == 1) ? base_w * 3 : base_w
            printf "%d\t%d\t%s\n", tier, w, $1
          }' \
      | LC_ALL=C sort -t $'\t' -k1,1n -k2,2nr -k3,3 \
      | awk -F '\t' -v n="$SHARD_COUNT" -v want="$SHARD_INDEX" '
          BEGIN { for (i = 0; i < n; i++) load[i] = 0 }
          {
            best = 0
            for (i = 1; i < n; i++) if (load[i] < load[best]) best = i
            load[best] += $2
            if (best == want) print $3
          }' \
      | LC_ALL=C sort
  )
fi

if [[ $LIST_ONLY == 1 ]]; then
  if ((${#selected[@]} > 0)); then printf '%s\n' "${selected[@]}"; fi
  exit 0
fi

# Compiler warnings would otherwise end up in the recorded stdout of `dotnet run`.
strip_warnings() { grep -Ev '^[^ ]+\([0-9]+,[0-9]+\): warning ' || true; }

if [[ $REGEN == 1 && $VIA_IL == 1 ]]; then echo "--regen records from .NET; it can't be combined with --via-il" >&2; exit 2; fi
if [[ $REGEN == 1 ]]; then
  if ((${#selected[@]} == 0)); then exit 0; fi
  for name in "${selected[@]}"; do
    if [[ -f "$SAMPLES/$name.diagnostics" ]]; then
      printf 'skipping  %-32s (has .diagnostics)\n' "$name"
      continue
    fi
    printf 'recording %-32s' "$name"
    # File-based apps (dotnet run app.cs) — the real .NET compiler and runtime.
    # WarningLevel=0 keeps compiler warnings out of stdout; strip_warnings is a safety net.
    stdin_file=/dev/null; [[ -f "$SAMPLES/$name.stdin" ]] && stdin_file="$SAMPLES/$name.stdin"
    read -ra test_env <<< "$(platform_env "$SAMPLES" "$name")"
    if platform_is_aot "$SAMPLES" "$name"; then
      # NativeAOT is this sample's oracle (NAME.aot, tests/platform.sh): its PublishAot build, not `dotnet run`.
      code="$(platform_aot_run "$SAMPLES" "$name" "$stdin_file" "$SAMPLES/$name.raw" "${test_env[@]}")"
      [[ $code == 125 ]] && { rm -f "$SAMPLES/$name.raw"; echo "publish failed"; continue; }
    else
      (cd "$SAMPLES" && env "${test_env[@]}" "$DOTNET" run "$name.cs" -p:WarningLevel=0 -p:NuGetAudit=false 2>/dev/null < "$stdin_file") > "$SAMPLES/$name.raw"
      code=$?
    fi
    strip_warnings < "$SAMPLES/$name.raw" > "$SAMPLES/$name.expected"
    rm -f "$SAMPLES/$name.raw"
    if [[ $code != 0 ]]; then echo "$code" > "$SAMPLES/$name.exitcode"; else rm -f "$SAMPLES/$name.exitcode"; fi
    echo "exit=$code"
  done
  exit 0
fi

if ((${#selected[@]} == 0)); then
  echo "0 passed, 0 failed"
  exit 0
fi

if (( SHARD_COUNT > 1 || REPEAT > 1 )); then
  echo "selection: ${#selected[@]} samples, shard $SHARD_INDEX/$SHARD_COUNT, repeat $REPEAT, opts ${OPTS[*]}"
fi

if [[ -n "${CSHARPC_NATIVE:-}" ]]; then
  # The compiler built by itself (tools/bootstrap/selfhost.sh): the suite is the same, the compiler is not.
  [[ -x "$CSHARPC_NATIVE" ]] || { echo "CSHARPC_NATIVE=$CSHARPC_NATIVE is not an executable"; exit 1; }
  CSHARPC=("$CSHARPC_NATIVE")
else
  [[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
    || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "build failed"; exit 1; }
  CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")
fi

OUT="$(mktemp -d)"
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$OUT"' EXIT
# A temp dir without symlinks in its path: macOS's $TMPDIR (/var/folders/...) is reached through the
# /var -> /private/var link, so getcwd() inside it would not match Path.GetTempPath() (under .NET too).
TMPDIR="$(cd "${TMPDIR:-/tmp}" && pwd -P)/"; export TMPDIR
pass=0; fail=0; failed=()

# --via-il: the samples built by the SDK first (several at a time), then compiled from their IL below.
if [[ $VIA_IL == 1 ]]; then
  [[ ${#CULTURE_PIN[@]} -eq 0 && $TARGET_OS == "$HOST_OS" ]] || { echo "--via-il runs on Linux hosts only (no culture pin, no cross target)" >&2; exit 2; }
  IL_BUILD="${CSHARPC_IL_BUILD:-$OUT/il}"
  mkdir -p "$IL_BUILD"
  build_il() { # name: $IL_BUILD/NAME/NAME.dll (+ runtimeconfig.json), or $IL_BUILD/NAME.failed with csc's errors
    local name="$1" dir="$IL_BUILD/$1"
    [[ -f "$dir/$name.dll" && "$dir/$name.dll" -nt "$SAMPLES/$name.cs" ]] && return 0
    rm -rf "$dir" "$IL_BUILD/$name.failed"
    # Only the bare build: `dotnet run NAME.cs` builds the same way (Debug, the file's #: directives).
    "$DOTNET" build "$SAMPLES/$name.cs" -o "$dir" -p:WarningLevel=0 -v quiet -nologo > "$IL_BUILD/$name.log" 2>&1 \
      && rm -f "$IL_BUILD/$name.log" || mv "$IL_BUILD/$name.log" "$IL_BUILD/$name.failed"
    return 0
  }
  export -f build_il; export IL_BUILD SAMPLES DOTNET
  printf '%s\n' "${selected[@]}" | xargs -P "${CSHARPC_IL_JOBS:-2}" -I{} bash -c 'build_il "$1"' _ {}
fi
# One sample at one optimization level. Prints the PASS / FAIL / SKIP line (and the failure details)
# to stdout and returns 0 (pass), 1 (fail) or 2 (skip); the caller counts. $4 is the directory for the
# sample's scratch files: $OUT when samples run one at a time, a directory of its own when several
# run at once (so no two runs can ever share a file).
sample_label() { # name opt rep
  if (( REPEAT > 1 )); then echo "$1 [$2] #$3"; else echo "$1 [$2]"; fi
}

run_sample() { # name opt rep workdir
  local name="$1" opt="$2" rep="$3" w="$4"
  local src="$SAMPLES/$name.cs" label reason stdin_file got_code want_code expected pin exe
  label="$(sample_label "$name" "$opt" "$rep")"
  if [[ $VIA_IL == 1 ]]; then
    local dll="$IL_BUILD/$name/$name.dll"
    if [[ -f "$IL_BUILD/$name.failed" ]]; then
      echo "FAIL $label (dotnet build failed)"; grep -E "error" "$IL_BUILD/$name.failed" | sed 's/^/     /' | head -5
      return 1
    fi
    src="$dll"
  fi
  if [[ -f "$SAMPLES/$name.diagnostics" && $VIA_IL == 1 ]]; then
    # Rejected programs: from IL, any explicit diagnostic (exit 1) will do; the wording differs from the source path's.
    "${CSHARPC[@]}" "$opt" ${CSHARPC_FLAGS:-} "$src" -o "$w/$name$opt$EXE_SUFFIX" > /dev/null 2> "$w/$name.compile"
    got_code=$?
    if [[ $got_code == 1 ]]; then echo "PASS $label (rejected)"; return 0; fi
    echo "FAIL $label (compiler exit $got_code, expected 1 with a diagnostic)"; sed 's/^/     /' "$w/$name.compile" | head -8
    return 1
  fi
  if [[ -f "$SAMPLES/$name.diagnostics" ]]; then
    "${CSHARPC[@]}" "${TARGET_FLAGS[@]}" "$opt" ${CSHARPC_FLAGS:-} "$src" -o "$w/$name$opt$EXE_SUFFIX" > /dev/null 2> "$w/$name.compile"
    got_code=$?
    platform_compiler_output < "$w/$name.compile" | sed "s|^$SAMPLES/||" > "$w/$name.diag"
    if [[ $got_code == 1 ]] && diff -u "$SAMPLES/$name.diagnostics" "$w/$name.diag" > "$w/$name.diff"; then
      echo "PASS $label (rejected with the expected diagnostics)"; return 0
    fi
    echo "FAIL $label (compiler exit $got_code, expected 1 with the recorded diagnostics)"
    sed 's/^/     /' "$w/$name.diff" | head -"${CSHARPC_DIFF_LINES:-60}"
    return 1
  fi
  expected="$SAMPLES/$name.expected"
  # A sample without a recording would otherwise pass every shard and CI's coverage check unrun.
  [[ -f "$expected" ]] || { echo "FAIL $label (no .expected — record it with --regen)"; return 1; }
  # CSHARPC_SKIP_LIST=file: samples another job runs (one name per line, '#' comments), e.g. the native
  # suite's slow reflection-JSON samples, which tools/bootstrap/native-heavy-samples.txt moves to their own job.
  if [[ -n "${CSHARPC_SKIP_LIST:-}" ]] && grep -Eqx "$name" <(sed 's/#.*//; s/[[:space:]]//g' "$CSHARPC_SKIP_LIST"); then
    echo "SKIP $label (run by another job: $CSHARPC_SKIP_LIST)"; return 2
  fi
  reason="$(platform_skip "$name")"
  [[ -n "$reason" ]] && ! platform_is_live "$reason" && { echo "SKIP $label (platform-dependent on $TARGET_OS: $reason)"; return 2; }
  stdin_file=/dev/null; [[ -f "$SAMPLES/$name.stdin" ]] && stdin_file="$SAMPLES/$name.stdin"
  read -ra test_env <<< "$(platform_env "$SAMPLES" "$name")"
  pin=("${CULTURE_PIN[@]}"); [[ ${#test_env[@]} -gt 0 || $VIA_IL == 1 ]] && pin=()
  if [[ -n "$reason" ]]; then
    # Recorded live from real .NET on this machine (once per run; a sample is in one pass at a time,
    # so a parallel pass never records the same name twice at once).
    # A NAME.aot sample's oracle is NativeAOT here too: its PublishAot build on this machine.
    if [[ ! -f "$OUT/$name.live" ]]; then
      if platform_is_aot "$SAMPLES" "$name"; then
        platform_aot_run "$SAMPLES" "$name" "$stdin_file" "$OUT/$name.live" "${test_env[@]}" > "$OUT/$name.livecode" 2> "$OUT/$name.livelog"
        [[ "$(cat "$OUT/$name.livecode")" != 125 ]] || { echo "FAIL $label (its PublishAot oracle did not build)"; sed 's/^/     /' "$OUT/$name.livelog" | tail -8; rm -f "$OUT/$name.live"; return 1; }
      else
        platform_live_expected "$SAMPLES" "$name.cs" "$stdin_file" "$OUT/$name.live" "${test_env[@]}" > "$OUT/$name.livecode"
      fi
    fi
    cp "$OUT/$name.live" "$w/$name.want"
    want_code="$(cat "$OUT/$name.livecode")"
  else
    platform_expected < "$expected" > "$w/$name.want"
    want_code=0
    [[ -f "$SAMPLES/$name.exitcode" ]] && want_code="$(platform_exit_code "$(cat "$SAMPLES/$name.exitcode")")"
  fi

  exe="$w/$name$opt$EXE_SUFFIX"
  if ! "${CSHARPC[@]}" "${TARGET_FLAGS[@]}" "$opt" ${CSHARPC_FLAGS:-} "$src" "${pin[@]}" -o "$exe" 2> "$w/$name.compile"; then
    echo "FAIL $label (compile error)"; sed 's/^/     /' "$w/$name.compile" | head -8
    return 1
  fi
  # Run in a child bash so the parent shell doesn't print "Aborted (core dumped)" job noise
  # for samples that intentionally die with an unhandled exception (SIGABRT, exit 134).
  env "${test_env[@]}" bash -c 'ulimit -c 0 2>/dev/null; t="$1" out="$2" err="$3" in="$4"; shift 4; timeout "$t" "$@" > "$out" 2> "$err" < "$in"' _ \
    "${CSHARPC_TEST_TIMEOUT:-90}" "$w/$name.stdout" "$w/$name.stderr" "$stdin_file" "${RUN_PREFIX[@]}" "$exe" 2>/dev/null
  got_code=$?
  if diff -u "$w/$name.want" "$w/$name.stdout" > "$w/$name.diff" && [[ "$got_code" == "$want_code" ]]; then
    echo "PASS $label"
    return 0
  fi
  echo "FAIL $label (exit $got_code, expected $want_code)"
  sed 's/^/     /' "$w/$name.diff" | head -"${CSHARPC_DIFF_LINES:-60}"
  # What the program printed to stderr (an unhandled exception, a runtime abort) says why.
  if [[ -s "$w/$name.stderr" ]]; then sed 's/^/     stderr: /' "$w/$name.stderr" | head -10; fi
  return 1
}

record() { # rc label
  case "$1" in
    0) pass=$((pass + 1)) ;;
    1) fail=$((fail + 1)); failed+=("$2") ;;
    2) ;;
    *) fail=$((fail + 1)); failed+=("$2 [bad-rc:$1]") ;;
  esac
}

# CSHARPC_JOBS=N runs up to N samples at once (default 1: one at a time, as always). The output stays
# in sample order, line for line what a sequential run prints. Samples listed in tests/serial-samples.txt
# run alone, and so does the first sample of every pass, which fills the shared runtime/corelib cache
# in ~/.cache/csharpc once instead of N compilations doing it side by side.
JOBS="${CSHARPC_JOBS:-1}"
[[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || { echo "bad CSHARPC_JOBS '$JOBS'" >&2; exit 2; }
# --repeat is for flake hunts, where concurrent neighbours would change what is measured.
(( REPEAT > 1 )) && JOBS=1
SERIAL=" " HEAVY=" "
declare -A SAMPLE_WEIGHT=()
if (( JOBS > 1 )); then
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%%#*}"; line="${line//[[:space:]]/}"
    [[ -n "$line" ]] && SERIAL+="$line "
  done < "$ROOT/tests/serial-samples.txt"
  # Load weights so h_q and o_q launch heaviest-first inside each pass (eliminating single-core tails, #671).
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%%#*}"
    read -r _wname _wval _ <<< "$line" || true
    [[ -n "${_wname:-}" && -n "${_wval:-}" ]] && SAMPLE_WEIGHT["$_wname"]="$_wval"
  done < "$ROOT/tests/sample-weights.txt"
  # At most one of these compiles at a time: three at once run a 16 GB runner out of memory (#590).
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%%#*}"; line="${line//[[:space:]]/}"
    if [[ -n "$line" ]]; then
      HEAVY+="$line "
      [[ -z "${SAMPLE_WEIGHT[$line]:-}" ]] && SAMPLE_WEIGHT["$line"]=180
    fi
  done < "$ROOT/tests/heavy-samples.txt"
  # The oracle hook (macOS and Windows) is built into a shared directory on first use: build it
  # before several samples need it at once.
  platform_oracle_hook || exit 1
fi

sort_queue_by_weight() { # queue array name -> reorder elements heaviest-first (tie-broken by index)
  local -n _q=$1
  (( ${#_q[@]} > 1 )) || return 0
  local _idx _sname _w _sorted=()
  while IFS= read -r _idx; do
    [[ -n "$_idx" ]] && _sorted+=("$_idx")
  done < <(
    for _idx in "${_q[@]}"; do
      _sname="${selected[_idx]}"
      _w="${SAMPLE_WEIGHT[$_sname]:-10}"
      printf '%d\t%d\n' "$_w" "$_idx"
    done | LC_ALL=C sort -t $'\t' -k1,1nr -k2,2n | cut -f2
  )
  _q=("${_sorted[@]}")
}

run_pass() { # opt rep
  local opt="$1" rep="$2" name i n=${#selected[@]} next=0 running=0 res heavy=""
  local merger_dll="$ROOT/tools/batch-merger/bin/Release/net11.0/BatchMerger.dll"
  if [[ "${CSHARPC_BATCH:-0}" == "1" ]] && (( REPEAT == 1 && VIA_IL == 0 && n >= 2 )) && [[ -f "$merger_dll" ]] && command -v python3 >/dev/null 2>&1; then
    local batch_summary="$OUT/batch-summary.$rep.${opt#-}.json"
    local batch_cfg="$OUT/batch-cfg.$rep.${opt#-}.json"
    local bash_bin="${BASH:-bash}"
    if [[ "$HOST_OS" == windows ]] && command -v cygpath >/dev/null 2>&1; then
      bash_bin="$(cygpath -w "$bash_bin")"
      [[ "$bash_bin" != *.exe && -f "${bash_bin}.exe" ]] && bash_bin="${bash_bin}.exe"
    fi
    python3 - "$batch_cfg" "$ROOT" "$opt" "$TARGET_OS" "$TARGET_ARCH" "$HOST_OS" "$EXE_SUFFIX" "$JOBS" "${CSHARPC_TEST_TIMEOUT:-90}" "${CSHARPC_DIFF_LINES:-60}" "${CSHARPC_HEAVY_MEMORY_MB:-8192}" "$DOTNET" "$merger_dll" "$bash_bin" <<'PYCFG' "${#CSHARPC[@]}" "${CSHARPC[@]}" "${#TARGET_FLAGS[@]}" "${TARGET_FLAGS[@]}" "${#CULTURE_PIN[@]}" "${CULTURE_PIN[@]}" "${#RUN_PREFIX[@]}" "${RUN_PREFIX[@]}" "${selected[@]}"
import json, sys
out_path, root, opt, target_os, target_arch, host_os, exe_suffix, jobs, timeout_s, diff_lines, heavy_mb, dotnet, merger_dll, bash_bin = sys.argv[1:15]
idx = 15
def take_list():
    global idx
    cnt = int(sys.argv[idx]); idx += 1
    vals = sys.argv[idx:idx+cnt]; idx += cnt
    return vals
csharpc_cmd = take_list()
target_flags = take_list()
culture_pin = take_list()
run_prefix = take_list()
selected = sys.argv[idx:]
cfg = {
    "root": root, "opt": opt, "target_os": target_os, "target_arch": target_arch, "host_os": host_os,
    "exe_suffix": exe_suffix, "jobs": int(jobs), "timeout_s": int(timeout_s),
    "diff_lines": int(diff_lines), "heavy_memory_mb": int(heavy_mb),
    "dotnet": dotnet, "merger_dll": merger_dll, "bash_bin": bash_bin,
    "csharpc_cmd": csharpc_cmd, "target_flags": target_flags,
    "culture_pin": culture_pin, "run_prefix": run_prefix,
    "selected": selected,
}
with open(out_path, "w", encoding="utf-8") as fh:
    json.dump(cfg, fh)
PYCFG
    local batch_rc=0
    CSHARPC_BATCH_SUMMARY_OUT="$batch_summary" python3 "$ROOT/tools/ci-batch-run.py" < "$batch_cfg" || batch_rc=$?
    if [[ -f "$batch_summary" ]]; then
      local bp bf bs bname bvalid=0
      bp="$(python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(int(d["passed"]))' "$batch_summary" 2>/dev/null)" \
        && bf="$(python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(int(d["failed"]))' "$batch_summary" 2>/dev/null)" \
        && bs="$(python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(int(d.get("skipped", 0)))' "$batch_summary" 2>/dev/null)" \
        && bvalid=1
      if (( bvalid == 1 && bp + bf + bs == n && (batch_rc == 0 || (batch_rc == 1 && bf > 0)) )); then
        pass=$((pass + bp))
        fail=$((fail + bf))
        while IFS= read -r bname; do
          [[ -n "$bname" ]] && failed+=("$bname")
        done < <(python3 -c 'import json,sys; [print(x) for x in json.load(open(sys.argv[1]))["failed_names"]]' "$batch_summary")
        return
      fi
      echo "FAIL batch runner: incomplete or failed run (exit $batch_rc, summary ${bp:-?}+${bf:-?}+${bs:-?} vs $n selected)"
      fail=$((fail + 1))
      failed+=("batch-runner [$opt]")
      return
    fi
  fi
  if (( JOBS <= 1 )); then
    for name in "${selected[@]}"; do
      run_sample "$name" "$opt" "$rep" "$OUT"
      record $? "$(sample_label "$name" "$opt" "$rep")"
    done
    return
  fi
  res="$OUT/pass.$rep.${opt#-}"
  mkdir -p "$res"
  local saw_wait_error=0 synth_missing=0
  local -A pid_of=()
  flush() { # print, in order, the samples that have finished
    while (( next < n )) && [[ -f "$res/$next.rc" ]]; do
      cat "$res/$next.out"
      record "$(<"$res/$next.rc")" "$(sample_label "${selected[next]}" "$opt" "$rep")"
      rm -rf "$res/$next.out" "$res/$next.rc" "$res/w$next"
      next=$((next + 1))
    done
  }
  mark_missing_after_drain() { # idx... — call only when running == 0
    local midx mlabel
    for midx in "$@"; do
      (( midx >= next )) || continue
      [[ -f "$res/$midx.rc" ]] && continue
      mlabel="$(sample_label "${selected[midx]}" "$opt" "$rep")"
      echo "FAIL $mlabel (worker died before writing result)" > "$res/$midx.out"
      echo 1 > "$res/$midx.rc"
      synth_missing=1
    done
    flush
  }
  reap() {
    if (( running > 0 )); then
      local wrc=0
      wait -n 2>/dev/null || wrc=$?
      running=$((running - 1))
      (( wrc != 0 )) && saw_wait_error=1
    fi
    flush
  }
  launch_idx() { # idx is_heavy_concurrent
    local idx="$1" is_heavy="$2" sname="${selected[$1]}"
    mkdir -p "$res/w$idx"
    (
      # A heavy sample compiling alongside other samples sizes its code-generation workers to a share
      # of the machine, not all of it (CSHARPC_MEMORY_MB, Driver/MemoryBudget.cs; #590).
      [[ "$is_heavy" == 1 && -z "${CSHARPC_MEMORY_MB:-}" ]] && export CSHARPC_MEMORY_MB="${CSHARPC_HEAVY_MEMORY_MB:-8192}"
      run_sample "$sname" "$opt" "$rep" "$res/w$idx" > "$res/$idx.out.tmp" 2>&1
      local rc=$?
      rm -rf "$res/w$idx"
      echo "$rc" > "$res/$idx.rc.tmp"
      mv "$res/$idx.out.tmp" "$res/$idx.out"; mv "$res/$idx.rc.tmp" "$res/$idx.rc"
    ) &
    pid_of["$idx"]=$!
    running=$((running + 1))
  }

  # Sample 0 runs alone so the shared runtime/corelib cache in ~/.cache/csharpc is populated once.
  launch_idx 0 0
  while (( running > 0 )); do reap; done
  mark_missing_after_drain 0

  # Partition the remaining samples into heavy (at most one active at a time, started early so
  # ordinary samples overlap with them instead of leaving a tail), ordinary, and serial (run alone
  # after a single pool drain at the end of the pass). macOS runners have only 7 GB RAM / 3 vCPUs,
  # where overlapping a heavy sample with ordinary ones triggers memory pressure and slows both down,
  # so keep heavy samples in the serial drain on macOS.
  local -a h_q=() o_q=() s_q=()
  for ((i = 1; i < n; i++)); do
    name="${selected[i]}"
    if [[ "$SERIAL" == *" $name "* ]] || { [[ $HOST_OS == macos ]] && [[ "$HEAVY" == *" $name "* ]]; }; then
      s_q+=("$i")
    elif [[ "$HEAVY" == *" $name "* ]]; then
      h_q+=("$i")
    else
      o_q+=("$i")
    fi
  done
  sort_queue_by_weight h_q
  sort_queue_by_weight o_q

  local hi=0 oi=0 hn=${#h_q[@]} on=${#o_q[@]}
  while (( hi < hn || oi < on )); do
    # flush() deletes $res/$heavy.rc once next advances past heavy; also release if the worker died.
    if [[ -n "$heavy" ]] && { (( heavy < next )) || [[ -f "$res/$heavy.rc" ]] || (( running == 0 )) || ! kill -0 "${pid_of[$heavy]}" 2>/dev/null; }; then heavy=""; fi
    if (( running < JOBS )) && [[ -z "$heavy" ]] && (( hi < hn )); then
      heavy="${h_q[hi]}"
      launch_idx "$heavy" 1
      hi=$((hi + 1))
    elif (( running < JOBS && oi < on )); then
      launch_idx "${o_q[oi]}" 0
      oi=$((oi + 1))
    else
      reap
    fi
  done
  while (( running > 0 )); do reap; done
  if (( hn > 0 || on > 0 )); then
    mark_missing_after_drain "${h_q[@]}" "${o_q[@]}"
  fi

  for i in "${s_q[@]}"; do
    launch_idx "$i" 0
    while (( running > 0 )); do reap; done
    mark_missing_after_drain "$i"
  done
  flush
  if (( next < n )); then
    local -a rem=()
    for ((i = next; i < n; i++)); do rem+=("$i"); done
    mark_missing_after_drain "${rem[@]}"
  fi
  if (( saw_wait_error != 0 && synth_missing == 0 )); then
    echo "FAIL worker-pool [$opt] (a worker exited abnormally)"
    record 1 "worker-pool [$opt]"
  fi
}

for ((rep = 1; rep <= REPEAT; rep++)); do
  for opt in "${OPTS[@]}"; do
    run_pass "$opt" "$rep"
  done
done
echo
if (( REPEAT > 1 )); then
  echo "$pass passed, $fail failed across $REPEAT repeats${failed:+: ${failed[*]}}"
else
  echo "$pass passed, $fail failed${failed:+: ${failed[*]}}"
fi
[[ $fail == 0 ]]
