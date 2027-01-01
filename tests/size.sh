#!/usr/bin/env bash
# Binary-size budgets: "smaller than .NET" is part of the standing goal (docs/06-roadmap.md), so a
# size regression fails like a wrong output. Each tests/size/<name>.cs is compiled with csharpc's
# defaults (-O2, stripped) and its size compared with the budget for the platform in its own file,
# tests/size/budgets/<name>.txt (one file per program, so PRs that move different programs' budgets
# never touch the same file; the reasons for a program's numbers are comments in its file). Platforms
# without a budget only print the sizes. Budget files:
#   # <platform> <program> <max bytes, stripped -O2>: measured size + max(4 KiB, 3 %), rounded up to 1 KiB.
#   # File sizes move in whole pages (segments are page-aligned), so the headroom is at least one page.
#   # Lower a budget when a change makes a program smaller; raising one needs a reason in the commit.
# A new size program adds tests/size/<name>.cs and tests/size/budgets/<name>.txt; a line whose program is
# not the file's name, or a budget file without its program, is an error.
# On Linux the same executables must also keep the default hardening and a segment layout valid for every page size of the architecture (tools/checksec.sh --check): the
# cheap way to shrink an ELF file is to drop separate code or the 64 KiB alignment AArch64 needs.
#
#   tests/size.sh            check the budgets
#   tests/size.sh --print    print "<platform> <name> <bytes>" lines (to set budgets: size + max(4 KiB, 3 %))
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/tests/platform.sh"
DOTNET="${DOTNET:-dotnet}"
PRINT=0; [[ "${1:-}" == --print ]] && PRINT=1
PLATFORM="$TARGET_OS-$(uname -m)"
[[ $TARGET_OS == windows && $TARGET_ARCH == arm64 ]] && PLATFORM=windows-arm64
[[ $TARGET_OS == wasi ]] && PLATFORM=wasi-wasm32

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "build failed"; exit 1; }
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")
JOBS="${CSHARPC_JOBS:-1}"
[[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || { echo "bad CSHARPC_JOBS '$JOBS'" >&2; exit 2; }
OUT="$(mktemp -d)"; trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$OUT"' EXIT

failed=0; checked=0; exes=()
BUDGETS="$ROOT/tests/size/budgets"
for f in "$BUDGETS"/*.txt; do
  n="$(basename "$f" .txt)"
  [[ -f "$ROOT/tests/size/$n.cs" ]] || { echo "FAIL tests/size/budgets/$n.txt: no tests/size/$n.cs"; failed=1; }
  bad=$(awk -v n="$n" '!/^#/ && NF && (NF != 3 || $2 != n)' "$f")
  [[ -z "$bad" ]] || { echo "FAIL tests/size/budgets/$n.txt: lines not of the form \"<platform> $n <bytes>\":"; echo "$bad"; failed=1; }
done
[[ $PRINT == 0 ]] && printf '%-14s %10s %10s\n' program bytes budget

srcs=()
while IFS= read -r src; do
  [[ -n "$src" ]] && srcs+=("$src")
done < <(printf '%s\n' "$ROOT"/tests/size/*.cs | LC_ALL=C sort)

run_size_one() { # idx src
  local idx="$1" src="$2" name exe size budget="" rc=0 chk=0
  name="$(basename "$src" .cs)"
  exe="$OUT/$name$EXE_SUFFIX"
  if ! "${CSHARPC[@]}" "${TARGET_FLAGS[@]}" "$src" -o "$exe" > "$OUT/$name.log" 2>&1; then
    echo "FAIL $name: compile error"
    cat "$OUT/$name.log"
    printf '1 0\n' > "$OUT/$idx.meta"
    return
  fi
  echo "$exe" > "$OUT/$idx.exe"
  size=$(wc -c < "$exe" | tr -d ' ')
  if [[ $PRINT == 1 ]]; then
    echo "$PLATFORM $name $size"
    printf '0 0\n' > "$OUT/$idx.meta"
    return
  fi
  [[ -f "$BUDGETS/$name.txt" ]] && budget=$(awk -v p="$PLATFORM" -v n="$name" '$1 == p && $2 == n { print $3 }' "$BUDGETS/$name.txt")
  printf '%-14s %10s %10s' "$name" "$size" "${budget:--}"
  if [[ -n "$budget" ]]; then
    chk=1
    if (( size > budget )); then printf '  OVER by %d bytes' $((size - budget)); rc=1; fi
  fi
  echo
  printf '%d %d\n' "$rc" "$chk" > "$OUT/$idx.meta"
}

n=${#srcs[@]}
running=0; next=0; size_wait_err=0; size_synth_missing=0
flush_size() {
  local rc chk
  while (( next < n )) && [[ -f "$OUT/$next.done" ]]; do
    cat "$OUT/$next.out"
    if read -r rc chk < "$OUT/$next.meta" && [[ "$rc" =~ ^[0-9]+$ && "$chk" =~ ^[0-9]+$ ]]; then
      [[ "$rc" != 0 ]] && failed=1
      checked=$((checked + chk))
    else
      echo "FAIL $(basename "${srcs[next]}" .cs): missing or malformed worker metadata"
      failed=1
    fi
    [[ -f "$OUT/$next.exe" ]] && exes+=("$(<"$OUT/$next.exe")")
    next=$((next + 1))
  done
}
mark_missing_size() { # upper_idx_inclusive — call only when running == 0
  local limit="$1" j name
  for ((j = next; j <= limit; j++)); do
    if [[ ! -f "$OUT/$j.done" ]]; then
      name="$(basename "${srcs[j]}" .cs)"
      echo "FAIL $name: worker died before writing result" > "$OUT/$j.out"
      printf '1 0\n' > "$OUT/$j.meta"
      : > "$OUT/$j.done"
      failed=1
      size_synth_missing=1
    fi
  done
  flush_size
}
reap_size() {
  if (( running > 0 )); then
    local wrc=0
    wait -n 2>/dev/null || wrc=$?
    running=$((running - 1))
    (( wrc != 0 )) && size_wait_err=1
  fi
  flush_size
}
for ((i = 0; i < n; i++)); do
  if (( JOBS <= 1 )); then
    run_size_one "$i" "${srcs[i]}" > "$OUT/$i.out"
    : > "$OUT/$i.done"
    flush_size
  else
    while (( running >= JOBS )); do reap_size; done
    (
      run_size_one "$i" "${srcs[i]}" > "$OUT/$i.out"
      : > "$OUT/$i.done"
    ) &
    running=$((running + 1))
    # First compile warms ~/.cache/csharpc once before the remaining jobs run in parallel.
    if (( i == 0 )); then
      while (( running > 0 )); do reap_size; done
      mark_missing_size 0
    fi
    flush_size
  fi
done
while (( running > 0 )); do reap_size; done
(( n > 0 )) && mark_missing_size $((n - 1))
if (( size_wait_err != 0 && size_synth_missing == 0 )); then
  echo "FAIL size: a worker exited abnormally"
  failed=1
fi

[[ $PRINT == 1 ]] && exit 0
echo "$checked budgets checked on $PLATFORM"
if [[ $TARGET_OS == linux && ${#exes[@]} -gt 0 ]]; then
  "$ROOT/tools/checksec.sh" --check "${exes[@]}" || failed=1
fi
exit $failed
