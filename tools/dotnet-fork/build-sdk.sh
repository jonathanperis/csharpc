#!/usr/bin/env bash
# Assemble a patched .NET 11 SDK directory with Microsoft ILCompiler removed and
# csharpc wired behind ordinary `dotnet publish -p:PublishAot=true`.
#
# Usage:
#   tools/dotnet-fork/build-sdk.sh [--source-sdk DIR] [--out DIR] [--no-build]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$ROOT/tests/platform.sh"

SRC_SDK=""
CACHE_ROOT="${XDG_CACHE_HOME:-}"
[[ -n "$CACHE_ROOT" ]] || CACHE_ROOT="$HOME/.cache"
OUT_DIR="$CACHE_ROOT/csharpc/dotnet-fork-sdk"
DO_BUILD=1

while [[ $# -gt 0 ]]; do
  case "$1" in
    --source-sdk) SRC_SDK="$2"; shift ;;
    --out) OUT_DIR="$2"; shift ;;
    --no-build) DO_BUILD=0 ;;
    *) echo "usage: $0 [--source-sdk DIR] [--out DIR] [--no-build]" >&2; exit 2 ;;
  esac
  shift
done

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

win_path() {
  if [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1; then
    cygpath -w "$1"
  else
    printf '%s' "$1"
  fi
}

posix_path() {
  if [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1; then
    cygpath -u "$1"
  else
    printf '%s' "$1"
  fi
}

resolve_source_sdk() {
  if [[ -n "$SRC_SDK" ]]; then
    posix_path "$SRC_SDK"
    return
  fi
  local bin dir
  if command -v dotnet >/dev/null 2>&1; then
    bin="$(command -v dotnet)"
    if command -v readlink >/dev/null 2>&1; then
      bin="$(readlink -f "$bin" 2>/dev/null || printf '%s' "$bin")"
    fi
    dir="$(dirname "$bin")"
    if (cd "$ROOT" && DOTNET_ROOT="$(win_path "$dir")" "$dir/dotnet$EXE_SUFFIX" --version >/dev/null 2>&1); then
      printf '%s' "$dir"
      return
    fi
  fi
  if [[ -n "${DOTNET_ROOT:-}" ]]; then
    dir="$(posix_path "$DOTNET_ROOT")"
    if [[ -x "$dir/dotnet$EXE_SUFFIX" ]] && (cd "$ROOT" && DOTNET_ROOT="$(win_path "$dir")" "$dir/dotnet$EXE_SUFFIX" --version >/dev/null 2>&1); then
      printf '%s' "$dir"
      return
    fi
  fi
  if [[ -x "$HOME/.dotnet11/dotnet$EXE_SUFFIX" ]]; then
    printf '%s' "$HOME/.dotnet11"
    return
  fi
  echo "build-sdk: could not locate a .NET 11 SDK" >&2
  exit 1
}

pick_latest_semver() {
  python3 -c '
import pathlib, sys
root = pathlib.Path(sys.argv[1])
if not root.is_dir():
    sys.exit(0)
def key(p):
    name = p.name
    head, *tail = name.split("-", 1)
    nums = tuple(int(x) if x.isdigit() else 0 for x in head.split("."))
    # Prefer GA (no suffix) over prerelease (-rc, -preview)
    return (nums, 1 if not tail else 0, tail[0] if tail else "")
dirs = [p for p in root.iterdir() if p.is_dir()]
if dirs:
    print(max(dirs, key=key).name)
' "$(win_path "$1")"
}

SRC_SDK="$(cd "$(resolve_source_sdk)" && pwd)"
SRC_DOTNET="$SRC_SDK/dotnet$EXE_SUFFIX"
[[ -x "$SRC_DOTNET" ]] || { echo "build-sdk: missing dotnet binary in $SRC_SDK" >&2; exit 1; }
export DOTNET_ROOT="$(win_path "$SRC_SDK")"

SDK_VER="$(cd "$ROOT" && "$SRC_DOTNET" --version 2>/dev/null | tr -d '\r' || true)"
if [[ -z "$SDK_VER" || ! -d "$SRC_SDK/sdk/$SDK_VER/Sdks/Microsoft.NET.Sdk/targets" ]]; then
  SDK_VER="$(pick_latest_semver "$SRC_SDK/sdk")"
fi
[[ -n "$SDK_VER" && -d "$SRC_SDK/sdk/$SDK_VER/Sdks/Microsoft.NET.Sdk/targets" ]] || {
  echo "build-sdk: could not locate .NET SDK version under $SRC_SDK/sdk" >&2
  exit 1
}

case "$HOST_OS:$TARGET_ARCH" in
  linux:x86-64)   RID=linux-x64 ;;
  linux:arm64)    RID=linux-arm64 ;;
  macos:arm64)    RID=osx-arm64 ;;
  macos:x86-64)   RID=osx-x64 ;;
  windows:*) RID=$WINDOWS_RID ;;
  *) echo "build-sdk: unsupported host $HOST_OS:$TARGET_ARCH" >&2; exit 1 ;;
