#!/usr/bin/env bash
# Runs dotnet/runtime's src/tests/nativeaot/SmokeTests through BOTH real NativeAOT
# (`dotnet publish -p:PublishAot=true`) and csharpc (`Csharpc.PublishAot.targets`),
# compares exit codes (typically 100) and stdout against NativeAOT, classifies outcomes,
# and ranks remaining blockers.
#
#   tools/m8-aot-suite/run.sh [-j N] [--src DIR] [--work DIR] [--fork-dotnet BIN] [--no-fetch] [--no-build] [FILTER...]
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HERE="$ROOT/tools/m8-aot-suite"
JOBS=2
CACHE_ROOT="${XDG_CACHE_HOME:-}"
[[ -n "$CACHE_ROOT" ]] || CACHE_ROOT="$HOME/.cache"
SRC_DIR="$CACHE_ROOT/csharpc/m8-aot-suite-src"
WORK="$CACHE_ROOT/csharpc/m8-aot-suite-work"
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

export DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 NuGetAudit=false
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1
export TFM="${TFM:-net11.0}"
export T_AOT_PUBLISH="${T_AOT_PUBLISH:-300}"
export T_CC_PUBLISH="${T_CC_PUBLISH:-300}"
export T_RUN="${T_RUN:-45}"
export ROOT HERE SRC_DIR WORK

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64)  AOT_RID=linux-x64 ;;
  Linux-aarch64) AOT_RID=linux-arm64 ;;
  Darwin-arm64)  AOT_RID=osx-arm64 ;;
  Darwin-x86_64) AOT_RID=osx-x64 ;;
  *)             AOT_RID=win-x64 ;;
esac
export AOT_RID

win_path() {
  if [[ "$AOT_RID" == win-* ]]; then cygpath -w "$1"; else printf '%s' "$1"; fi
}
export -f win_path

TIMEOUT_BIN=""
command -v timeout > /dev/null 2>&1 && TIMEOUT_BIN=timeout
[[ -z "$TIMEOUT_BIN" ]] && command -v gtimeout > /dev/null 2>&1 && TIMEOUT_BIN=gtimeout
export TIMEOUT_BIN

now_ms() {
  python3 -I -c 'import time; print(time.monotonic_ns() // 1_000_000)'
}
export -f now_ms

run_timeout() { # kill_after secs cmd...
  local k="$1" secs="$2"; shift 2
  if [[ -n "${TIMEOUT_BIN:-}" ]]; then
    "$TIMEOUT_BIN" -k "$k" "$secs" "$@"
    return $?
  fi
  python3 -I -c '
import os, signal, subprocess, sys
k, secs, cmd = float(sys.argv[1]), float(sys.argv[2]), sys.argv[3:]
has_killpg = hasattr(os, "killpg")
p = subprocess.Popen(cmd, start_new_session=has_killpg)
try:
    rc = p.wait(timeout=secs)
    sys.exit(128 - rc if rc < 0 else rc)
except subprocess.TimeoutExpired:
    try:
        if has_killpg:
            os.killpg(p.pid, signal.SIGTERM)
        else:
            p.terminate()
        p.wait(timeout=k)
    except subprocess.TimeoutExpired:
        if has_killpg:
            os.killpg(p.pid, signal.SIGKILL)
        else:
            p.kill()
        p.wait()
    except OSError:
        pass
    sys.exit(124)
' "$k" "$secs" "$@"
}
export -f run_timeout

export CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
export TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets"
export CSHARPC_DLL_MSBUILD="$(win_path "$CSHARPC_DLL")"
export TARGETS_MSBUILD="$(win_path "$TARGETS")"
export NONEXISTENT_ILC="/nonexistent-ilc-check"
[[ "$AOT_RID" == win-* ]] && export NONEXISTENT_ILC='C:\nonexistent-ilc-check'
export FORK_DOTNET FORK_DOTNET_ROOT=""
if [[ -n "$FORK_DOTNET" ]]; then
  FORK_DOTNET="$(cd "$(dirname "$FORK_DOTNET")" && pwd)/$(basename "$FORK_DOTNET")"
  [[ -x "$FORK_DOTNET" ]] || { echo "m8-aot-suite: missing fork dotnet binary at $FORK_DOTNET" >&2; exit 2; }
  FORK_DOTNET_ROOT="$(win_path "$(dirname "$FORK_DOTNET")")"
