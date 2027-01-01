#!/usr/bin/env bash
# Plans csharpc's CI run: a full sharded gate, a targeted (partial) run, or a docs-only skip.
# The six merge-bar check names (test (<platform>)) are produced only by a full or docs-only
# run of .github/workflows/ci.yml. A partial run never reports those names as success.
# See docs/05-testing.md.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# Shard counts. With CSHARPC_JOBS samples at once a shard runs 2-3x faster than the sequential one
# the counts were first measured on (run 40310822368, docs/05-testing.md), so a platform needs only
# as many shards as it takes to finish near its suites job (7-26 min). That keeps the gate's wall
# clock where the suites job puts it and spends fewer runner minutes, which are what queue.
# Measured on run 42269384295 (docs/05-testing.md, "Shard counts"); lowered after sample batching,
# per-OS compiler reuse, and -O2-only PR diffs cut per-shard work dramatically.
shard_count() {
  case "$1" in
    x86-64|windows-x64|windows-arm64) echo 4 ;;
    arm64|wasm32-wasi|macos-arm64) echo 3 ;;
    *) echo "unknown platform: $1" >&2; return 1 ;;
  esac
}

# Samples a shard compiles and runs at once (tests/run.sh, CSHARPC_JOBS). GitHub's hosted runners
# have 4 vCPUs / 16 GB RAM (ubuntu, windows, ubuntu-24.04-arm) and 3 vCPUs / 7 GB RAM on macOS
# (macos-15 arm64). Ordinary samples spend substantial wall time in single-threaded linking and process
# execution, so 4 concurrent jobs keep 4-vCPU runners saturated while tests/run.sh still caps heavy
# reflection-JSON samples to 1 active at a time under CSHARPC_HEAVY_MEMORY_MB (#671).
jobs_for_platform() {
  case "$1" in
    x86-64|arm64|windows-x64|windows-arm64|wasm32-wasi) echo 4 ;;
    macos-arm64) echo 3 ;;
    *) echo 1 ;;
  esac
}

platform_os() {
  case "$1" in
    x86-64|arm64) echo linux ;;
    macos-arm64) echo macos ;;
    windows-x64|windows-arm64) echo windows ;;
    wasm32-wasi) echo wasm ;;
    *) return 1 ;;
  esac
}

platform_runner() {
  case "$1" in
    x86-64|wasm32-wasi) echo ubuntu-24.04 ;;
    arm64) echo ubuntu-24.04-arm ;;
    macos-arm64) echo macos-15 ;;
    windows-x64) echo windows-2025 ;;
    windows-arm64) echo windows-11-arm ;;
    *) return 1 ;;
  esac
}

ALL_PLATFORMS="x86-64 arm64 macos-arm64 windows-x64 windows-arm64 wasm32-wasi"

# On pull requests, every platform runs a reduced differential suite at -O2 only (x86-64: 3 batched
# shards, others: 2 batched shards), batched IL (-O2), and scoped windows_oracle.
# Pushes to main (when not tree-skipped) run -O0 and -O2 (batched) with full windows_oracle;
# nightly runs (schedule) and workflow_dispatch run full unbatched -O0 and -O2 with full windows_oracle.
# Only full runs (never docs-only or tree-skip runs) satisfy release-gate.
# The gate's coverage check expects exactly the opts that ran (reduced_platforms).
REDUCED_PR_PLATFORMS="$ALL_PLATFORMS"

is_reduced_platform() {
  [[ "${CI_EVENT:-}" == pull_request ]] || return 1
  case " $REDUCED_PR_PLATFORMS " in *" $1 "*) return 0 ;; *) return 1 ;; esac
}

reduced_platforms() {
  local p out=""
  for p in $ALL_PLATFORMS; do is_reduced_platform "$p" && out="$out $p"; done
  echo "${out# }"
}