esac

if [[ $DO_BUILD == 1 ]]; then
  "$SRC_DOTNET" build "$(win_path "$ROOT/src/Csharpc")" -c Release -v quiet -nologo
fi

CSHARPC_OUT="$ROOT/src/Csharpc/bin/Release/net11.0"
[[ -f "$CSHARPC_OUT/csharpc.dll" ]] || { echo "build-sdk: missing $CSHARPC_OUT/csharpc.dll" >&2; exit 1; }

# Determine product version matching the shared framework for PAL shim archives.
FW_VER="$(pick_latest_semver "$SRC_SDK/shared/Microsoft.NETCore.App")"
[[ -n "$FW_VER" ]] || { echo "build-sdk: could not determine shared framework version under $SRC_SDK/shared/Microsoft.NETCore.App" >&2; exit 1; }
NUGET_ROOT="$(posix_path "${NUGET_PACKAGES:-$HOME/.nuget/packages}")"
PAL_CANDIDATE="$NUGET_ROOT/microsoft.netcore.app.runtime.nativeaot.$RID/$FW_VER/runtimes/$RID/native"
if [[ ! -d "$PAL_CANDIDATE" ]]; then
  [[ -f "$ROOT/nuget.config" ]] || { echo "build-sdk: missing repository nuget.config at $ROOT/nuget.config" >&2; exit 1; }
  tmp_restore="$(mktemp -d)"
  cat > "$tmp_restore/restore.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageDownload Include="Microsoft.NETCore.App.Runtime.NativeAOT.$RID" Version="[$FW_VER]" />
  </ItemGroup>
</Project>
XML
  if ! "$SRC_DOTNET" restore "$(win_path "$tmp_restore/restore.csproj")" --configfile "$(win_path "$ROOT/nuget.config")" -v quiet > "$tmp_restore/restore.log" 2>&1; then
    cat "$tmp_restore/restore.log" >&2
    rm -rf "$tmp_restore"
    echo "build-sdk: failed to restore Microsoft.NETCore.App.Runtime.NativeAOT.$RID ($FW_VER) for PAL shim archives" >&2
    exit 1
  fi
  rm -rf "$tmp_restore"
fi
[[ -d "$PAL_CANDIDATE" ]] || { echo "build-sdk: missing NativeAOT PAL archive directory at $PAL_CANDIDATE" >&2; exit 1; }
PAL_SRC="$PAL_CANDIDATE"

[[ -n "$OUT_DIR" && "$OUT_DIR" != "/" && "$OUT_DIR" != "$HOME" ]] || {
  echo "build-sdk: refusing unsafe --out directory '$OUT_DIR'" >&2
  exit 2
}
if [[ -e "$OUT_DIR" ]]; then
  if [[ ! -d "$OUT_DIR" ]]; then
    echo "build-sdk: refusing to remove non-directory '$OUT_DIR'" >&2
    exit 2
  fi
  if [[ -n "$(ls -A "$OUT_DIR" 2>/dev/null)" && ! -f "$OUT_DIR/.csharpc-dotnet-fork-sdk" && ! -d "$OUT_DIR/sdk" ]]; then
    echo "build-sdk: refusing to remove non-empty directory '$OUT_DIR' without .csharpc-dotnet-fork-sdk marker" >&2
    exit 2
  fi
  rm -rf "$OUT_DIR"