fi

[[ $FETCH == 1 ]] && { "$HERE/fetch.sh" "$SRC_DIR" || exit 1; }
if [[ $BUILD == 1 || ! -f "$CSHARPC_DLL" ]]; then
  "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
fi

[[ -n "$WORK" && "$WORK" != "/" && "$WORK" != "$HOME" ]] || {
  echo "m8-aot-suite: refusing unsafe --work directory '$WORK'" >&2
  exit 2
}
rm -rf "$WORK/results" "$WORK/logs"
mkdir -p "$WORK/results" "$WORK/logs"
python3 -I "$HERE/discover.py" "$SRC_DIR" "$WORK" "$HERE/excluded.tsv" "$TFM" "$AOT_RID" || exit 1

one() {
  local tid="$1" src_rel="$2" csproj="$3" bin_name="$4" native_dir="$5" run_env="${6:-}"
  [[ "$native_dir" == "-" ]] && native_dir=""
  [[ "$run_env" == "-" ]] && run_env=""
  local repro_dir; repro_dir="$(dirname "$csproj")"
  local proj_file; proj_file="$(basename "$csproj")"
  local L="$WORK/logs/$tid" R="$WORK/results/$tid.tsv"
  rm -rf "$L"; mkdir -p "$L"

  local CAT="" DETAIL="" AOT_CAT="" AOT_DETAIL="" CC_MS="-" AOT_MS="-" CC_BYTES="-" AOT_BYTES="-"
  write_result() {
    printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
      "$tid" "$CAT" "${DETAIL//$'\t'/ }" "$AOT_CAT" "${AOT_DETAIL//$'\t'/ }" \
      "$CC_MS" "$AOT_MS" "$CC_BYTES" "$AOT_BYTES" > "$R"
  }

  run_bin() { # out err dir bin
    local out="$1" err="$2" dir="$3" bin="$4"
    local cwd="$L/cwd"
    rm -rf "$cwd"; mkdir -p "$cwd"
    local -a extra_env=()
    if [[ -n "$run_env" ]]; then
      read -r -a extra_env <<< "$run_env"
    fi
    (
      cd "$cwd" && ulimit -c 0
      export TZ=UTC LANG=C.UTF-8 \
        LD_LIBRARY_PATH="$dir${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
        DYLD_LIBRARY_PATH="$dir${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
      local kv
      for kv in ${extra_env[@]+"${extra_env[@]}"}; do
        export "$kv"
      done
      run_timeout 5 "$T_RUN" "$bin" > "$out" 2> "$err" < /dev/null
    )
  }

  # 1. NativeAOT oracle (in isolated copy so obj/bin never collide with csharpc).
  cp -r "$repro_dir" "$L/aot-src"
  mkdir -p "$L/aot-out"
  local aot_start aot_end aot_pc
  aot_start=$(now_ms)
  run_timeout 10 "$T_AOT_PUBLISH" "$DOTNET" publish "$L/aot-src/$proj_file" \
    -c Release -r "$AOT_RID" -p:PublishAot=true -nologo \
    -o "$(win_path "$L/aot-out")" > "$L/aot-publish.log" 2>&1
  aot_pc=$?
  aot_end=$(now_ms)
  AOT_MS=$(( aot_end - aot_start ))

  if [[ $aot_pc != 0 ]]; then
    AOT_CAT="NATIVEAOT-UNSUPPORTED"
    AOT_DETAIL="publish failed (exit $aot_pc): $(grep -m1 -E 'error ' "$L/aot-publish.log" | cut -c1-160)"
    CAT="SKIPPED"; DETAIL="NativeAOT publish failed"
    write_result; return
  fi

  if [[ -n "$native_dir" && -d "$native_dir" ]]; then
    cp -f "$native_dir"/* "$L/aot-out/"
  fi
  local aot_bin="$L/aot-out/$bin_name"
  [[ -x "$aot_bin" ]] || aot_bin="$aot_bin.exe"
  if [[ ! -x "$aot_bin" ]]; then
    AOT_CAT="NATIVEAOT-UNSUPPORTED"; AOT_DETAIL="missing published executable $bin_name"
    CAT="SKIPPED"; DETAIL="$AOT_DETAIL"
    write_result; return
  fi
  AOT_BYTES="$(wc -c < "$aot_bin" | tr -d ' ')"

  run_bin "$L/aot.out" "$L/aot.err" "$L/aot-out" "$aot_bin"
  local want=$?
  echo "$want" > "$L/aot.code"
  if [[ $want == 124 || $want == 137 ]]; then
    AOT_CAT="NATIVEAOT-UNSUPPORTED"; AOT_DETAIL="NativeAOT binary timed out"
    CAT="SKIPPED"; DETAIL="$AOT_DETAIL"
    write_result; return
  fi
  if [[ $want -ge 128 ]]; then
    AOT_CAT="NATIVEAOT-UNSUPPORTED"; AOT_DETAIL="NativeAOT binary crashed (exit $want)"
    CAT="SKIPPED"; DETAIL="$AOT_DETAIL"
    write_result; return
  fi
  AOT_CAT="NATIVEAOT-OK"; AOT_DETAIL="exit $want"

  # 2. csharpc behind Csharpc.PublishAot.targets or a patched fork SDK.
  cp -r "$repro_dir" "$L/cc-src"
  mkdir -p "$L/cc-out"
  local cc_start cc_end cc_pc
  cc_start=$(now_ms)
  if [[ -n "${FORK_DOTNET:-}" ]]; then
    run_timeout 10 "$T_CC_PUBLISH" env \
      DOTNET_ROOT="$FORK_DOTNET_ROOT" \
      MSBUILDDISABLENODEREUSE=1 \
      DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 \
      "$FORK_DOTNET" publish "$(win_path "$L/cc-src/$proj_file")" \
        -c Release -r "$AOT_RID" -p:PublishAot=true -nologo \
        -o "$(win_path "$L/cc-out")" > "$L/csharpc.log" 2>&1
  else
    run_timeout 10 "$T_CC_PUBLISH" "$DOTNET" publish "$L/cc-src/$proj_file" \
      -c Release -r "$AOT_RID" -p:PublishAot=true -nologo \
      -p:IlcToolsPath="$NONEXISTENT_ILC" \
      -p:CustomAfterMicrosoftCommonTargets="$TARGETS_MSBUILD" \
      -p:CsharpcCompilerPath="$CSHARPC_DLL_MSBUILD" \
      -o "$(win_path "$L/cc-out")" > "$L/csharpc.log" 2>&1
  fi
  cc_pc=$?
  cc_end=$(now_ms)
  CC_MS=$(( cc_end - cc_start ))

  if [[ -n "$native_dir" && -d "$native_dir" ]]; then
    cp -f "$native_dir"/* "$L/cc-out/"
  fi
  local cc_bin="$L/cc-out/$bin_name"
  [[ -x "$cc_bin" ]] || cc_bin="$cc_bin.exe"
  if [[ $cc_pc != 0 || ! -x "$cc_bin" ]]; then
    if [[ $cc_pc == 124 || $cc_pc == 137 ]]; then
      CAT="COMPILE-CRASH"; DETAIL="timeout after ${T_CC_PUBLISH}s"
    elif grep -qE 'CSLLVM9999|CSLLVM0004|internal compiler error|Unhandled exception|   at Csharpc\.' "$L/csharpc.log"; then
      CAT="COMPILE-CRASH"; DETAIL="$(grep -m1 -E 'CSLLVM9999|CSLLVM0004|internal compiler error|Unhandled exception|   at Csharpc\.' "$L/csharpc.log" | cut -c1-180)"
    elif grep -qE 'error CSLLVM000[125]|not supported by csharpc yet' "$L/csharpc.log"; then
      CAT="COMPILE-UNSUPPORTED"; DETAIL="$(grep -m1 -oE '(error CSLLVM000[125]: .*|[^:]*not supported by csharpc yet[^[]*)' "$L/csharpc.log" | head -1 | cut -c1-180)"
    else
      CAT="COMPILE-ERROR"; DETAIL="exit $cc_pc: $(grep -m1 -E 'error ' "$L/csharpc.log" | cut -c1-180)"
    fi
    write_result; return
  fi
  CC_BYTES="$(wc -c < "$cc_bin" | tr -d ' ')"

  run_bin "$L/cc.out" "$L/cc.err" "$L/cc-out" "$cc_bin"
  local got=$?
  echo "$got" > "$L/cc.code"

  local matched=false
  if [[ "$got" == "$want" ]]; then
    if [[ "$tid" == "StackTraceMetadata-Stripped" ]]; then
      if [[ -s "$L/aot.out" && -s "$L/cc.out" ]] \
          && ! grep -qvE "^   at ${bin_name}!<BaseAddress>\\+0x[0-9a-f]+$" "$L/cc.out"; then
        matched=true
      fi
    elif cmp -s "$L/aot.out" "$L/cc.out"; then
      matched=true
    fi
  fi
  if [[ "$matched" == true ]]; then
    CAT="PASS"; DETAIL="exit $got"
  elif [[ $got == 124 || $got == 137 ]]; then
    CAT="RUNTIME-CRASH"; DETAIL="timeout after ${T_RUN}s (NativeAOT exit $want)"
  elif [[ $got -ge 128 && $got != "$want" ]]; then
    CAT="RUNTIME-CRASH"; DETAIL="signal $((got - 128)) (exit $got vs NativeAOT $want): $(grep -m1 -v '^\s*$' "$L/cc.err" | cut -c1-140)"
  else
    diff -u --label nativeaot --label csharpc "$L/aot.out" "$L/cc.out" > "$L/diff"
    local dline; dline="$(grep -m1 -E '^[-+][^-+]' "$L/diff" | cut -c1-140)"
    CAT="RUNTIME-DIFF"; DETAIL="exit $got vs NativeAOT $want${dline:+; $dline}"
  fi
  write_result
}
export -f one

filter_ok() {
  [[ ${#FILTERS[@]} == 0 ]] && return 0
  local f; for f in "${FILTERS[@]}"; do [[ "$1" == *"$f"* ]] && return 0; done
  return 1
}

selected="$WORK/selected.tsv"
: > "$selected"
while IFS=$'\t' read -r tid src_rel csproj bin_name native_dir run_env; do
  [[ "$tid" == \#* || -z "$tid" ]] && continue
  filter_ok "$tid" && printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$tid" "$src_rel" "$csproj" "$bin_name" "$native_dir" "$run_env" >> "$selected"
done < "$WORK/tests.tsv"

count="$(wc -l < "$selected" | tr -d ' ')"
echo "running $count NativeAOT runtime tests with -j $JOBS (rid $AOT_RID, work $WORK)"
while IFS=$'\t' read -r tid src_rel csproj bin_name native_dir run_env; do
  printf '%s\0%s\0%s\0%s\0%s\0%s\0' "$tid" "$src_rel" "$csproj" "$bin_name" "$native_dir" "$run_env"
done < "$selected" | xargs -0 -n 6 -P "$JOBS" bash -c 'one "$1" "$2" "$3" "$4" "$5" "$6"; cut -f1,2,4 "$WORK/results/$1.tsv"' _

python3 -I "$HERE/analyze.py" "$WORK" "$HERE/excluded.tsv"
