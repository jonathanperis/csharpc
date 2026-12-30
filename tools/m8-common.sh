#!/usr/bin/env bash
# Shared host/timeout/path helpers for tools/m8-aot-suite/run.sh and tools/m8-libs-aot-suite/run.sh.

m8_detect_aot_rid() {
  case "$(uname -s)-$(uname -m)" in
    Linux-x86_64)  printf '%s' linux-x64 ;;
    Linux-aarch64) printf '%s' linux-arm64 ;;
    Darwin-arm64)  printf '%s' osx-arm64 ;;
    Darwin-x86_64) printf '%s' osx-x64 ;;
    *) case "$("${DOTNET:-dotnet}" --info)" in *win-arm64*) printf '%s' win-arm64 ;; *) printf '%s' win-x64 ;; esac ;;
  esac
}

win_path() {
  if [[ "$AOT_RID" == win-* ]]; then cygpath -w "$1"; else printf '%s' "$1"; fi
}
export -f win_path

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

m8_canon_path() {
  python3 -I -c 'import os, sys; print(os.path.realpath(sys.argv[1]))' "$1"
}
export -f m8_canon_path

m8_require_safe_dir() { # label path [repo_root]
  local label="$1" path="$2" repo_root="${3:-}"
  local real home_real tmp_real root_real
  [[ -n "$path" && "$path" != "." && "$path" != ".." ]] || {
    echo "$label: refusing unsafe directory '$path'" >&2
    exit 2
  }
  real="$(m8_canon_path "$path")"
  home_real="$(m8_canon_path "${HOME:-/}")"
  tmp_real="$(m8_canon_path /tmp)"
  [[ -n "$real" && "$real" != "/" && "$real" != "$home_real" && "$real" != "/tmp" && "$real" != "$tmp_real" ]] || {
    echo "$label: refusing unsafe directory '$path' (resolves to '$real')" >&2
    exit 2
  }
  if [[ -n "$repo_root" ]]; then
    root_real="$(m8_canon_path "$repo_root")"
    [[ "$real" != "$root_real" ]] || {
      echo "$label: refusing unsafe directory '$path' (resolves to repo root '$root_real')" >&2
      exit 2
    }
  fi
}
export -f m8_require_safe_dir

m8_require_safe_id() { # label id
  local label="$1" id="$2"
  [[ -n "$id" && "$id" != "." && "$id" != ".." && "$id" != */* && "$id" != *\\* && "$id" != *..* ]] || {
    echo "$label: refusing unsafe id '$id'" >&2
    return 1
  }
}
export -f m8_require_safe_id

m8_init_common_env() { # suite_name
  local suite="$1"
  export DOTNET="${DOTNET:-dotnet}"
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 NuGetAudit=false
  export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1
  export TFM="${TFM:-net11.0}"
  export T_AOT_PUBLISH="${T_AOT_PUBLISH:-300}"
  export T_CC_PUBLISH="${T_CC_PUBLISH:-300}"
  export T_RUN="${T_RUN:-45}"
  export ROOT HERE SRC_DIR WORK

  AOT_RID="$(m8_detect_aot_rid)"
  export AOT_RID

  TIMEOUT_BIN=""
  command -v timeout > /dev/null 2>&1 && TIMEOUT_BIN=timeout
  [[ -z "$TIMEOUT_BIN" ]] && command -v gtimeout > /dev/null 2>&1 && TIMEOUT_BIN=gtimeout
  export TIMEOUT_BIN

  export CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
  export TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets"
  export CSHARPC_DLL_MSBUILD="$(win_path "$CSHARPC_DLL")"
  export TARGETS_MSBUILD="$(win_path "$TARGETS")"
  export NONEXISTENT_ILC="/nonexistent-ilc-check"
  [[ "$AOT_RID" == win-* ]] && export NONEXISTENT_ILC='C:\nonexistent-ilc-check'
  export FORK_DOTNET FORK_DOTNET_ROOT=""
  if [[ -n "$FORK_DOTNET" ]]; then
    FORK_DOTNET="$(cd "$(dirname "$FORK_DOTNET")" && pwd)/$(basename "$FORK_DOTNET")"
    [[ -x "$FORK_DOTNET" ]] || { echo "$suite: missing fork dotnet binary at $FORK_DOTNET" >&2; exit 2; }
    FORK_DOTNET_ROOT="$(win_path "$(dirname "$FORK_DOTNET")")"
  fi
}