fi
mkdir -p "$OUT_DIR/sdk"
: > "$OUT_DIR/.csharpc-dotnet-fork-sdk"

# Keep `dotnet` as a real file so the host resolves sdk/ relative to OUT_DIR rather than readlink(SRC_SDK).
cp -p "$SRC_DOTNET" "$OUT_DIR/dotnet$EXE_SUFFIX"

for entry in "$SRC_SDK"/*; do
  base="$(basename "$entry")"
  [[ "$base" == "dotnet" || "$base" == "dotnet.exe" || "$base" == "sdk" ]] && continue
  if [[ $HOST_OS == windows ]]; then
    cp -a "$entry" "$OUT_DIR/$base"
  else
    ln -s "$entry" "$OUT_DIR/$base"
  fi
done

cp -a "$SRC_SDK/sdk/$SDK_VER" "$OUT_DIR/sdk/$SDK_VER"

OUT_SDK="$OUT_DIR/sdk/$SDK_VER"
mkdir -p "$OUT_SDK/Csharpc"
cp -a "$CSHARPC_OUT/." "$OUT_SDK/Csharpc/"

# Bundle only the static C/C++ PAL shim archives for this RID (never libRuntime.*, System.Private.*, or ilc).
mkdir -p "$OUT_SDK/Csharpc/native/$RID"
if [[ $RID == win-* ]]; then
  required_pal="System.IO.Compression.Native.Aot.lib"
  pal_archives=(
    System.IO.Compression.Native.Aot.lib
    brotlienc.lib brotlidec.lib brotlicommon.lib zlibstatic.lib zstd_static.lib
  )
else
  required_pal="libSystem.IO.Compression.Native.a"
  pal_archives=(
    libSystem.IO.Compression.Native.a
    libbrotlienc.a libbrotlidec.a libbrotlicommon.a libz.a libzstd.a
    libSystem.Native.a libaotminipal.a
    libSystem.Net.Security.Native.a
    libSystem.Security.Cryptography.Native.OpenSsl.a
    libSystem.Security.Cryptography.Native.Apple.a
  )
fi
for archive in "${pal_archives[@]}"; do
  if [[ -f "$PAL_SRC/$archive" ]]; then
    cp -p "$PAL_SRC/$archive" "$OUT_SDK/Csharpc/native/$RID/$archive"
  fi
done
[[ -f "$OUT_SDK/Csharpc/native/$RID/$required_pal" ]] || {
  echo "build-sdk: missing required PAL archive $OUT_SDK/Csharpc/native/$RID/$required_pal" >&2
  exit 1
}

cp -p "$ROOT/src/Csharpc.Sdk/build/Csharpc.Common.targets" \
      "$OUT_SDK/Sdks/Microsoft.NET.Sdk/targets/Csharpc.Common.targets"
cp -p "$ROOT/src/Csharpc.Sdk/build/Csharpc.NativeAot.targets" \
      "$OUT_SDK/Sdks/Microsoft.NET.Sdk/targets/Csharpc.NativeAot.targets"

python3 "$(win_path "$HERE/patch-sdk.py")" "$(win_path "$OUT_SDK")"

if find "$OUT_SDK" \( -iname 'ilc' -o -iname 'ilc.exe' -o -iname 'ILCompiler.Build.Tasks.dll' \) | grep -q .; then
  echo "build-sdk: unexpected ILCompiler artifacts found in $OUT_SDK" >&2
  exit 1
fi

echo "Built patched csharpc dotnet SDK ($SDK_VER, $RID) at $OUT_DIR"
