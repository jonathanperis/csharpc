#!/usr/bin/env bash
# Runs dotnet/runtime v11.0.0 src/libraries/**/TrimmingTests (RunNativeAotTestApps=true)
# through BOTH real .NET 11 NativeAOT (`dotnet publish -p:PublishAot=true`) and csharpc
# (either via --fork-dotnet patched zero-ILCompiler SDK or Csharpc.PublishAot.targets),
# compares exit codes (expected 100, matching NativeAOT) and stdout, and ranks any gaps.
#
#   tools/m8-libs-aot-suite/run.sh [-j N] [--src DIR] [--work DIR] [--fork-dotnet BIN] [--no-fetch] [--no-build] [FILTER...]
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HERE="$ROOT/tools/m8-libs-aot-suite"
JOBS=2
CACHE_ROOT="${XDG_CACHE_HOME:-}"
[[ -n "$CACHE_ROOT" ]] || CACHE_ROOT="$HOME/.cache"
SRC_DIR="$CACHE_ROOT/csharpc/m8-libs-aot-suite-src"
WORK="$CACHE_ROOT/csharpc/m8-libs-aot-suite-work"
FORK_DOTNET=""
FETCH=1
BUILD="${CSHARPC_NO_BUILD:-0}"
BUILD=$((1 - BUILD))
FILTERS=()

while [[ $# -gt 0 ]]; do
  case "$1" in
    -j) JOBS="$2"; shift ;;
    --src) SRC_DIR="$2"; shift ;;
    --work) WORK="$2"; shift ;;
    --fork-dotnet) FORK_DOTNET="$2"; shift ;;
    --no-fetch) FETCH=0 ;;
    --no-build) BUILD=0 ;;
    *) FILTERS+=("$1") ;;
  esac
  shift
done

# shellcheck source=../m8-common.sh
source "$ROOT/tools/m8-common.sh"
m8_init_common_env "m8-libs-aot-suite"

[[ $FETCH == 1 ]] && { "$HERE/fetch.sh" "$SRC_DIR" || exit 1; }
if [[ $BUILD == 1 || ! -f "$CSHARPC_DLL" ]]; then
  "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
fi

m8_require_safe_dir "m8-libs-aot-suite" "$WORK" "$ROOT"
rm -rf "$WORK/results" "$WORK/logs"
mkdir -p "$WORK/results" "$WORK/logs"
python3 -I "$HERE/discover.py" "$SRC_DIR" "$WORK" "$HERE/excluded.tsv" "$TFM" "$AOT_RID" || exit 1

