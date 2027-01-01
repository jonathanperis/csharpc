#!/usr/bin/env bash
# Checks the recorded expectations against real .NET on *this* machine.
#
#   tests/check-oracle.sh [-j N] [filter...]
#
# The expectations were recorded with .NET on Linux. On another OS the test scripts compare against
# what .NET prints there, derived from the recording (on Windows: every "\n" becomes "\r\n", because
# Console.WriteLine ends lines with Environment.NewLine). This script runs each sample, conformance
# program and real-world program with `dotnet run`, applies the same derivation, and reports every
# test where real .NET disagrees: those belong in tests/platform-skips.txt (with the reason), or the
# derivation is wrong. Tests already listed there are not run. Like the recordings, .NET runs with
# the invariant culture as its current culture (tests/oracle-hook). A test with a NAME.aot file runs as its PublishAot build:
# NativeAOT is its oracle (tests/platform.sh). Slow (one `dotnet run` per test); meant for CI and for porting
# to a new OS. Exits non-zero if any unlisted test differs.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
JOBS=4
filters=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    -j) shift; JOBS="$1" ;;
    *) filters+=("$1") ;;
  esac
  shift
done
source "$ROOT/tests/platform.sh"

OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT

# One line per test: <name> <dir> <source file> <expected> <exitcode file> <stdin file>
list="$OUT/list"
: > "$list"
add() { # name dir file expected exitcode stdin
  local name="$1"
  if [[ ${#filters[@]} -gt 0 ]]; then
    local f hit=0
    for f in "${filters[@]}"; do [[ "$name" == *"$f"* ]] && hit=1; done
    [[ $hit == 1 ]] || return 0
  fi
  [[ -f "$4" ]] || return 0
  printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$@" >> "$list"
}
for src in "$ROOT"/tests/samples/*.cs; do
  name="$(basename "$src" .cs)"
  [[ -f "$ROOT/tests/samples/$name.diagnostics" ]] && continue
  add "$name" "$ROOT/tests/samples" "$name.cs" "$ROOT/tests/samples/$name.expected" "$ROOT/tests/samples/$name.exitcode" "$ROOT/tests/samples/$name.stdin"
done
while IFS= read -r src; do
  rel="${src#"$ROOT/tests/conformance/"}"; rel="${rel%.cs}"
  add "$rel" "$(dirname "$src")" "$(basename "$src")" "${src%.cs}.expected" "${src%.cs}.exitcode" /nonexistent
done < <(find "$ROOT/tests/conformance" -name '*.cs' | sort)
for dir in "$ROOT"/tests/programs/*/; do
  name="$(basename "$dir")"
  add "$name" "$dir" Program.cs "$dir/expected.txt" "$dir/exitcode" "$dir/input.txt"
done

check_one() {
  IFS=$'\t' read -r name dir file expected exitcode stdin <<< "$1"
  local safe="${name//\//_}"
  check_test "$name" "$dir" "$file" "$expected" "$exitcode" "$stdin" > "$OUT/$safe.report.tmp" 2>&1
  mv "$OUT/$safe.report.tmp" "$OUT/$safe.report"
}
check_test() {
  local name="$1" dir="$2" file="$3" expected="$4" exitcode="$5" stdin="$6"
  local safe="${name//\//_}"
  local reason; reason="$(platform_skip "$name")"
  [[ -n "$reason" ]] && { echo "LISTED $name ($reason)"; return; }
  local in=/dev/null; [[ -f "$stdin" ]] && in="$stdin"
  local want_code=0; [[ -f "$exitcode" ]] && want_code="$(platform_exit_code "$(cat "$exitcode")")"
  # A NAME.env test runs under its environment instead of the culture hook (tests/platform.sh).
  local test_env hook="$ORACLE_HOOK"
  read -ra test_env <<< "$(platform_env "$dir" "${file%.cs}")"
  [[ ${#test_env[@]} -gt 0 ]] && hook=""
  local code
  if platform_is_aot "$dir" "${file%.cs}"; then
    # NativeAOT is this test's oracle (NAME.aot): its PublishAot build on this OS.
    code="$(platform_aot_run "$dir" "${file%.cs}" "$in" "$OUT/$safe.raw" "${test_env[@]}")"
  else
    (cd "$dir" && env "${test_env[@]}" DOTNET_STARTUP_HOOKS="$hook" "$DOTNET" run "$file" -p:WarningLevel=0 -p:AllowUnsafeBlocks=true -p:StartupHookSupport=true 2>/dev/null < "$in") > "$OUT/$safe.raw"
    code=$?
  fi
  grep -U -a -v -E '^[^ ]+\([0-9]+,[0-9]+\): warning ' < "$OUT/$safe.raw" > "$OUT/$safe.out"
  platform_expected < "$expected" > "$OUT/$safe.want"
  if cmp -s "$OUT/$safe.want" "$OUT/$safe.out" && [[ "$code" == "$want_code" ]]; then
    echo "SAME $name"
  else
    echo "DIFF $name (exit $code, derived $want_code)"
    diff -a <(cat -A "$OUT/$safe.want") <(cat -A "$OUT/$safe.out") | head -12 | sed 's/^/     /'
  fi
}
platform_oracle_hook || exit 1
export -f check_one check_test platform_expected platform_exit_code platform_skip platform_env platform_is_aot platform_aot_run
export OUT DOTNET HOST_OS TARGET_OS TARGET_ARCH ROOT EXE_SUFFIX
expected_count="$(wc -l < "$list" | tr -d ' ')"
echo "tests: $expected_count"
xargs_rc=0
tr '\n' '\0' < "$list" | xargs -0 -P "$JOBS" -I{} bash -c 'check_one "$1"' _ {} || xargs_rc=$?
missing=0
: > "$OUT/report"
while IFS=$'\t' read -r name _; do
  rf="$OUT/${name//\//_}.report"
  if [[ -s "$rf" ]]; then
    cat "$rf" >> "$OUT/report"
  else
    echo "MISSING $name (worker died or wrote no report)" >> "$OUT/report"
    missing=$((missing + 1))
  fi
done < "$list"
grep -v -E '^(SAME|LISTED)' "$OUT/report" || true
echo
same="$(grep -c '^SAME' "$OUT/report" || true)"
diff_cnt="$(grep -c '^DIFF' "$OUT/report" || true)"
listed="$(grep -c '^LISTED' "$OUT/report" || true)"
echo "$same same, $diff_cnt different, $listed listed in tests/platform-skips.txt, $missing missing"
if (( xargs_rc != 0 )); then
  echo "FAIL check-oracle: xargs exited with code $xargs_rc" >&2
fi
(( xargs_rc == 0 && missing == 0 && diff_cnt == 0 && same + listed == expected_count ))
