#!/usr/bin/env bash
# Cuts the part of System.Private.CoreLib's IL that the given types need into a slice assembly (issue #191 part B, docs/21-ownership.md).
#
#   tools/il-first/slicer/slice.sh <out.dll> <root type[,root type]> [analyze] [slicer args]
#
# Root types are CoreLib metadata names with '!' for the backtick: 'System.Collections.Generic.List!1'. The result is the assembly
# <out.dll> and <out>.map; use them with
#
#   CSHARPC_UPSTREAM_MAP=<out>.map csharpc -r <out.dll> app.cs -o app
#
# Contract choices the spike made for List, Dictionary, HashSet and StringBuilder (all explicit below):
#   --replace  SR.InternalGetResourceString goes to csharpc's own lookup; every reached SR getter carries its text as a literal
#   --redirect the internal string-comparer family (Marvin, OrdinalIgnoreCase casing over ICU) is csharpc's own type of the same shape
#              (corelib/UpstreamSupport.cs); ArraySortHelper<T> comes from the framework's IL (issue #224: its
#              RuntimeTypeHandle.CreateInstanceForAnotherGenericParameter is expanded at compile time)
#   --stop     the Interop.Sys / Interop.Globalization imports stay outside (libSystem.Native shims, other agents' work)
# Needs Mono.Cecil from the ILLink tasks package the SDK restores (~/.nuget/packages/microsoft.net.illink.tasks/<sdk version>).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
export PATH="$HOME/.dotnet11:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
bin="${SLICER_BIN:-${XDG_CACHE_HOME:-$HOME/.cache}/csharpc/slicer}"
if [[ -L "$bin" ]]; then
  echo "slice.sh: refusing symlink cache path '$bin'" >&2
  exit 1
fi
mkdir -p -m 0700 "$(dirname "$bin")"
if [[ ! -d "$bin" ]]; then
  mkdir -m 0700 "$bin"
fi
chmod 0700 "$bin" 2>/dev/null || true
if [[ ! -O "$bin" ]]; then
  echo "slice.sh: cache directory '$bin' is not owned by current user" >&2
  exit 1
fi

slicer_stamp="$(
  {
    dotnet --version 2>/dev/null || echo unknown
    for src in "$here"/*.cs "$here"/*.csproj; do
      [[ -f "$src" ]] || continue
      if command -v sha256sum >/dev/null 2>&1; then sha256sum "$src"; else shasum -a 256 "$src"; fi
    done
  } | { if command -v sha256sum >/dev/null 2>&1; then sha256sum; else shasum -a 256; fi; } | awk '{print $1}'
)"

need_build=0
if [[ ! -f "$bin/Slicer.dll" || ! -f "$bin/.stamp" || "$(cat "$bin/.stamp" 2>/dev/null || true)" != "$slicer_stamp" ]]; then
  need_build=1
fi
if [[ "$need_build" -ne 0 ]]; then
  lockdir="${bin}.lock"
  if command -v flock >/dev/null 2>&1; then
    exec 9>"${bin}.flock"
    flock 9
  else
    while ! mkdir "$lockdir" 2>/dev/null; do sleep 0.1; done
    trap 'rmdir "$lockdir" 2>/dev/null || true' EXIT
  fi
  if [[ ! -f "$bin/Slicer.dll" || ! -f "$bin/.stamp" || "$(cat "$bin/.stamp" 2>/dev/null || true)" != "$slicer_stamp" ]]; then
    stage="$(mktemp -d "${bin}.tmp.XXXXXX")"
    trap 'rm -rf "$stage"; rmdir "$lockdir" 2>/dev/null || true' EXIT
    dotnet build "$here" -c Release -o "$stage" > /dev/null
    printf '%s\n' "$slicer_stamp" > "$stage/.stamp"
    # Swap contents atomically within the same parent filesystem.
    old="${bin}.old.$$"
    mv "$bin" "$old"
    if ! mv "$stage" "$bin"; then
      mv "$old" "$bin" 2>/dev/null || true
      exit 1
    fi
    chmod 0700 "$bin"
    rm -rf "$old"
    trap 'rmdir "$lockdir" 2>/dev/null || true' EXIT
  fi
  if command -v flock >/dev/null 2>&1; then
    exec 9>&-
  else
    rmdir "$lockdir" 2>/dev/null || true
    trap - EXIT
  fi
fi
out="$1"; roots="$2"; shift 2
mode=emit
if [ "${1:-}" = analyze ]; then mode=analyze; shift; fi
# The contract choices live in the slicer's "csharpc" profile (shared with the build, src/Csharpc/Csharpc.csproj).
exec dotnet "$bin/Slicer.dll" "$mode" --roots "$roots" --profile csharpc --out "$out" "$@"