one() {
  local tid="$1" src_rel="$2" csproj="$3" bin_name="$4"
  local repro_dir; repro_dir="$(dirname "$csproj")"
  local proj_file; proj_file="$(basename "$csproj")"
  local L="$WORK/logs/$tid" R="$WORK/results/$tid.tsv"
  m8_require_safe_id "m8-libs-aot-suite" "$tid" || return 1
  rm -rf "$L"; mkdir -p "$L"

  local CAT="" DETAIL="" AOT_CAT="" AOT_DETAIL="" CC_MS="-" AOT_MS="-" CC_BYTES="-" AOT_BYTES="-"
  write_result() {
    printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
      "$tid" "$CAT" "${DETAIL//$'\t'/ }" "$AOT_CAT" "${AOT_DETAIL//$'\t'/ }" \
      "$CC_MS" "$AOT_MS" "$CC_BYTES" "$AOT_BYTES" > "$R"
  }

  run_bin() {
    local out="$1" err="$2" dir="$3" bin="$4"
    local cwd="$L/cwd"
    rm -rf "$cwd"; mkdir -p "$cwd"
    (
      cd "$cwd" && ulimit -c 0
      export TZ=UTC LANG=C.UTF-8 \
        LD_LIBRARY_PATH="$dir${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
        DYLD_LIBRARY_PATH="$dir${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
      run_timeout 5 "$T_RUN" "$bin" > "$out" 2> "$err" < /dev/null
    )
  }

  # 1. NativeAOT oracle
  local aot_proj="$L/aot-proj" aot_pub="$L/aot-pub"
  cp -a "$repro_dir" "$aot_proj"
  local aot_rc=0 t0 t1
  t0="$(now_ms)"
  run_timeout 15 "$T_AOT_PUBLISH" "$DOTNET" publish "$(win_path "$aot_proj/$proj_file")" \
    -c Release -r "$AOT_RID" -p:PublishAot=true -o "$(win_path "$aot_pub")" \
    > "$L/aot.pub.log" 2>&1 < /dev/null || aot_rc=$?
  t1="$(now_ms)"; AOT_MS=$((t1 - t0))

  local aot_bin="$aot_pub/$bin_name"
  [[ "$AOT_RID" == win-* ]] && aot_bin="$aot_pub/$bin_name.exe"
  local aot_run_rc=-1
  if [[ $aot_rc -eq 124 ]]; then
    AOT_CAT="AOT_TIMEOUT"; AOT_DETAIL="NativeAOT publish >${T_AOT_PUBLISH}s"
  elif [[ $aot_rc -ne 0 || ! -x "$aot_bin" ]]; then
    AOT_CAT="AOT_BUILD_FAIL"
    AOT_DETAIL="$(grep -m1 -E 'error [A-Z0-9]+:' "$L/aot.pub.log" | sed 's/^[[:space:]]*//' | cut -c1-140 || true)"
    [[ -z "$AOT_DETAIL" ]] && AOT_DETAIL="exit $aot_rc"
  else
    AOT_BYTES="$(wc -c < "$aot_bin" | tr -d ' ')"
    aot_run_rc=0
    run_bin "$L/aot.out" "$L/aot.err" "$aot_pub" "$aot_bin" || aot_run_rc=$?
    if [[ $aot_run_rc -eq 124 ]]; then
      AOT_CAT="AOT_RUN_TIMEOUT"; AOT_DETAIL="NativeAOT run >${T_RUN}s"
    elif [[ $aot_run_rc -eq 100 ]]; then
      AOT_CAT="AOT_PASS"; AOT_DETAIL="exit=$aot_run_rc"
    else
      AOT_CAT="AOT_RUN_FAIL"; AOT_DETAIL="exit=$aot_run_rc"
    fi
  fi

  # 2. csharpc publish
  local cc_proj="$L/cc-proj" cc_pub="$L/cc-pub"
  cp -a "$repro_dir" "$cc_proj"
  local cc_rc=0
  t0="$(now_ms)"
  if [[ -n "$FORK_DOTNET" ]]; then
    DOTNET_ROOT="$FORK_DOTNET_ROOT" DOTNET_MULTILEVEL_LOOKUP=0 \
      run_timeout 15 "$T_CC_PUBLISH" "$FORK_DOTNET" publish "$(win_path "$cc_proj/$proj_file")" \
        -c Release -r "$AOT_RID" -p:PublishAot=true \
        -o "$(win_path "$cc_pub")" \
        > "$L/cc.pub.log" 2>&1 < /dev/null || cc_rc=$?
  else
    run_timeout 15 "$T_CC_PUBLISH" "$DOTNET" publish "$(win_path "$cc_proj/$proj_file")" \
      -c Release -r "$AOT_RID" -p:PublishAot=true \
      -p:CustomAfterMicrosoftCommonTargets="$TARGETS_MSBUILD" \
      -p:CsharpcCompilerPath="$CSHARPC_DLL_MSBUILD" \
      -p:IlcToolsPath="$NONEXISTENT_ILC" \
      -o "$(win_path "$cc_pub")" \
      > "$L/cc.pub.log" 2>&1 < /dev/null || cc_rc=$?
  fi
  t1="$(now_ms)"; CC_MS=$((t1 - t0))

  local cc_bin="$cc_pub/$bin_name"
  [[ "$AOT_RID" == win-* ]] && cc_bin="$cc_pub/$bin_name.exe"

  if [[ $cc_rc -eq 124 ]]; then
    CAT="BUILD_TIMEOUT"; DETAIL="csharpc publish >${T_CC_PUBLISH}s"; write_result; return 0
  fi
  if [[ $cc_rc -ne 0 || ! -x "$cc_bin" ]]; then
    if grep -qE 'error CSLLVM[0-9]+:' "$L/cc.pub.log"; then
      CAT="DIAG"
      DETAIL="$(grep -m1 -E 'error CSLLVM[0-9]+:' "$L/cc.pub.log" | sed 's/.*error //' | cut -c1-160)"
    elif grep -qE 'error CS[0-9]+:' "$L/cc.pub.log"; then
      CAT="CS_ERR"
      DETAIL="$(grep -m1 -E 'error CS[0-9]+:' "$L/cc.pub.log" | sed 's/.*error //' | cut -c1-160)"
    elif grep -qiE 'undefined reference|ld\.lld|linker|clang.*failed' "$L/cc.pub.log"; then
      CAT="LINK_FAIL"
      DETAIL="$(grep -m1 -iE 'undefined symbol|undefined reference|error:' "$L/cc.pub.log" | sed 's/^[[:space:]]*//' | cut -c1-160)"
    elif grep -qE 'Unhandled exception|System\.[A-Za-z0-9_.]+Exception:' "$L/cc.pub.log"; then
      CAT="ICE"
      DETAIL="$(grep -m1 -E 'Unhandled exception|System\.[A-Za-z0-9_.]+Exception:' "$L/cc.pub.log" | sed 's/^[[:space:]]*//' | cut -c1-160)"
    else
      CAT="BUILD_FAIL"
      DETAIL="$(grep -m1 -iE 'error |MSB[0-9]+:' "$L/cc.pub.log" | sed 's/^[[:space:]]*//' | cut -c1-160 || true)"
      [[ -z "$DETAIL" ]] && DETAIL="publish exit $cc_rc"
    fi
    write_result; return 0
  fi

  CC_BYTES="$(wc -c < "$cc_bin" | tr -d ' ')"
  local cc_run_rc=0
  run_bin "$L/cc.out" "$L/cc.err" "$cc_pub" "$cc_bin" || cc_run_rc=$?
  if [[ $cc_run_rc -eq 124 ]]; then
    CAT="RUN_TIMEOUT"; DETAIL="run >${T_RUN}s"; write_result; return 0
  fi
  if [[ $cc_run_rc -gt 128 && $cc_run_rc -le 192 ]]; then
    local sig=$((cc_run_rc - 128))
    CAT="CRASH"
    DETAIL="sig=$sig (exit=$cc_run_rc) $(head -n 1 "$L/cc.err" | cut -c1-120)"
    write_result; return 0
  fi

  if [[ "$AOT_CAT" == "AOT_PASS" ]]; then
    if [[ $cc_run_rc -eq $aot_run_rc ]]; then
      if cmp -s "$L/aot.out" "$L/cc.out"; then
        CAT="PASS"; DETAIL="exit=$cc_run_rc"
      else
        CAT="RUNTIME_DIFF"
        local dline; dline="$(diff -u --label nativeaot --label csharpc "$L/aot.out" "$L/cc.out" | grep -m1 -E '^[-+][^-+]' | cut -c1-120 || true)"
        DETAIL="stdout mismatch (exit=$cc_run_rc)${dline:+; $dline}"
      fi
    else
      CAT="WRONG_EXIT"
      local err1; err1="$(head -n 2 "$L/cc.err" "$L/cc.out" 2>/dev/null | grep -v '^==>' | grep -m1 . | cut -c1-120 || true)"
      DETAIL="got=$cc_run_rc aot=$aot_run_rc${err1:+ ($err1)}"
    fi
  else
    if [[ $cc_run_rc -eq 100 ]]; then
      CAT="PASS_AOT_FAIL"; DETAIL="cc=100 ($AOT_CAT: $AOT_DETAIL)"
    else
      CAT="BOTH_FAIL"; DETAIL="cc=$cc_run_rc ($AOT_CAT: $AOT_DETAIL)"
    fi
  fi
  write_result
}
export -f one

