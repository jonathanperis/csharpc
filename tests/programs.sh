#!/usr/bin/env bash
# Real-world program suite: larger idiomatic C# programs, differential-tested against .NET.
#
#   tests/programs.sh              build each tests/programs/<name>/Program.cs with csharpc at -O0
#                                  and -O2, run, diff against the recorded .NET output
#   tests/programs.sh --regen      record expected output with real .NET (`dotnet run Program.cs`)
#   tests/programs.sh --bench      also time csharpc -O2 vs .NET JIT (Release) per program
#   tests/programs.sh interp       only programs whose name contains "interp"
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROGRAMS="$ROOT/tests/programs"
DOTNET="${DOTNET:-dotnet}"
REGEN=0; BENCH=0; FILTER=""
# Milliseconds since the epoch: GNU date's %N, or perl where date has none (macOS prints a literal "N").
now_ms() { local t; t=$(date +%s%N); if [[ $t == *N ]]; then perl -MTime::HiRes=time -e 'printf "%d\n", time * 1000'; else echo $((t / 1000000)); fi; }
for arg in "$@"; do
  case "$arg" in
    --regen) REGEN=1 ;;
    --bench) BENCH=1 ;;
    *) FILTER="$arg" ;;
  esac
done

names=()
for dir in "$PROGRAMS"/*/; do
  name="$(basename "$dir")"
  [[ -n "$FILTER" && "$name" != *"$FILTER"* ]] && continue
  [[ -f "$dir/Program.cs" ]] && names+=("$name")
done
source "$ROOT/tests/platform.sh"  # the culture setup (C locale on Linux) applies to recording too

if [[ $REGEN == 1 ]]; then
  for name in "${names[@]}"; do
    dir="$PROGRAMS/$name"
    stdin_file=/dev/null; [[ -f "$dir/input.txt" ]] && stdin_file="$dir/input.txt"
    (cd "$dir" && "$DOTNET" run Program.cs -p:WarningLevel=0 2>/dev/null < "$stdin_file") \
      | grep -Ev '^\S+\([0-9]+,[0-9]+\): warning ' > "$dir/expected.txt"
    code=${PIPESTATUS[0]}
    if [[ $code != 0 ]]; then echo "$code" > "$dir/exitcode"; else rm -f "$dir/exitcode"; fi
    printf 'recorded %-24s exit=%s lines=%s\n' "$name" "$code" "$(wc -l < "$dir/expected.txt")"
  done
  exit 0
fi

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "build failed"; exit 1; }
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")
OUT="$(mktemp -d)"
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$OUT"' EXIT
# The corelib's own diagnostics are skipped in normal compiles (speed); check them once here so a
# broken corelib fails loudly instead of producing wrong code.
if ! CSHARPC_CHECK_CORELIB=1 "${CSHARPC[@]}" "${TARGET_FLAGS[@]}" --emit obj "$ROOT/tests/samples/01_hello.cs" -o "$OUT/corelib-check.o" 2> "$OUT/corelib.err"; then
  echo "corelib check FAILED:"; head -20 "$OUT/corelib.err"; exit 1
fi

JOBS="${CSHARPC_JOBS:-1}"
[[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || { echo "bad CSHARPC_JOBS '$JOBS'" >&2; exit 2; }
(( BENCH == 1 )) && JOBS=1
if (( JOBS > 1 )); then platform_oracle_hook || exit 1; fi

pass=0; fail=0; failed=()
printf '%-24s %-5s %-6s %9s %9s\n' program opt result compile_ms size_kb

run_program_one() { # idx name
  local idx="$1" name="$2" dir="$PROGRAMS/$2" w="$OUT/w$1"
  local stdin_file=/dev/null want_code=0 reason opt exe start ms size code p=0 f=0 fl=""
  mkdir -p "$w"
  [[ -f "$dir/input.txt" ]] && stdin_file="$dir/input.txt"
  [[ -f "$dir/exitcode" ]] && want_code="$(platform_exit_code "$(cat "$dir/exitcode")")"
  reason="$(platform_skip "$name")"
  if [[ -n "$reason" ]] && ! platform_is_live "$reason"; then
    printf '%-24s %-5s %-6s (platform-dependent on %s: %s)\n' "$name" "" SKIP "$TARGET_OS" "$reason"
    printf '0 0\n' > "$OUT/$idx.meta"; : > "$OUT/$idx.failed"
    return
  fi
  if [[ -n "$reason" ]]; then  # recorded live from real .NET on this machine
    want_code="$(platform_live_expected "$dir" Program.cs "$stdin_file" "$w/$name.want")"
  elif [[ ! -f "$dir/expected.txt" ]]; then
    printf '%-24s %-5s %-6s (missing expected.txt)\n' "$name" "" FAIL
    printf '0 1\n' > "$OUT/$idx.meta"; printf '%s[missing expected.txt]\n' "$name" > "$OUT/$idx.failed"
    return
  else
    platform_expected < "$dir/expected.txt" > "$w/$name.want"
  fi
  for opt in -O0 -O2; do
    exe="$w/$name$opt$EXE_SUFFIX"
    start=$(now_ms)
    if ! "${CSHARPC[@]}" "${TARGET_FLAGS[@]}" "$opt" "$dir/Program.cs" "${CULTURE_PIN[@]}" -o "$exe" 2> "$w/$name.compile"; then
      printf '%-24s %-5s %-6s\n' "$name" "$opt" FAIL; sed 's/^/     /' "$w/$name.compile" | head -6
      f=$((f + 1)); fl+="$name[$opt]"$'\n'; continue
    fi
    ms=$(( $(now_ms) - start ))
    size=$(( $(wc -c < "$exe") / 1024 ))
    bash -c 'ulimit -c 0 2>/dev/null; out="$1" err="$2" in="$3"; shift 3; timeout 120 "$@" > "$out" 2> "$err" < "$in"' _ \
      "$w/$name.out" "$w/$name.err" "$stdin_file" "${RUN_PREFIX[@]}" "$exe" 2>/dev/null
    code=$?
    if diff -u "$w/$name.want" "$w/$name.out" > "$w/$name.diff" && [[ $code == "$want_code" ]]; then
      printf '%-24s %-5s %-6s %9s %9s\n' "$name" "$opt" PASS "$ms" "$size"; p=$((p + 1))
    else
      printf '%-24s %-5s %-6s (exit %s, expected %s)\n' "$name" "$opt" FAIL "$code" "$want_code"
      sed 's/^/     /' "$w/$name.diff" | head -12; head -3 "$w/$name.err" | sed 's/^/     /'
      f=$((f + 1)); fl+="$name[$opt]"$'\n'
    fi
  done
  if [[ $BENCH == 1 && -x "$w/$name-O2$EXE_SUFFIX" ]]; then
    TIMEFORMAT=%R
    local t_native t_jit dll
    t_native=$( { time "$w/$name-O2$EXE_SUFFIX" > /dev/null 2>&1 < "$stdin_file"; } 2>&1 | tail -1 )
    (cd "$dir" && "$DOTNET" build Program.cs -c Release -p:WarningLevel=0 -o "$w/jit-$name" > /dev/null 2>&1)
    dll="$w/jit-$name/Program.dll"
    if [[ -f "$dll" ]]; then
      t_jit=$( { time "$DOTNET" "$dll" > /dev/null 2>&1 < "$stdin_file"; } 2>&1 | tail -1 )
      printf '    bench %-20s csharpc=%ss  jit=%ss\n' "$name" "$t_native" "$t_jit"
    fi
  fi
  rm -rf "$w"
  printf '%d %d\n' "$p" "$f" > "$OUT/$idx.meta"
  printf '%s' "$fl" > "$OUT/$idx.failed"
}

n=${#names[@]}
running=0; next=0; prog_wait_err=0; prog_synth_missing=0
flush_prog() {
  local p f item
  while (( next < n )) && [[ -f "$OUT/$next.done" ]]; do
    cat "$OUT/$next.out"
    if read -r p f < "$OUT/$next.meta" && [[ "$p" =~ ^[0-9]+$ && "$f" =~ ^[0-9]+$ ]]; then
      pass=$((pass + p)); fail=$((fail + f))
    else
      echo "FAIL ${names[next]}: missing or malformed worker metadata"
      fail=$((fail + 1)); failed+=("${names[next]}[bad-meta]")
    fi
    if [[ -f "$OUT/$next.failed" ]]; then
      while IFS= read -r item; do [[ -n "$item" ]] && failed+=("$item"); done < "$OUT/$next.failed"
    fi
    next=$((next + 1))
  done
}
mark_missing_prog() { # upper_idx_inclusive — call only when running == 0
  local limit="$1" j
  for ((j = next; j <= limit; j++)); do
    if [[ ! -f "$OUT/$j.done" ]]; then
      echo "FAIL ${names[j]}: worker died before writing result" > "$OUT/$j.out"
      printf '0 1\n' > "$OUT/$j.meta"
      printf '%s[worker-died]\n' "${names[j]}" > "$OUT/$j.failed"
      : > "$OUT/$j.done"
      prog_synth_missing=1
    fi
  done
  flush_prog
}
reap_prog() {
  if (( running > 0 )); then
    local wrc=0
    wait -n 2>/dev/null || wrc=$?
    running=$((running - 1))
    (( wrc != 0 )) && prog_wait_err=1
  fi
  flush_prog
}
for ((i = 0; i < n; i++)); do
  if (( JOBS <= 1 )); then
    run_program_one "$i" "${names[i]}" > "$OUT/$i.out"
    : > "$OUT/$i.done"
    flush_prog
  else
    while (( running >= JOBS )); do reap_prog; done
    (
      run_program_one "$i" "${names[i]}" > "$OUT/$i.out"
      : > "$OUT/$i.done"
    ) &
    running=$((running + 1))
    # First program warms the -O0 cache before the remaining programs compile in parallel.
    if (( i == 0 )); then
      while (( running > 0 )); do reap_prog; done
      mark_missing_prog 0
    fi
    flush_prog
  fi
done
while (( running > 0 )); do reap_prog; done
(( n > 0 )) && mark_missing_prog $((n - 1))
if (( prog_wait_err != 0 && prog_synth_missing == 0 )); then
  echo "FAIL programs: a worker exited abnormally"
  fail=$((fail + 1)); failed+=("worker-pool")
fi

echo
echo "$pass passed, $fail failed${failed:+: ${failed[*]}}"
[[ $fail == 0 ]]
