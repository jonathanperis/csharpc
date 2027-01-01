#!/usr/bin/env bash
# Compares a `tests/run.sh --via-il` log with the list of samples known to fail through IL
# (tests/il-main-known-failures.txt: one sample name per line, `#` comments, a reason after the name).
# Prints a Markdown summary (pass rate, regressions, samples that now pass) and fails when a sample
# outside the list fails or a listed one passes at every optimization level it ran at.
#
# Usage: tests/il-main-check.sh [--run-exit N] <run.sh log> <known-failures file> [label]
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail
run_exit=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --run-exit)
      shift
      [[ $# -gt 0 && "$1" =~ ^[0-9]+$ ]] || { echo "il-main-check: --run-exit requires a non-negative integer" >&2; exit 2; }
      run_exit="$1"
      shift
      ;;
    --) shift; break ;;
    -*) echo "il-main-check: unknown option '$1'" >&2; exit 2 ;;
    *) break ;;
  esac
done
if [[ $# -lt 2 || ! -f "$1" || ! -f "$2" ]]; then
  echo "usage: tests/il-main-check.sh [--run-exit N] <run.sh log> <known-failures file> [label]" >&2
  exit 2
fi
log="$1" known_file="$2" label="${3:-}"

declare -A known=() failed=() ran=()
while read -r name _; do [[ -n "$name" && "$name" != \#* ]] && known["$name"]=1; done < "$known_file"

pass_count=0 fail_count=0 skip_count=0
summary_seen=0 sum_pass=0 sum_fail=0
sel_expected=""
while IFS= read -r line; do
  line="${line%$'\r'}"
  if [[ "$line" =~ ^(PASS|FAIL|SKIP)\ ([^ ]+)\ \[ ]]; then
    case "${BASH_REMATCH[1]}" in
      SKIP) skip_count=$((skip_count + 1)) ;;
      PASS)
        ran["${BASH_REMATCH[2]}"]=1
        pass_count=$((pass_count + 1))
        ;;
      FAIL)
        ran["${BASH_REMATCH[2]}"]=1
        failed["${BASH_REMATCH[2]}"]=1
        fail_count=$((fail_count + 1))
        ;;
    esac
  elif [[ "$line" =~ ^selection:\ ([0-9]+)\ samples,\ shard\ [0-9]+/[0-9]+,\ repeat\ ([0-9]+),\ opts\ (.*)$ ]]; then
    sel_samples="${BASH_REMATCH[1]}"
    sel_repeat="${BASH_REMATCH[2]}"
    read -ra _sel_opts <<< "${BASH_REMATCH[3]}"
    sel_expected=$((sel_samples * sel_repeat * ${#_sel_opts[@]}))
  elif [[ "$line" =~ ^([0-9]+)\ passed,\ ([0-9]+)\ failed($|\ |:) ]]; then
    summary_seen=1
    sum_pass="${BASH_REMATCH[1]}"
    sum_fail="${BASH_REMATCH[2]}"
  fi
done < "$log"

regressions=() fixed=() errors=()
for name in "${!failed[@]}"; do [[ -n "${known[$name]:-}" ]] || regressions+=("$name"); done
for name in "${!ran[@]}"; do [[ -n "${known[$name]:-}" && -z "${failed[$name]:-}" ]] && fixed+=("$name"); done

total=${#ran[@]} failing=${#failed[@]}
((total == 0)) && errors+=("no samples ran (empty log or crashed runner).")
((summary_seen == 0)) && errors+=("missing run.sh summary line (truncated or crashed runner).")
if ((summary_seen == 1 && (sum_pass != pass_count || sum_fail != fail_count))); then
  errors+=("summary mismatch (summary ${sum_pass} passed, ${sum_fail} failed vs log ${pass_count} PASS, ${fail_count} FAIL lines).")
fi
if [[ -n "$sel_expected" ]] && ((pass_count + fail_count + skip_count != sel_expected)); then
  errors+=("incomplete shard (expected ${sel_expected} sample/opt results, saw $((pass_count + fail_count + skip_count)): ${pass_count} pass, ${fail_count} fail, ${skip_count} skip).")
fi
if [[ -n "$run_exit" ]]; then
  if ((run_exit != 0 && run_exit != 1)); then
    errors+=("runner exited with code ${run_exit} (crash, kill, or error).")
  elif ((summary_seen == 1 && run_exit == 0 && sum_fail != 0)); then
    errors+=("runner exited 0 despite ${sum_fail} failing result(s).")
  elif ((summary_seen == 1 && run_exit == 1 && sum_fail == 0)); then
    errors+=("runner exited 1 despite 0 failing results.")
  fi
fi

echo "### Program as IL ${label:+($label)}"
echo
echo "$((total - failing))/$total samples pass through csc -> IL -> csharpc ($failing failing, $((failing - ${#regressions[@]})) of them known)."
for err in "${errors[@]}"; do
  echo
  echo "**Error**: $err"
done
if ((${#regressions[@]} > 0)); then
  echo
  echo "**Regressions** (failing, not in $(basename "$known_file")):"
  printf -- '- `%s`\n' $(printf '%s\n' "${regressions[@]}" | LC_ALL=C sort)
fi
if ((${#fixed[@]} > 0)); then
  echo
  echo "**Now passing** (remove from $(basename "$known_file")):"
  printf -- '- `%s`\n' $(printf '%s\n' "${fixed[@]}" | LC_ALL=C sort)
fi
((${#errors[@]} == 0 && ${#regressions[@]} == 0 && ${#fixed[@]} == 0))