SELECTED="$WORK/selected.tsv"
: > "$SELECTED"
while IFS=$'\t' read -r tid src_rel csproj bin_name; do
  if [[ ${#FILTERS[@]} -gt 0 ]]; then
    matched=0
    for f in "${FILTERS[@]}"; do
      if [[ "$tid" == *"$f"* || "$src_rel" == *"$f"* ]]; then matched=1; break; fi
    done
    [[ $matched == 0 ]] && continue
  fi
  printf '%s\t%s\t%s\t%s\n' "$tid" "$src_rel" "$csproj" "$bin_name" >> "$SELECTED"
done < "$WORK/manifest.tsv"

TOTAL="$(wc -l < "$SELECTED" | tr -d ' ')"
echo "m8-libs-aot-suite: running $TOTAL libraries NativeAOT tests (jobs=$JOBS, rid=$AOT_RID, backend=${FORK_DOTNET:+fork-dotnet}${FORK_DOTNET:-Csharpc.PublishAot.targets})"
[[ $TOTAL -eq 0 ]] && { echo "nothing matched filter"; exit 0; }

runner_rc=0
python3 -I - "$SELECTED" "$JOBS" <<'PY' || runner_rc=$?
import concurrent.futures, subprocess, sys

rows = [line.rstrip("\n").split("\t") for line in open(sys.argv[1], encoding="utf-8") if line.strip()]
jobs = max(1, int(sys.argv[2]))

def run_row(row):
    tid, src_rel, csproj, bin_name = row
    p = subprocess.run(["bash", "-c", 'one "$1" "$2" "$3" "$4"', "_", tid, src_rel, csproj, bin_name])
    return tid, p.returncode

worker_failures = []
with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as ex:
    futs = [ex.submit(run_row, r) for r in rows]
    done = 0
    for fut in concurrent.futures.as_completed(futs):
        tid, rc = fut.result()
        done += 1
        if rc != 0:
            worker_failures.append((tid, rc))
            print(f"  [{done}/{len(rows)}] {tid} (WORKER EXIT {rc})", flush=True)
        else:
            print(f"  [{done}/{len(rows)}] {tid}", flush=True)

if worker_failures:
    print(f"ERROR: {len(worker_failures)} worker(s) exited non-zero: {worker_failures}", file=sys.stderr)
    sys.exit(1)
PY

summary_rc=0
python3 -I - "$WORK/results" "$SELECTED" <<'PY' || summary_rc=$?
import glob, os, sys
from collections import Counter

res_dir, sel_path = sys.argv[1], sys.argv[2]
selected_ids = [line.rstrip("\n").split("\t")[0] for line in open(sel_path, encoding="utf-8") if line.strip()]
selected_set = set(selected_ids)
rows = []
loaded_ids = set()
duplicates = []
malformed = []
for p in sorted(glob.glob(os.path.join(res_dir, "*.tsv"))):
    file_rows = 0
    with open(p, encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\n")
            if not line:
                continue
            parts = line.split("\t")
            if len(parts) != 9:
                malformed.append(f"{os.path.basename(p)}: {len(parts)} columns")
                continue
            file_rows += 1
            tid = parts[0]
            if tid in loaded_ids:
                duplicates.append(tid)
            loaded_ids.add(tid)
            rows.append(parts)
    if file_rows != 1:
        malformed.append(f"{os.path.basename(p)}: expected 1 row, found {file_rows}")

missing = [tid for tid in selected_ids if tid not in loaded_ids]
extra = sorted(tid for tid in loaded_ids if tid not in selected_set)

print()
print(f"{'TEST':<56} {'CSHARPC':<14} {'AOT':<14} {'CC_MS':>7} {'AOT_MS':>7} {'CC_KB':>8} {'AOT_KB':>8}  DETAIL")
print("-" * 145)
cats = Counter()
aot_cats = Counter()
failures = Counter()
for tid, cat, detail, acat, adetail, cc_ms, aot_ms, cc_b, aot_b in rows:
    cats[cat] += 1
    aot_cats[acat] += 1
    if cat not in ("PASS", "PASS_AOT_FAIL"):
        key = f"{cat}: {detail[:90]}"
        failures[key] += 1
    cc_kb = f"{int(cc_b)//1024}" if cc_b.isdigit() else "-"
    aot_kb = f"{int(aot_b)//1024}" if aot_b.isdigit() else "-"
    print(f"{tid:<56} {cat:<14} {acat:<14} {cc_ms:>7} {aot_ms:>7} {cc_kb:>8} {aot_kb:>8}  {detail[:60]}")

print()
print("=== Summary ===")
print("csharpc:", dict(cats))
print("NativeAOT:", dict(aot_cats))
passed = cats["PASS"] + cats["PASS_AOT_FAIL"]
aot_pass = aot_cats["AOT_PASS"]
print(f"Parity: {cats['PASS']}/{aot_pass} of NativeAOT-passing tests ({100.0*cats['PASS']/aot_pass if aot_pass else 0:.1f}%); total passing: {passed}/{len(selected_ids)} (loaded {len(rows)})")

if missing:
    print(f"\n=== Missing results ({len(missing)}) ===")
    for tid in missing:
        print(f"  MISSING  {tid}")
if extra:
    print(f"\n=== Unexpected results ({len(extra)}) ===")
    for tid in extra:
        print(f"  EXTRA    {tid}")
if duplicates:
    print(f"\n=== Duplicate results ({len(duplicates)}) ===")
    for tid in duplicates:
        print(f"  DUP      {tid}")
if malformed:
    print(f"\n=== Malformed result files ({len(malformed)}) ===")
    for item in malformed:
        print(f"  BAD_FILE {item}")

if failures:
    print("\n=== Failures ===")
    for k, v in failures.most_common(30):
        print(f"  {v:2d}x  {k}")

bad = [r for r in rows if r[1] not in ("PASS", "PASS_AOT_FAIL")]
sys.exit(0 if not (bad or missing or extra or duplicates or malformed) else 1)
PY
[[ $runner_rc -eq 0 && $summary_rc -eq 0 ]]