is_docs_path() {
  case "$1" in
    # pages.yml builds and deploys the docs site (docs/): it never runs the compiler.
    docs|docs/*|*.md|LICENSE|LICENSE.txt|COPYING|NOTICE|AUTHORS|.github/workflows/pages.yml) return 0 ;;
    *) return 1 ;;
  esac
}

# Empty input is docs-only: a commit that does not touch a file did not change the compiler.
is_docs_list() {
  local p
  while IFS= read -r p; do
    [[ -z "$p" ]] && continue
    is_docs_path "$p" || return 1
  done
  return 0
}

# Tokens: key=value, plus the bare word "file" (spec lives in ci/targets).
# Sets FILTER PLATFORMS OPT REPEAT SKIP_OTHER HAVE_SPEC NARROWING.
apply_target_token() {
  local token="$1" key value
  if [[ "$token" == "file" ]]; then
    HAVE_SPEC=1
    return 0
  fi
  [[ "$token" == *=* ]] || { echo "bad CI target token '$token' (want key=value)" >&2; return 1; }
  key="${token%%=*}"
  value="${token#*=}"
  HAVE_SPEC=1
  case "$key" in
    filter) FILTER="$value" ;;
    platforms) PLATFORMS="$value" ;;
    opt) OPT="$value" ;;
    repeat) REPEAT="$value" ;;
    skip_other) SKIP_OTHER="$value" ;;
    *) echo "unknown CI target key '$key'" >&2; return 1 ;;
  esac
}

parse_trailer() {
  local msg="$1" line
  while IFS= read -r line; do
    [[ "$line" == "CI-Only:"* ]] || continue
    HAVE_SPEC=1
    local rest="${line#CI-Only:}"
    local token
    # shellcheck disable=SC2086
    for token in $rest; do
      apply_target_token "$token"
    done
  done <<< "$msg"
}

parse_targets_file() {
  local file="$1" line key value
  [[ -f "$file" ]] || return 0
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%%#*}"
    line="${line#"${line%%[![:space:]]*}"}"
    line="${line%"${line##*[![:space:]]}"}"
    [[ -z "$line" ]] && continue
    [[ "$line" == *=* ]] || { echo "bad ci/targets line '$line'" >&2; return 1; }
    key="${line%%=*}"
    value="${line#*=}"
    value="${value#"${value%%[![:space:]]*}"}"
    value="${value%"${value##*[![:space:]]}"}"
    apply_target_token "$key=$value"
  done < "$file"
}

normalize_bool() {
  case "$1" in
    true|True|TRUE|yes|1) echo true ;;
    false|False|FALSE|no|0) echo false ;;
    *) echo "bad boolean '$1'" >&2; return 1 ;;
  esac
}

# A targeted run must narrow the gate. skip_other alone would re-run every platform and still
# not count, which wastes the runners the shard split is trying to save.
validate_target() {
  local p opt_ok=""
  [[ -n "$PLATFORMS" ]] || PLATFORMS=all
  [[ -n "$OPT" ]] || OPT=all
  [[ -n "$REPEAT" ]] || REPEAT=1
  if [[ -z "$SKIP_OTHER" ]]; then
    # A flake hunt should not also run conformance. Full dispatch leaves this unset and is not partial.
    SKIP_OTHER=true
  fi
  SKIP_OTHER="$(normalize_bool "$SKIP_OTHER")"
  case "$OPT" in
    all|-O0|-O2) ;;
    *) echo "bad opt '$OPT' (want all, -O0, or -O2)" >&2; return 1 ;;
  esac
  if [[ "$FILTER" == *$'\n'* || "$FILTER" == *$'\r'* ]]; then
    echo "bad filter (newlines are not allowed)" >&2
    return 1
  fi
  [[ "$REPEAT" =~ ^[1-9][0-9]*$ ]] || { echo "bad repeat '$REPEAT'" >&2; return 1; }
  if (( REPEAT > 50 )); then
    echo "repeat $REPEAT is above the cap of 50" >&2
    return 1
  fi
  if (( REPEAT > 1 )) && [[ -z "$FILTER" ]]; then
    echo "repeat requires a filter (refusing to repeat the whole suite)" >&2
    return 1
  fi
  if [[ "$PLATFORMS" == all ]]; then
    :
  else
    local IFS=','
    local -a parts=()
    read -ra parts <<< "${PLATFORMS// /}"
    [[ ${#parts[@]} -gt 0 ]] || { echo "platforms is empty" >&2; return 1; }
    for p in "${parts[@]}"; do
      [[ -n "$p" ]] || continue
      case " $ALL_PLATFORMS " in
        *" $p "*) ;;
        *) echo "unknown platform '$p'" >&2; return 1 ;;
      esac
    done
    PLATFORMS="$(IFS=,; echo "${parts[*]}")"
  fi
  NARROWING=0
  [[ -n "$FILTER" ]] && NARROWING=1
  [[ "$PLATFORMS" != all ]] && NARROWING=1
  [[ "$OPT" != all ]] && NARROWING=1
  (( REPEAT > 1 )) && NARROWING=1
  if [[ "$SKIP_OTHER" == false && "$NARROWING" == 0 ]]; then
    echo "CI target does not narrow the suite; run the CI workflow for a full gate" >&2
    return 1
  fi
  # skip_other=true with nothing else still runs every differential shard's worth of work
  # under a partial label. Require a real narrowing so "CI-Only:" cannot silently drop the gate.
  if [[ "$NARROWING" == 0 ]]; then
    echo "CI-Only needs a filter, a platform subset, an opt level, or a repeat count" >&2
    return 1
  fi
  return 0
}

selected_platforms() {
  if [[ "$PLATFORMS" == all ]]; then
    echo "$ALL_PLATFORMS"
  else
    echo "${PLATFORMS//,/ }"
  fi
}

platform_bin_artifact() {
  case "$1" in
    x86-64|wasm32-wasi) echo csharpc-bin-linux-x64 ;;
    arm64) echo csharpc-bin-arm64 ;;
    macos-arm64) echo csharpc-bin-macos-arm64 ;;
    windows-x64|windows-arm64) echo "csharpc-bin-$1" ;;
    *) return 1 ;;
  esac
}

# Print matrix rows. Kind is "diff" (one job per platform; partial runs are not sharded, so a
# repeat's log stays in one place) or the full gate's sharded rows.
write_matrix_lines() {
  local mode="$1" p os runner shards shard job artifact bin_art
  if [[ "$mode" == skip ]]; then
    return 0
  fi
  if [[ "$mode" == partial ]]; then
    for p in $(selected_platforms); do
      os="$(platform_os "$p")"
      runner="$(platform_runner "$p")"
      bin_art="$(platform_bin_artifact "$p")"
      job="partial ($p)"
      artifact="partial-$p"
      printf 'diff\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
        "$job" "$p" "$os" "$runner" "0" "1" "$OPT" "$artifact" "$bin_art"
    done
    if [[ "$SKIP_OTHER" == false ]]; then
      for p in $(selected_platforms); do
        os="$(platform_os "$p")"
        runner="$(platform_runner "$p")"
        bin_art="$(platform_bin_artifact "$p")"
        printf 'suites\t%s\t%s\t%s\t%s\t%s\t%s\n' \
          "partial suites ($p)" "$p" "$os" "$runner" "suites-$p" "$bin_art"
      done
    fi
    return 0
  fi
  for p in $ALL_PLATFORMS; do
    os="$(platform_os "$p")"
    runner="$(platform_runner "$p")"
    bin_art="$(platform_bin_artifact "$p")"
    shards="$(shard_count "$p")"
    local opt=all
    # Reduced platforms (all 5 on pull requests) run -O2 only in 2 batched shards.
    if is_reduced_platform "$p"; then opt=-O2; if [[ "$p" == x86-64 ]]; then shards=3; else shards=2; fi; fi
    shard=0
    while (( shard < shards )); do
      job="diff ($p $shard/$shards)"
      artifact="diff-$p-$shard"
      printf 'diff\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
        "$job" "$p" "$os" "$runner" "$shard" "$shards" "$opt" "$artifact" "$bin_art"
      shard=$((shard + 1))
    done
    printf 'suites\t%s\t%s\t%s\t%s\t%s\t%s\n' \
      "suites ($p)" "$p" "$os" "$runner" "suites-$p" "$bin_art"
  done
}

rows_to_json() {
  python3 -c '
import json, sys
sys.stdout.reconfigure(newline="\n")  # Bash compares empty matrices literally, including under Git Bash.
diff, suites = [], []
p_diff, p_suites, c_diff, c_suites = [], [], [], []
two_stage = sys.argv[1] == "true"
cross_defs = {
    "arm64": {"platform": "arm64", "os": "linux", "runner": "ubuntu-24.04-arm", "bin_artifact": "csharpc-bin-arm64"},
    "macos-arm64": {"platform": "macos-arm64", "os": "macos", "runner": "macos-15", "bin_artifact": "csharpc-bin-macos-arm64"},
    "windows-x64": {"platform": "windows-x64", "os": "windows", "runner": "windows-2025", "bin_artifact": "csharpc-bin-windows-x64"},
    "windows-arm64": {"platform": "windows-arm64", "os": "windows", "runner": "windows-11-arm", "bin_artifact": "csharpc-bin-windows-arm64"},
}
seen_platforms = set()
for line in sys.stdin:
    line = line.rstrip("\n")
    if not line:
        continue
    parts = line.split("\t")
    kind = parts[0]
    if kind == "diff":
        _, job, platform, os_, runner, shard, shards, opt, artifact, bin_art = parts
        seen_platforms.add(platform)
        item = {
            "job_name": job,
            "platform": platform,
            "os": os_,
            "runner": runner,
            "shard": shard,
            "shards": shards,
            "opt": opt,
            "artifact": artifact,
            "bin_artifact": bin_art,
        }
        diff.append(item)
        if two_stage:
            (p_diff if platform == "x86-64" else c_diff).append(item)
        else:
            (p_diff if platform in ("x86-64", "wasm32-wasi") else c_diff).append(item)
    elif kind == "suites":
        _, job, platform, os_, runner, artifact, bin_art = parts
        seen_platforms.add(platform)
        item = {
            "job_name": job,
            "platform": platform,
            "os": os_,
            "runner": runner,
            "artifact": artifact,
            "bin_artifact": bin_art,
        }
        suites.append(item)
        if two_stage:
            (p_suites if platform == "x86-64" else c_suites).append(item)
        else:
            (p_suites if platform in ("x86-64", "wasm32-wasi") else c_suites).append(item)
    else:
        raise SystemExit(f"bad matrix row {line!r}")
build_cross = [cross_defs[p] for p in cross_defs if p in seen_platforms]
for group in (diff, suites, p_diff, p_suites, c_diff, c_suites, build_cross):
    print(json.dumps({"include": group}, separators=(",", ":")))
' "${TWO_STAGE:-false}"
}

_CI_PLAN_TMPS=()
_ci_plan_cleanup() {
  if (( ${#_CI_PLAN_TMPS[@]} )); then
    rm -rf "${_CI_PLAN_TMPS[@]}"
  fi
}
trap _ci_plan_cleanup EXIT

parent_gate_green() {
  local sha="$1" tmp rc
  [[ -n "${CI_REPO:-}" ]] || return 1
  tmp="$(mktemp)"
  _CI_PLAN_TMPS+=("$tmp")
  if ! gh api --paginate "/repos/${CI_REPO}/commits/${sha}/check-runs?per_page=100" \
      --jq '.check_runs[] | [.name, (.conclusion // ""), (.completed_at // "")] | @tsv' >"$tmp" 2>/dev/null; then
    rm -f "$tmp"
    return 1
  fi
  python3 - "$tmp" <<'PY'
import sys
want = (
    "test (x86-64)",
    "test (arm64)",
    "test (macos-arm64)",
    "test (windows-x64)",
    "test (windows-arm64)",
    "test (wasm32-wasi)",
)
latest = {}
with open(sys.argv[1], encoding="utf-8") as fh:
    for line in fh:
        parts = line.rstrip("\n").split("\t")
        if len(parts) < 3:
            continue
        name, conclusion, completed = parts[0], parts[1], parts[2]
        prev = latest.get(name)
        if prev is None or completed >= prev[0]:
            latest[name] = (completed, conclusion)
for name in want:
    if name not in latest or latest[name][1] != "success":
        sys.exit(1)
PY
  rc=$?
  rm -f "$tmp"
  return "$rc"
}

# Walk back through commits that did not change code until one has a green full (or docs-skipped)
# gate. A cancelled or failed parent means this tree's code has not passed, so the suite runs.
find_green_ancestor() {
  local ancestor="$1" i parent step
  for ((i = 0; i < 30; i++)); do
    if parent_gate_green "$ancestor"; then
      DOCS_PARENT="$ancestor"
      return 0
    fi
    parent="$(git rev-parse "${ancestor}^" 2>/dev/null)" || return 1
    step="$(git diff --no-renames --name-only "$parent" "$ancestor")" || return 1
    is_docs_list <<< "$step" || return 1
    ancestor="$parent"
  done
  return 1
}

# A push to main whose tree equals the tree of a commit that already has the six green `test (*)`
# checks: the merged PR's head (second parent of a merge commit), a parent, the pushed commit itself
# (fast-forward) or a head GitHub lists for the pushed commit. Sets TREE_TWIN to that commit.
#
# The green checks of a pull request describe its merge with the base at the time, which is the head's
# own tree only when the head already contained that base. So the twin must descend from the commit
# main pointed at before this push: main only moves forward, which makes every base the PR run used
# an ancestor of the twin, and the tree it tested the twin's tree. A PR that was behind main when
# it ran (or a merge that brought in other changes) has a different tree here and runs the suite.
find_green_tree() {
  local sha="$1" before="$2" tree cand cands seen=" "
  [[ -n "$before" && "$before" != 0000000* ]] || return 1
  git cat-file -e "${before}^{commit}" 2>/dev/null || return 1
  tree="$(git rev-parse "${sha}^{tree}" 2>/dev/null)" || return 1
  cands="$sha $(git rev-list --parents -n 1 "$sha" 2>/dev/null | cut -d' ' -f2-)"
  if [[ -n "${CI_REPO:-}" ]]; then
    cands+=" $(gh api "/repos/${CI_REPO}/commits/${sha}/pulls" --jq '.[].head.sha' 2>/dev/null | tr '\n' ' ')"
  fi
  for cand in $cands; do
    [[ "$seen" == *" $cand "* ]] && continue
    seen+="$cand "
    # A squash- or rebase-merged PR head is not in the clone's history; ask the remote for it.
    git cat-file -e "${cand}^{commit}" 2>/dev/null || git fetch -q --no-tags origin "$cand" 2>/dev/null || continue
    [[ "$(git rev-parse "${cand}^{tree}" 2>/dev/null)" == "$tree" ]] || continue
    git merge-base --is-ancestor "$before" "$cand" 2>/dev/null || continue
    parent_gate_green "$cand" || continue
    TREE_TWIN="$cand"
    return 0
  done
  return 1
}

# tests/check-oracle.sh compares real .NET on Windows against recorded expectations; it never runs csharpc.
# On pull requests, scope it to tests touched by the PR (full if oracle scripts/helpers changed, none if no
# expectations or skips changed). Pushes to main, nightly runs and dispatches always run the full check.
windows_oracle_scope() {
  local event="$1" base="$2" sha="$3"
  if [[ "$event" != pull_request || -z "$base" || -z "$sha" ]]; then
    echo "full"; return 0
  fi
  git cat-file -e "${base}^{commit}" 2>/dev/null || { echo "full"; return 0; }
  git cat-file -e "${sha}^{commit}" 2>/dev/null || { echo "full"; return 0; }
  local files line name
  files="$(git diff --no-renames --name-only "$base" "$sha" 2>/dev/null || true)"
  local -a filters=()
  local seen=" "
  add_filter() {
    local f="$1"
    [[ -n "$f" && "$seen" != *" $f "* ]] || return 0
    seen+="$f "
    filters+=("$f")
  }
  while IFS= read -r line; do
    [[ -z "$line" ]] && continue
    case "$line" in
      tests/check-oracle.sh|tests/platform.sh|tests/oracle-hook|tests/oracle-hook/*)
        echo "full"; return 0 ;;
      tests/samples/*)
        name="${line#tests/samples/}"
        name="${name%%.*}"
        add_filter "$name" ;;
      tests/conformance/*/*)
        name="${line#tests/conformance/}"
        name="${name%.*}"
        add_filter "$name" ;;
      tests/programs/*/*)
        name="${line#tests/programs/}"
        name="${name%%/*}"
        add_filter "$name" ;;
      tests/platform-skips.txt)
        local dline
        while IFS= read -r dline; do
          [[ "$dline" == [+-]* && "$dline" != "+++"* && "$dline" != "---"* ]] || continue
          dline="${dline:1}"
          dline="${dline%%#*}"
          read -r _ name _ <<< "$dline" || true
          [[ -n "$name" ]] && add_filter "$name"
        done < <(git diff -U0 "$base" "$sha" -- tests/platform-skips.txt 2>/dev/null || true)
        ;;
    esac
  done <<< "$files"
  if (( ${#filters[@]} == 0 )); then
    echo "none"
  elif (( ${#filters[@]} > 30 )); then
    echo "full"
  else
    printf '%s\n' "${filters[@]}" | LC_ALL=C sort | paste -sd ' ' -
  fi
}

emit_multiline_output() {
  local key="$1" value="$2" delim
  delim="EOF_$(python3 -c 'import secrets; print(secrets.token_hex(16))')"
  while [[ "$value" == *"$delim"* ]]; do
    delim="EOF_$(python3 -c 'import secrets; print(secrets.token_hex(16))')"
  done
  printf '%s<<%s\n%s\n%s\n' "$key" "$delim" "$value" "$delim"
}

emit_outputs() {
  local dest="${GITHUB_OUTPUT:-}"
  local diff_json suites_json p_diff_json p_suites_json c_diff_json c_suites_json build_cross_json
  {
    read -r diff_json
    read -r suites_json
    read -r p_diff_json
    read -r p_suites_json
    read -r c_diff_json
    read -r c_suites_json
    read -r build_cross_json
  } < <(write_matrix_lines "$MODE" | rows_to_json)
  # An empty include is a workflow error, and a skipped job still needs a parseable matrix.
  local unused_diff='{"include":[{"job_name":"unused","platform":"x86-64","os":"linux","runner":"ubuntu-24.04","shard":"0","shards":"1","opt":"all","artifact":"unused-diff","bin_artifact":"csharpc-bin-linux-x64"}]}'
  local unused_suites='{"include":[{"job_name":"unused","platform":"x86-64","os":"linux","runner":"ubuntu-24.04","artifact":"unused-suites","bin_artifact":"csharpc-bin-linux-x64"}]}'
  local unused_build_cross='{"include":[{"platform":"arm64","os":"linux","runner":"ubuntu-24.04-arm","bin_artifact":"csharpc-bin-arm64"}]}'
  local has_primary_diff=true has_primary_suites=true has_cross_diff=true has_cross_suites=true has_build_cross=true
  [[ "$diff_json" == '{"include":[]}' ]] && diff_json="$unused_diff"
  [[ "$suites_json" == '{"include":[]}' ]] && suites_json="$unused_suites"
  [[ "$p_diff_json" == '{"include":[]}' ]] && { p_diff_json="$unused_diff"; has_primary_diff=false; }
  [[ "$p_suites_json" == '{"include":[]}' ]] && { p_suites_json="$unused_suites"; has_primary_suites=false; }
  [[ "$c_diff_json" == '{"include":[]}' ]] && { c_diff_json="$unused_diff"; has_cross_diff=false; }
  [[ "$c_suites_json" == '{"include":[]}' ]] && { c_suites_json="$unused_suites"; has_cross_suites=false; }
  [[ "$build_cross_json" == '{"include":[]}' ]] && { build_cross_json="$unused_build_cross"; has_build_cross=false; }
  local out="$dest"
  [[ -n "$out" ]] || out=/dev/stdout
  {
    echo "mode=$MODE"
    emit_multiline_output "filter" "$FILTER"
    echo "platforms=$PLATFORMS"
    echo "opt=$OPT"
    echo "repeat=$REPEAT"
    echo "skip_other=$SKIP_OTHER"
    echo "run_suites=$RUN_SUITES"
    echo "batch=${BATCH:-false}"
    echo "il_levels=${IL_LEVELS:-}"
    echo "two_stage=${TWO_STAGE:-false}"
    echo "has_primary_diff=$has_primary_diff"
    echo "has_primary_suites=$has_primary_suites"
    echo "has_cross_diff=$has_cross_diff"
    echo "has_cross_suites=$has_cross_suites"
    echo "has_build_cross=$has_build_cross"
    emit_multiline_output "reason" "$REASON"
    echo "parent_sha=${DOCS_PARENT:-}"
    echo "reduced_platforms=$(reduced_platforms)"
    emit_multiline_output "windows_oracle" "${WINDOWS_ORACLE:-full}"
    emit_multiline_output "diff_matrix" "$diff_json"
    emit_multiline_output "suites_matrix" "$suites_json"
    emit_multiline_output "primary_diff_matrix" "$p_diff_json"
    emit_multiline_output "primary_suites_matrix" "$p_suites_json"
    emit_multiline_output "cross_diff_matrix" "$c_diff_json"
    emit_multiline_output "cross_suites_matrix" "$c_suites_json"
    emit_multiline_output "build_cross_matrix" "$build_cross_json"
  } >>"$out"
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    {
      echo "### CI plan: \`$MODE\`"
      echo
      echo "$REASON"
      echo
      echo "- platforms: \`$PLATFORMS\`"
      echo "- filter: \`${FILTER:-<all>}\`"
      echo "- opt: \`$OPT\`"
      echo "- batch: \`${BATCH:-false}\`"
      echo "- two-stage PR gate: \`${TWO_STAGE:-false}\`"
      echo "- il levels: \`${IL_LEVELS:-<default>}\`"
      echo "- repeat: \`$REPEAT\`"
      echo "- skip other suites: \`$SKIP_OTHER\`"
      echo "- windows oracle: \`${WINDOWS_ORACLE:-full}\`"
    } >>"$GITHUB_STEP_SUMMARY"
  fi
}

cmd_emit() {
  MODE=full
  REASON="full gate"
  FILTER=""
  PLATFORMS=all
  OPT=all
  REPEAT=1
  # Empty until a targeted spec sets it. validate_target defaults a partial run to skip_other=true
  # so a flake hunt does not also spend a macOS/Windows runner on conformance.
  SKIP_OTHER=""
  HAVE_SPEC=0
  NARROWING=0
  RUN_SUITES=true
  DOCS_PARENT=""
  WINDOWS_ORACLE="full"
  BATCH=false
  IL_LEVELS=""
  TWO_STAGE=false
  local event="${CI_EVENT:?}"
  local ref="${CI_REF:-}"
  if [[ "$event" == pull_request || "$event" == push ]]; then
    BATCH=true
  fi
  if [[ "$event" == pull_request ]]; then
    IL_LEVELS="-O2"
  fi

  if [[ "$event" == workflow_dispatch ]]; then
    FILTER="${INPUT_FILTER:-}"
    PLATFORMS="${INPUT_PLATFORMS:-all}"
    OPT="${INPUT_OPT:-all}"
    REPEAT="${INPUT_REPEAT:-1}"
    SKIP_OTHER="${INPUT_SKIP_OTHER:-false}"
    HAVE_SPEC=1
    if [[ "${CI_DISPATCH_MUST_NARROW:-}" == 1 ]]; then
      validate_target
      MODE=partial
      REASON="workflow_dispatch targeted run (not the merge gate)"
      [[ "$SKIP_OTHER" == true ]] && RUN_SUITES=false || RUN_SUITES=true
    else
      # The CI workflow's own dispatch is always a full gate. Inputs are ignored there;
      # targeted dispatch lives in ci-targeted.yml.
      MODE=full
      FILTER=""
      PLATFORMS=all
      OPT=all
      REPEAT=1
      SKIP_OTHER=false
      RUN_SUITES=true
      REASON="workflow_dispatch full gate"
    fi
  elif [[ "$event" == push ]] && [[ "$ref" == refs/heads/ci/* ]]; then
    # Skip redundant ci/** push runs when an open PR already runs the pull_request workflow for this SHA.
    if [[ -n "${CI_REPO:-}" && -n "${CI_SHA:-}" && -n "${GH_TOKEN:-}" ]]; then
      local open_prs=""
      open_prs="$(gh api "/repos/${CI_REPO}/commits/${CI_SHA}/pulls" --jq '[.[] | select(.state == "open")] | length' 2>/dev/null || true)"
      if [[ "$open_prs" =~ ^[1-9][0-9]*$ ]]; then
        MODE=skip
        RUN_SUITES=false
        REASON="push on ci/** already covered by ${open_prs} open pull_request(s) for ${CI_SHA}"
        emit_outputs
        return 0
      fi
    fi
    # ci/** only. `[[ == refs/heads/ci/* ]]` matches nested names too (`*` matches `/`).
    # main ignores the trailer and ci/targets so a bad merge cannot drop the gate.
    parse_targets_file "$ROOT/ci/targets"
    parse_trailer "${CI_COMMIT_MSG:-}"
    if [[ "$HAVE_SPEC" == 1 ]]; then
      validate_target
      MODE=partial
      REASON="ci/** targeted run (CI-Only trailer or ci/targets); not the merge gate"
      [[ "$SKIP_OTHER" == true ]] && RUN_SUITES=false || RUN_SUITES=true
    fi
  fi

  if [[ "$MODE" != partial ]]; then
    SKIP_OTHER=false
  fi

  if [[ "$MODE" == full ]]; then
    local files="" anchor="" diff_ok=0
    if [[ "$event" == pull_request && -n "${CI_BASE:-}" && -n "${CI_SHA:-}" ]]; then
      if git cat-file -e "${CI_BASE}^{commit}" 2>/dev/null && git cat-file -e "${CI_SHA}^{commit}" 2>/dev/null; then
        anchor="$CI_BASE"
        if files="$(git diff --no-renames --name-only "$CI_BASE" "$CI_SHA")"; then
          diff_ok=1
        else
          REASON="git diff failed; failing closed to full suite."
        fi
      fi
    elif [[ "$event" == push && -n "${CI_BEFORE:-}" && "$CI_BEFORE" != 0000000* && -n "${CI_SHA:-}" ]]; then
      if git cat-file -e "${CI_BEFORE}^{commit}" 2>/dev/null && git cat-file -e "${CI_SHA}^{commit}" 2>/dev/null; then
        anchor="$CI_BEFORE"
        if files="$(git diff --no-renames --name-only "$CI_BEFORE" "$CI_SHA")"; then
          diff_ok=1
        else
          REASON="git diff failed; failing closed to full suite."
        fi
      fi
    fi
    if (( diff_ok == 1 )) && [[ -n "$anchor" ]] && is_docs_list <<< "$files"; then
      if find_green_ancestor "$anchor"; then
        MODE=docs
        RUN_SUITES=false
        REASON="docs-only change; parent $DOCS_PARENT already has a green test (*) gate. Compiler suite skipped; the six merge-bar checks report success."
      else
        REASON="docs-only paths, but no ancestor has a green test (*) gate (in progress, failed, or cancelled). Running the full suite."
      fi
    fi
    # main only: the pushed tree was already tested (typically the merged PR's head). Pull requests and
    # ci/** pushes always run, so a PR's own run is the evidence this reuses.
    if [[ "$MODE" == full && "$event" == push && "$ref" == refs/heads/main && -n "${CI_SHA:-}" ]]; then
      TREE_TWIN=""
      if find_green_tree "$CI_SHA" "${CI_BEFORE:-}"; then
        MODE=tree
        RUN_SUITES=false
        DOCS_PARENT="$TREE_TWIN"
        REASON="identical tree: commit $TREE_TWIN has the same files as this push and already has a green test (*) gate (on a PR, -O2/batched/scoped windows_oracle) on a tree that contains main's previous tip. Compiler suite skipped; the six merge-bar checks report success, but release-gate does not treat tree mode as a full -O0/-O2 release validation."
      fi
    fi
  fi

  if [[ "$MODE" == full && "$event" == pull_request ]]; then
    TWO_STAGE=true
  fi

  if [[ "$RUN_SUITES" == true ]]; then
    WINDOWS_ORACLE="$(windows_oracle_scope "$event" "${CI_BASE:-}" "${CI_SHA:-}")"
  fi

  emit_outputs
}

cmd_write_manifest() {
  local shard="" opt="" filter=""
  while [[ $# -gt 0 ]]; do
    case "$1" in
      --shard) shift; shard="$1" ;;
      --opt) shift; opt="$1" ;;
      --filter) shift; filter="$1" ;;
      *) echo "unknown arg $1" >&2; return 2 ;;
    esac
    shift
  done
  [[ -n "$shard" && -n "$opt" ]] || { echo "write-manifest needs --shard and --opt" >&2; return 2; }
  local opts=()
  if [[ "$opt" == all ]]; then opts=(-O0 -O2); else opts=("$opt"); fi
  local names name o count=0
  if [[ -n "$filter" ]]; then
    names="$(bash "$ROOT/tests/run.sh" --list --shard "$shard" "$filter")"
  else
    names="$(bash "$ROOT/tests/run.sh" --list --shard "$shard")"
  fi
  [[ -n "$names" ]] || { echo "shard $shard opt $opt filter '${filter}' selected no samples" >&2; return 1; }
  while IFS= read -r name; do
    [[ -z "$name" ]] && continue
    for o in "${opts[@]}"; do
      printf '%s %s\n' "$name" "$o"
      count=$((count + 1))
    done
  done <<< "$names"
  [[ "$count" -gt 0 ]]
}

cmd_run_shard() {
  local opt="${CI_OPT:?}" shard="${CI_SHARD:?}" shards="${CI_SHARDS:?}"
  local repeat="${CI_REPEAT:-1}" filter="${CI_FILTER:-}"
  cmd_write_manifest --shard "$shard/$shards" --opt "$opt" ${filter:+--filter "$filter"} > manifest.txt
  local args=(--shard "$shard/$shards")
  if [[ "$opt" == all ]]; then args+=(--all-opts); else args+=(--opt "$opt"); fi
  if [[ "$repeat" != 1 ]]; then args+=(--repeat "$repeat"); fi
  if [[ -n "$filter" ]]; then args+=("$filter"); fi
  # CSHARPC_JOBS from the workflow (or a local override) wins; a flake-hunting repeat stays sequential
  # inside tests/run.sh whatever this says.
  CSHARPC_JOBS="${CSHARPC_JOBS:-$(jobs_for_platform "${CI_PLATFORM:-}")}" bash "$ROOT/tests/run.sh" "${args[@]}"
}

cmd_coverage() {
  local diff_dir="" suites_file="" samples_dir="" opts="-O0 -O2"
  while [[ $# -gt 0 ]]; do
    case "$1" in
      --opts) shift; opts="$1" ;;
      --diff) shift; diff_dir="$1" ;;
      --suites) shift; suites_file="$1" ;;
      --samples) shift; samples_dir="$1" ;;
      *) echo "unknown arg $1" >&2; return 2 ;;
    esac
    shift
  done
  [[ -n "$diff_dir" && -n "$suites_file" && -n "$samples_dir" ]] || {
    echo "coverage needs --diff, --suites, and --samples" >&2
    return 2
  }
  local fail=0 manifest result name opt
  local tmp expected got
  tmp="$(mktemp -d)"
  _CI_PLAN_TMPS+=("$tmp")
  # Every sample at each expected opt (-O0 and -O2; -O2 alone for a reduced pull-request platform), exactly once across the
  # shard manifests.
  : >"$tmp/expected"
  local o
  while IFS= read -r name; do
    [[ -z "$name" ]] && continue
    for o in $opts; do printf '%s %s\n' "$name" "$o" >>"$tmp/expected"; done
  done < <(printf '%s\n' "$samples_dir"/*.cs | LC_ALL=C sort | xargs -n1 basename | sed 's/\.cs$//')
  LC_ALL=C sort -o "$tmp/expected" "$tmp/expected"

  : >"$tmp/got"
  local found=0
  while IFS= read -r manifest; do
    found=1
    result="$(dirname "$manifest")/result.txt"
    if [[ ! -f "$result" ]]; then
      echo "FAIL $(dirname "$manifest"): no result.txt"
      fail=1
    else
      local status
      status="$(tr -d '\r' <"$result" | tr -d '\n')"
      if [[ "$status" != success ]]; then
        echo "FAIL $(basename "$(dirname "$manifest")"): shard result is ${status:-missing}"
        fail=1
      fi
    fi
    tr -d '\r' <"$manifest" | sed '/^[[:space:]]*$/d; /^#/d' >>"$tmp/got"
  done < <(find "$diff_dir" -name manifest.txt -type f | LC_ALL=C sort)
  if [[ "$found" == 0 ]]; then
    echo "FAIL no shard manifests under $diff_dir"
    fail=1
  fi
  LC_ALL=C sort -o "$tmp/got" "$tmp/got"
  if [[ -s "$tmp/got" ]] && uniq -d "$tmp/got" | grep -q .; then
    echo "FAIL duplicate sample/opt pairs:"
    uniq -d "$tmp/got" | head -20
    fail=1
  fi
  if ! diff -u "$tmp/expected" "$tmp/got" >"$tmp/pairs.diff"; then
    echo "FAIL shard manifests do not cover every sample at $opts exactly once"
    # Show a short summary, not the whole 800-line diff.
    echo "  missing $(( $(grep -c '^-' "$tmp/pairs.diff" || true) - 1 )) lines, extra $(( $(grep -c '^+' "$tmp/pairs.diff" || true) - 1 )) lines (first differences):"
    grep -E '^[+-]' "$tmp/pairs.diff" | grep -vE '^[+-]{3}' | head -30
    fail=1
  else
    echo "coverage: $(wc -l <"$tmp/expected") sample/opt pairs, each exactly once"
  fi
  if [[ ! -f "$suites_file" ]]; then
    echo "FAIL no suites result at $suites_file"
    fail=1
  else
    local suites_status
    suites_status="$(tr -d '\r' <"$suites_file" | tr -d '\n')"
    if [[ "$suites_status" != success ]]; then
      echo "FAIL suites result is ${suites_status:-missing}"
      fail=1
    else
      echo "suites: success"
    fi
  fi
  rm -rf "$tmp"
  [[ "$fail" == 0 ]]
}

cmd_release_gate() {
  local tsv="$1"
  local fail=0
  # Job lines are "name<whitespace>conclusion". Normalize so a space or a tab both work.
  local norm
  norm="$(mktemp)"
  _CI_PLAN_TMPS+=("$norm")
  sed -E 's/[[:space:]]+(success|failure|cancelled|skipped|neutral|timed_out|startup_failure)$/	\1/' "$tsv" >"$norm"
  local p
  # Only a full CI run satisfies release-gate: every platform must have passing diff shard(s),
  # passing suites (<platform>), and passing test (<platform>). Docs-only and identical-tree
  # skips (which can reuse a PR's -O2/batched/scoped run) never satisfy a release gate.
  if grep -qx 'tree (identical tested tree)	success' "$norm"; then
    echo "not a full gate: identical-tree skip (tree mode) does not validate full -O0/-O2 parity"
    fail=1
  fi
  for p in $ALL_PLATFORMS; do
    if ! grep -qx "test (${p})	success" "$norm"; then
      echo "not a full gate: test ($p) is not success"
      fail=1
    fi
    if ! grep -qx "suites (${p})	success" "$norm"; then
      echo "not a full gate: suites ($p) is not success"
      fail=1
    fi
    if ! grep -E "^diff \\(${p} .+	success$" "$norm" >/dev/null; then
      echo "not a full gate: no successful diff shard for $p"
      fail=1
    fi
    if grep -E "^diff \\(${p} " "$norm" | grep -v '	success$' >/dev/null; then
      echo "not a full gate: a diff shard for $p was not success"
      fail=1
    fi
  done
  if grep -E '^partial ' "$norm" >/dev/null; then
    echo "not a full gate: partial jobs are present"
    fail=1
  fi
  rm -f "$norm"
  [[ "$fail" == 0 ]]
}

cmd_self_check() {
  local tmp fail=0
  tmp="$(mktemp -d)"
  _CI_PLAN_TMPS+=("$tmp")
  # Docs paths.
  is_docs_path "docs/05-testing.md" || fail=1
  is_docs_path "README.md" || fail=1
  is_docs_path "docs/adr/0001-roslyn-as-frontend.md" || fail=1
  is_docs_path "LICENSE" || fail=1
  is_docs_path "src/Csharpc/Driver/Program.cs" && fail=1
  is_docs_path ".github/workflows/ci.yml" && fail=1
  is_docs_path ".github/workflows/pages.yml" || fail=1
  (CI_EVENT=pull_request; is_reduced_platform macos-arm64 && is_reduced_platform x86-64 && is_reduced_platform windows-x64 && is_reduced_platform windows-arm64 && is_reduced_platform arm64 && is_reduced_platform wasm32-wasi) || { echo "reduced platform check failed"; fail=1; }
  (CI_EVENT=push; ! is_reduced_platform macos-arm64 && ! is_reduced_platform x86-64) || { echo "push must run every platform fully"; fail=1; }
  (CI_EVENT=schedule; [[ -z "$(reduced_platforms)" ]]) || { echo "the nightly run must be full"; fail=1; }
  is_docs_path "ci/targets" && fail=1
  printf '%s\n' "docs/20-status.md" "README.md" | is_docs_list || fail=1
  printf '%s\n' "docs/20-status.md" "src/runtime/csrt.h" | is_docs_list && fail=1
  printf '' | is_docs_list || fail=1

  # Shard partition covers every sample exactly once.
  local all a b
  all="$(bash "$ROOT/tests/run.sh" --list | LC_ALL=C sort)"
  : >"$tmp/union"
  local i n
  for n in 2 3 4 5 6; do
    : >"$tmp/union"
    for ((i = 0; i < n; i++)); do
      bash "$ROOT/tests/run.sh" --list --shard "$i/$n" >>"$tmp/union"
    done
    a="$(printf '%s\n' "$all" | LC_ALL=C sort)"
    b="$(LC_ALL=C sort "$tmp/union")"
    [[ "$a" == "$b" ]] || { echo "shard cover failed for /$n"; fail=1; }
    [[ -z "$(uniq -d <<<"$b")" ]] || { echo "shard duplicate for /$n"; fail=1; }
  done
  # Filter then shard: 544 is one sample, shard 0/1 keeps it, shard 1/2 drops it or keeps it, union is one.
  local one
  one="$(bash "$ROOT/tests/run.sh" --list --shard 0/1 544_blocking_collection)"
  [[ "$one" == "544_blocking_collection" ]] || { echo "filter shard mismatch: $one"; fail=1; }

  # Trailer + file overlay. File first, trailer wins on keys it sets.
  FILTER=""; PLATFORMS=""; OPT=""; REPEAT=""; SKIP_OTHER=""; HAVE_SPEC=0
  printf 'filter=111\nplatforms=arm64\nrepeat=3\n' >"$tmp/targets"
  parse_targets_file "$tmp/targets"
  parse_trailer $'note\n\nCI-Only: filter=544 platforms=macos-arm64 repeat=20\n'
  [[ "$FILTER" == 544 && "$PLATFORMS" == macos-arm64 && "$REPEAT" == 20 && "$HAVE_SPEC" == 1 ]] || {
    echo "trailer overlay failed: filter=$FILTER platforms=$PLATFORMS repeat=$REPEAT"
    fail=1
  }
  OPT=all
  SKIP_OTHER=""
  validate_target || { echo "validate_target rejected a good spec"; fail=1; }
  [[ "$SKIP_OTHER" == true && "$NARROWING" == 1 ]] || { echo "defaults failed"; fail=1; }

  # Repeat of the whole suite is refused.
  FILTER=""; PLATFORMS=all; OPT=all; REPEAT=20; SKIP_OTHER=""
  if validate_target >/dev/null 2>&1; then
    echo "repeat without filter should fail"
    fail=1
  fi

  # Release gate.
  cat >"$tmp/jobs" <<'EOF'
plan	success
diff (x86-64 0/4)	success
diff (x86-64 1/4)	success
diff (x86-64 2/4)	success
diff (x86-64 3/4)	success
diff (arm64 0/2)	success
diff (arm64 1/2)	success
diff (macos-arm64 0/2)	success
diff (macos-arm64 1/2)	success
diff (windows-x64 0/4)	success
diff (windows-x64 1/4)	success
diff (windows-x64 2/4)	success
diff (windows-x64 3/4)	success
diff (windows-arm64 0/4)	success
diff (windows-arm64 1/4)	success
diff (windows-arm64 2/4)	success
diff (windows-arm64 3/4)	success
diff (wasm32-wasi 0/2)	success
diff (wasm32-wasi 1/2)	success
suites (x86-64)	success
suites (arm64)	success
suites (macos-arm64)	success
suites (windows-x64)	success
suites (windows-arm64)	success
suites (wasm32-wasi)	success
test (x86-64)	success
test (arm64)	success
test (macos-arm64)	success
test (windows-x64)	success
test (windows-arm64)	success
test (wasm32-wasi)	success
EOF
  if ! cmd_release_gate "$tmp/jobs" >/dev/null; then
    echo "full fixture should pass the release gate"
    fail=1
  fi
  sed '/^suites (arm64)/d' "$tmp/jobs" >"$tmp/jobs-no-suites"
  if cmd_release_gate "$tmp/jobs-no-suites" >/dev/null; then
    echo "fixture missing suites (arm64) should not pass the release gate"
    fail=1
  fi
  sed 's/^suites (wasm32-wasi)	success$/suites (wasm32-wasi)	failure/' "$tmp/jobs" >"$tmp/jobs-fail-suites"
  if cmd_release_gate "$tmp/jobs-fail-suites" >/dev/null; then
    echo "fixture with failed suites (wasm32-wasi) should not pass the release gate"
    fail=1
  fi
  printf '%s\n' "plan	success" "partial (macos-arm64)	success" 'test (${{ matrix.platform }})	skipped' >"$tmp/partial"
  if cmd_release_gate "$tmp/partial" >/dev/null; then
    echo "partial fixture should not pass the release gate"
    fail=1
  fi
  printf '%s\n' "plan	success" "test (x86-64)	success" "test (arm64)	success" "test (macos-arm64)	success" "test (windows-x64)	success" "test (windows-arm64)	success" "test (wasm32-wasi)	success" 'diff (${{ matrix.job_name }})	skipped' >"$tmp/docs"
  if cmd_release_gate "$tmp/docs" >/dev/null; then
    echo "docs fixture should not pass the release gate"
    fail=1
  fi

  # An identical-tree skip may reuse a PR's -O2/batched/scoped run, so it must NOT satisfy release-gate.
  printf '%s\n' "plan	success" "tree (identical tested tree)	success" 'diff (${{ matrix.job_name }})	skipped' \
    "test (x86-64)	success" "test (arm64)	success" "test (macos-arm64)	success" "test (windows-x64)	success" "test (windows-arm64)	success" "test (wasm32-wasi)	success" >"$tmp/tree"
  if cmd_release_gate "$tmp/tree" >/dev/null; then
    echo "tree-skip fixture should not pass the release gate"
    fail=1
  fi
  { cat "$tmp/jobs"; echo "tree (identical tested tree)	success"; } >"$tmp/jobs-plus-tree"
  if cmd_release_gate "$tmp/jobs-plus-tree" >/dev/null; then
    echo "fixture with tree job should not pass the release gate"
    fail=1
  fi

  # Manifest pairs for one shard match --list.
  bash "$ROOT/tools/ci-plan.sh" write-manifest --shard 0/4 --opt all >"$tmp/man"
  local listed pairs
  listed="$(bash "$ROOT/tests/run.sh" --list --shard 0/4 | wc -l)"
  pairs="$(wc -l <"$tmp/man")"
  [[ "$pairs" -eq $((listed * 2)) ]] || { echo "manifest pair count $pairs vs $listed"; fail=1; }

  # Two-stage vs parallel matrix split and dynamic build_cross_matrix.
  check_matrix_split() {
    local label="$1" two_stage="$2" mode="$3" platforms="$4" skip_other="$5" check_py="$6"
    local mlines
    mlines="$(TWO_STAGE="$two_stage" PLATFORMS="$platforms" OPT=all SKIP_OTHER="$skip_other" CI_EVENT=push write_matrix_lines "$mode" | TWO_STAGE="$two_stage" rows_to_json)"
    python3 -c "$check_py" "$label" <<<"$mlines" || fail=1
  }
  check_matrix_split "two-stage full" true full all false '
import json, sys
lines = [json.loads(l)["include"] for l in sys.stdin.read().splitlines() if l.strip()]
_, _, p_diff, p_suites, c_diff, c_suites, bcross = lines
assert {r["platform"] for r in p_diff} == {"x86-64"}, (sys.argv[1], p_diff)
assert {r["platform"] for r in p_suites} == {"x86-64"}, (sys.argv[1], p_suites)
assert {r["platform"] for r in c_diff} == {"arm64", "macos-arm64", "windows-x64", "windows-arm64", "wasm32-wasi"}, (sys.argv[1], c_diff)
assert {r["platform"] for r in c_suites} == {"arm64", "macos-arm64", "windows-x64", "windows-arm64", "wasm32-wasi"}, (sys.argv[1], c_suites)
assert [r["platform"] for r in bcross] == ["arm64", "macos-arm64", "windows-x64", "windows-arm64"], (sys.argv[1], bcross)
'
  check_matrix_split "parallel full" false full all false '
import json, sys
lines = [json.loads(l)["include"] for l in sys.stdin.read().splitlines() if l.strip()]
_, _, p_diff, p_suites, c_diff, c_suites, bcross = lines
assert {r["platform"] for r in p_diff} == {"x86-64", "wasm32-wasi"}, (sys.argv[1], p_diff)
assert {r["platform"] for r in p_suites} == {"x86-64", "wasm32-wasi"}, (sys.argv[1], p_suites)
assert {r["platform"] for r in c_diff} == {"arm64", "macos-arm64", "windows-x64", "windows-arm64"}, (sys.argv[1], c_diff)
assert {r["platform"] for r in c_suites} == {"arm64", "macos-arm64", "windows-x64", "windows-arm64"}, (sys.argv[1], c_suites)
assert [r["platform"] for r in bcross] == ["arm64", "macos-arm64", "windows-x64", "windows-arm64"], (sys.argv[1], bcross)
'
  check_matrix_split "partial macos-arm64" false partial macos-arm64 true '
import json, sys
lines = [json.loads(l)["include"] for l in sys.stdin.read().splitlines() if l.strip()]
_, _, p_diff, _, c_diff, c_suites, bcross = lines
assert p_diff == [], (sys.argv[1], p_diff)
assert [r["platform"] for r in c_diff] == ["macos-arm64"], (sys.argv[1], c_diff)
assert c_suites == [], (sys.argv[1], c_suites)
assert [r["platform"] for r in bcross] == ["macos-arm64"], (sys.argv[1], bcross)
'
  check_matrix_split "partial x86-64" false partial x86-64 true '
import json, sys
lines = [json.loads(l)["include"] for l in sys.stdin.read().splitlines() if l.strip()]
_, _, p_diff, _, c_diff, c_suites, bcross = lines
assert [r["platform"] for r in p_diff] == ["x86-64"], (sys.argv[1], p_diff)
assert c_diff == [] and c_suites == [], (sys.argv[1], c_diff, c_suites)
assert bcross == [], (sys.argv[1], bcross)
'
  check_matrix_split "skip mode" false skip all false '
import json, sys
lines = [json.loads(l)["include"] for l in sys.stdin.read().splitlines() if l.strip()]
assert all(group == [] for group in lines), (sys.argv[1], lines)
'
  local skip_out
  skip_out="$(MODE=skip REASON="test skip" FILTER="" PLATFORMS=all OPT=all REPEAT=1 SKIP_OTHER=false RUN_SUITES=false BATCH=false IL_LEVELS="" TWO_STAGE=false DOCS_PARENT="" WINDOWS_ORACLE=full GITHUB_OUTPUT="" GITHUB_STEP_SUMMARY="" emit_outputs)"
  grep -qx 'mode=skip' <<<"$skip_out" || { echo "emit_outputs skip missing mode=skip"; fail=1; }
  grep -qx 'run_suites=false' <<<"$skip_out" || { echo "emit_outputs skip missing run_suites=false"; fail=1; }
  grep -qx 'has_primary_diff=false' <<<"$skip_out" || { echo "emit_outputs skip missing has_primary_diff=false"; fail=1; }
  grep -qx 'has_primary_suites=false' <<<"$skip_out" || { echo "emit_outputs skip missing has_primary_suites=false"; fail=1; }
  grep -qx 'has_cross_diff=false' <<<"$skip_out" || { echo "emit_outputs skip missing has_cross_diff=false"; fail=1; }
  grep -qx 'has_cross_suites=false' <<<"$skip_out" || { echo "emit_outputs skip missing has_cross_suites=false"; fail=1; }
  grep -qx 'has_build_cross=false' <<<"$skip_out" || { echo "emit_outputs skip missing has_build_cross=false"; fail=1; }
  ! grep -q '^filter<<EOF_FILTER$' <<<"$skip_out" || { echo "emit_outputs must not use static EOF_FILTER delimiter"; fail=1; }
  ! grep -q '^reason<<EOF_REASON$' <<<"$skip_out" || { echo "emit_outputs must not use static EOF_REASON delimiter"; fail=1; }
  grep -Eq '^windows_oracle<<EOF_[0-9a-f]{32}$' <<<"$skip_out" || { echo "emit_outputs must wrap windows_oracle with random delimiter"; fail=1; }

  # Newline in FILTER is rejected (H-12).
  if (FILTER=$'foo\nbar' PLATFORMS=all OPT=all REPEAT=1 SKIP_OTHER=true validate_target 2>/dev/null); then
    echo "validate_target accepted newline in FILTER"; fail=1
  fi

  # Every platform has a parallelism, every name in serial/heavy/weight lists is a real sample, and
  # heavy samples are not also in serial-samples.txt (which would defeat heavy-sample concurrency).
  local p line serial_set=" "
  for p in $ALL_PLATFORMS; do
    [[ "$(jobs_for_platform "$p")" =~ ^[1-9][0-9]*$ ]] || { echo "no sample parallelism for $p"; fail=1; }
  done
  while IFS= read -r line; do
    line="${line%%#*}"; line="${line//[[:space:]]/}"
    [[ -z "$line" ]] && continue
    [[ -f "$ROOT/tests/samples/$line.cs" ]] || { echo "tests/serial-samples.txt names a missing sample: $line"; fail=1; }
    serial_set+="$line "
  done < "$ROOT/tests/serial-samples.txt"
  while IFS= read -r line; do
    line="${line%%#*}"; line="${line//[[:space:]]/}"
    [[ -z "$line" ]] && continue
    [[ -f "$ROOT/tests/samples/$line.cs" ]] || { echo "tests/heavy-samples.txt names a missing sample: $line"; fail=1; }
    [[ "$serial_set" != *" $line "* ]] || { echo "sample in both serial-samples.txt and heavy-samples.txt: $line"; fail=1; }
  done < "$ROOT/tests/heavy-samples.txt"
  while IFS= read -r line; do
    line="${line%%#*}"
    local wname wval
    read -r wname wval _ <<< "$line" || true
    [[ -z "$wname" ]] && continue
    [[ -f "$ROOT/tests/samples/$wname.cs" ]] || { echo "tests/sample-weights.txt names a missing sample: $wname"; fail=1; }
    [[ "$wval" =~ ^[1-9][0-9]*$ ]] || { echo "tests/sample-weights.txt bad weight for $wname: $wval"; fail=1; }
  done < "$ROOT/tests/sample-weights.txt"

  # Identical-tree skip and Windows oracle scoping, on a scratch repository.
  # `main` is A; the PR forks at A with P (one file changed).
  parent_gate_green() { grep -qx "$1" "$tmp/green"; }
  local g="git -c user.name=t -c user.email=t@t -c commit.gpgsign=false" repo="$tmp/repo"
  mkdir "$repo"
  (
    cd "$repo" || exit 1
    export CI_REPO=""
    $g init -q -b main . && echo a > a && $g add a && $g commit -q -m A
    A="$(git rev-parse HEAD)"
    $g checkout -q -b pr && echo p > p && $g add p && $g commit -q -m P
    P="$(git rev-parse HEAD)"
    : >"$tmp/green"
    expect() { # name want sha before
      local want="$2" got=0 twin
      TREE_TWIN=""
      find_green_tree "$3" "$4" || got=1
      twin="$TREE_TWIN"
      [[ "$got" == "$want" ]] || { echo "tree skip '$1': find_green_tree returned $got, wanted $want"; return 1; }
      [[ "$want" == 1 || -n "$twin" ]] || { echo "tree skip '$1': no twin reported"; return 1; }
    }
    rc=0
    # A merge commit of an up-to-date PR has the head's tree: skip only once the head's gate is green.
    $g checkout -q main && $g merge -q --no-ff pr -m M1 && M1="$(git rev-parse HEAD)"
    expect "merge, head not green" 1 "$M1" "$A" || rc=1
    echo "$P" >"$tmp/green"
    expect "merge, head green" 0 "$M1" "$A" || rc=1
    [[ "$TREE_TWIN" == "$P" ]] || { echo "tree skip: twin is $TREE_TWIN, not $P"; rc=1; }
    # A fast-forward push is the head itself.
    expect "fast-forward" 0 "$P" "$A" || rc=1
    # Main moved after the PR forked: the merge has files the head does not, so no skip.
    $g checkout -q -b moved "$A" && echo b > b && $g add b && $g commit -q -m B && B="$(git rev-parse HEAD)"
    $g merge -q --no-ff pr -m M2 && M2="$(git rev-parse HEAD)"
    expect "main moved" 1 "$M2" "$B" || rc=1
    # Equal tree but the twin does not contain main's previous tip: its gate tested something else.
    T="$(git rev-parse "${P}^{tree}")"
    M3="$(git commit-tree "$T" -p "$B" -p "$P" -m M3)"
    expect "twin behind main" 1 "$M3" "$B" || rc=1
    # No previous tip (new branch, force push) never skips.
    expect "no before" 1 "$M1" "0000000000000000000000000000000000000000" || rc=1

    # Windows oracle scoping on pull_request vs push.
    [[ "$(windows_oracle_scope pull_request "$A" "$P")" == "none" ]] || { echo "oracle scope src-only PR should be none"; rc=1; }
    [[ "$(windows_oracle_scope push "$A" "$P")" == "full" ]] || { echo "oracle scope push should be full"; rc=1; }
    $g checkout -q -b oracle-sample "$A"
    mkdir -p tests/samples && echo x > tests/samples/99_foo.cs && $g add tests/samples/99_foo.cs && $g commit -q -m S
    S="$(git rev-parse HEAD)"
    [[ "$(windows_oracle_scope pull_request "$A" "$S")" == "99_foo" ]] || { echo "oracle scope sample PR failed"; rc=1; }
    echo "windows 88_bar live: reason" > tests/platform-skips.txt && $g add tests/platform-skips.txt && $g commit -q -m K
    K="$(git rev-parse HEAD)"
    [[ "$(windows_oracle_scope pull_request "$S" "$K")" == "88_bar" ]] || { echo "oracle scope platform-skips PR failed"; rc=1; }
    echo hi > tests/platform.sh && $g add tests/platform.sh && $g commit -q -m H
    H="$(git rev-parse HEAD)"
    [[ "$(windows_oracle_scope pull_request "$A" "$H")" == "full" ]] || { echo "oracle scope platform.sh PR should be full"; rc=1; }

    # Missing CI_SHA / failed git diff must fail closed to mode=full (H-13).
    local fail_closed_out="$tmp/fail_closed.out"
    : >"$fail_closed_out"
    if (CI_EVENT=pull_request CI_REF=refs/pull/1/merge CI_BASE="$A" CI_SHA="deadbeefdeadbeefdeadbeefdeadbeefdeadbeef" \
        CI_REPO="" GITHUB_OUTPUT="$fail_closed_out" GITHUB_STEP_SUMMARY="" cmd_emit); then
      grep -qx 'mode=full' "$fail_closed_out" || { echo "cmd_emit did not fail closed to mode=full on bad CI_SHA"; rc=1; }
    else
      echo "cmd_emit exited non-zero on bad CI_SHA"; rc=1
    fi
    exit "$rc"
  ) || fail=1

  rm -rf "$tmp"
  if [[ "$fail" != 0 ]]; then
    echo "ci-plan self-check failed"
    return 1
  fi
  echo "ci-plan self-check ok"
}

usage() {
  echo "usage: tools/ci-plan.sh {emit|write-manifest|run-shard|coverage|release-gate|self-check}" >&2
  return 2
}

main() {
  local cmd="${1:-}"
  shift || true
  case "$cmd" in
    emit) cmd_emit "$@" ;;
    write-manifest) cmd_write_manifest "$@" ;;
    run-shard) cmd_run_shard "$@" ;;
    coverage) cmd_coverage "$@" ;;
    release-gate)
      local tsv="${1:-}"
      if [[ -z "$tsv" ]]; then tsv="$(mktemp)"; _CI_PLAN_TMPS+=("$tsv"); cat >"$tsv"; fi
      cmd_release_gate "$tsv"
      ;;
    self-check) cmd_self_check ;;
    *) usage ;;
  esac
}

main "$@"
