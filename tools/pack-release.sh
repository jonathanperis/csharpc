#!/usr/bin/env bash
# Build a platform release of csharpc: NativeAOT RID tool package + matching archive.
# The archive and the `csharpc.<rid>.*.nupkg` carry the same layout (binary, corelib/,
# runtime/, lib/libLLVM, ref/net11.0 and shared/Microsoft.NETCore.App/<version>: the reference
# assemblies to bind against and the framework IL to compile from, so no .NET install is
# needed). The pointer package (`csharpc.*.nupkg`) is built separately
# once all RID packages exist (tools/pack-tool-pointer.sh).
#
# Usage:
#   tools/pack-release.sh <rid> [output-dir]
#   rid: linux-x64 | linux-arm64 | osx-arm64 | win-x64 | win-arm64
#
# Env: CSHARPC_VERSION (default: Version from the csproj), CSHARPC_LIBLLVM (required if
# not discoverable on this host).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:?usage: pack-release.sh <rid> [output-dir]}"
OUT_ROOT="${2:-$ROOT/artifacts/release}"
mkdir -p "$OUT_ROOT"
OUT_ROOT="$(cd "$OUT_ROOT" && pwd)"
ARCHIVE_DIR="$OUT_ROOT"
NUPKG_DIR="$OUT_ROOT/nupkg"
if [[ -z ${CSHARPC_VERSION:-} ]]; then
  VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/src/Csharpc/Csharpc.csproj" | head -1)"
else
  VERSION="$CSHARPC_VERSION"
fi
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]]; then
  echo "pack-release: invalid version '$VERSION' (expected SemVer)" >&2
  exit 2
fi
bytes_of() { wc -c < "$1" | tr -d '[:space:]'; }
dir_bytes() { LC_ALL=C find "$1" -type f -exec wc -c {} + 2>/dev/null | LC_ALL=C awk '!(NF == 2 && $2 == "total") { s += $1 } END { printf "%.0f\n", s + 0 }'; }
write_sha256() {
  local target="$1"
  local base
  base="$(basename "$target")"
  local digest=""
  if command -v sha256sum >/dev/null 2>&1; then
    digest="$(sha256sum "$target" | awk '{print $1}')"
  elif command -v shasum >/dev/null 2>&1; then
    digest="$(shasum -a 256 "$target" | awk '{print $1}')"
  elif command -v python3 >/dev/null 2>&1; then
    digest="$(python3 -c 'import hashlib,sys; h=hashlib.sha256(); f=open(sys.argv[1],"rb"); [h.update(c) for c in iter(lambda:f.read(1048576),b"")]; print(h.hexdigest())' "$target")"
  else
    echo "pack-release: need sha256sum, shasum, or python3 to emit checksums" >&2
    exit 1
  fi
  printf '%s  %s\n' "$digest" "$base" > "${target}.sha256"
}

case "$RID" in
  linux-x64|linux-arm64|osx-arm64|win-x64|win-arm64) ;;
  *) echo "unsupported rid: $RID" >&2; exit 2 ;;
esac

resolve_libllvm() {
  if [[ -n ${CSHARPC_LIBLLVM:-} && -e ${CSHARPC_LIBLLVM} ]]; then
    printf '%s' "$CSHARPC_LIBLLVM"
    return
  fi
  case "$RID" in
    linux-*)
      for candidate in \
        /usr/lib/llvm-20/lib/libLLVM.so.20.1 \
        /usr/lib/llvm-20/lib/libLLVM.so \
        /usr/lib/*/libLLVM.so.20.1 \
        /usr/lib/libLLVM.so.20.1; do
        if [[ -e $candidate ]]; then printf '%s' "$candidate"; return; fi
      done
      ;;
    osx-arm64)
      local brew_prefix
      brew_prefix="$(brew --prefix llvm@20 2>/dev/null || true)"
      if [[ -n $brew_prefix && -e $brew_prefix/lib/libLLVM.dylib ]]; then
        printf '%s' "$brew_prefix/lib/libLLVM.dylib"
        return
      fi
      ;;
    win-*)
      local clang_bin bin_dir
      clang_bin="$(command -v clang || true)"
      if [[ -n $clang_bin ]]; then
        bin_dir="$(cd "$(dirname "$clang_bin")" && pwd)"
        if [[ -e $bin_dir/libLLVM-20.dll ]]; then printf '%s' "$bin_dir/libLLVM-20.dll"; return; fi
      fi
      ;;
  esac
  echo "pack-release: libLLVM 20 not found; set CSHARPC_LIBLLVM" >&2
  exit 1
}

LIBLLVM="$(resolve_libllvm)"
export CSHARPC_LIBLLVM="$LIBLLVM"
mkdir -p "$ARCHIVE_DIR" "$NUPKG_DIR"

# Microsoft.NETCore.App.Ref (net11.0): NativeAOT csharpc has no TRUSTED_PLATFORM_ASSEMBLIES
# list, so binding needs these DLLs next to the binary when no SDK is installed.
resolve_ref_pack() {
  local root="${DOTNET_ROOT:-}"
  if [[ -z $root ]]; then
    local dotnet_bin
    dotnet_bin="$(command -v dotnet)"
    dotnet_bin="$(readlink -f "$dotnet_bin" 2>/dev/null || printf '%s' "$dotnet_bin")"
    root="$(dirname "$dotnet_bin")"
  fi
  local pack_root="$root/packs/Microsoft.NETCore.App.Ref"
  if [[ ! -d $pack_root ]]; then
    echo "pack-release: missing $pack_root (need the .NET 11 SDK to pack)" >&2
    exit 1
  fi
  local best=""
  best="$(
    for d in "$pack_root"/*; do
      [[ -d $d/ref/net11.0 ]] || continue
      printf '%s\t%s\n' "${d##*/}" "$d"
    done | awk -F $'\t' '
      {
        ver = $1; path = $2
        dash = index(ver, "-")
        core = dash ? substr(ver, 1, dash - 1) : ver
        pre = dash ? substr(ver, dash + 1) : ""
        stable = dash ? 0 : 1
        split(core, c, ".")
        pre_key = ""
        if (pre != "") {
          m = split(pre, p, ".")
          for (i = 1; i <= m; i++) {
            seg = (p[i] ~ /^[0-9]+$/) ? sprintf("%012d", p[i] + 0) : p[i]
            pre_key = (i == 1 ? seg : pre_key "." seg)
          }
        }
        printf "%012d.%012d.%012d.%d.%s\t%s\n", c[1] + 0, c[2] + 0, c[3] + 0, stable, pre_key, path
      }
    ' | LC_ALL=C sort -t $'\t' -k1,1 | tail -n 1 | cut -f2-
  )"
  if [[ -z $best ]]; then
    echo "pack-release: no net11.0 reference pack under $pack_root" >&2
    exit 1
  fi
  printf '%s' "$best/ref/net11.0"
}
REF_PACK="$(resolve_ref_pack)"
echo "pack-release: reference pack=$REF_PACK"

PUBLISH_DEFAULT="$ROOT/src/Csharpc/bin/Release/net11.0/${RID}/publish"
rm -rf "$PUBLISH_DEFAULT"

echo "pack-release: packing NativeAOT RID tool for $RID (version $VERSION)"
echo "pack-release: libLLVM=$LIBLLVM"
# Pack (not bare publish): produces csharpc.$RID.$VERSION.nupkg with corelib/, runtime/, lib/.
dotnet pack "$ROOT/src/Csharpc" -c Release -r "$RID" -o "$NUPKG_DIR" \
  -p:PublishAot=true \
  -p:CsharpcPackRidTools=true \
  -p:CsharpcBundleLibLLVM=true \
  -p:CsharpcBundleRefPack="$REF_PACK" \
  -p:CsharpcBundleSharedFramework=true \
  -p:Version="$VERSION" \
  -p:PackageVersion="$VERSION" \
  -p:CsharpcLibLLVM="$LIBLLVM" \
  -v:m

NUPKG="$NUPKG_DIR/csharpc.${RID}.${VERSION}.nupkg"
test -f "$NUPKG" || { echo "pack-release: missing $NUPKG" >&2; ls -la "$NUPKG_DIR" >&2; exit 1; }

# Materialize the same layout as a release archive from the publish directory the pack used.
PUBLISH="$ROOT/src/Csharpc/bin/Release/net11.0/${RID}/publish"
if [[ ! -d $PUBLISH ]]; then
  # Fallback: extract the nupkg's tools payload.
  PUBLISH="$OUT_ROOT/staging-$RID"
  rm -rf "$PUBLISH"
  mkdir -p "$PUBLISH"
  rm -rf "$OUT_ROOT/nupkg-extract-$RID"
  if command -v unzip >/dev/null 2>&1; then
    unzip -q -o "$NUPKG" "tools/*" -d "$OUT_ROOT/nupkg-extract-$RID"
  elif command -v 7z >/dev/null 2>&1; then
    nupkg_src="$NUPKG"
    nupkg_extract="$OUT_ROOT/nupkg-extract-$RID"
    if command -v cygpath >/dev/null 2>&1; then
      nupkg_src="$(cygpath -w "$nupkg_src")"
      nupkg_extract="$(cygpath -w "$nupkg_extract")"
    fi
    7z x -y -bd "$nupkg_src" "-o$nupkg_extract" >/dev/null
  else
    nupkg_src="$NUPKG"
    nupkg_extract="$OUT_ROOT/nupkg-extract-$RID"
    if command -v cygpath >/dev/null 2>&1; then
      nupkg_src="$(cygpath -w "$nupkg_src")"
      nupkg_extract="$(cygpath -w "$nupkg_extract")"
    fi
    CSHARPC_ZIP_SRC="$nupkg_src" CSHARPC_ZIP_DST="$nupkg_extract" \
      pwsh -NoProfile -Command 'Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::ExtractToDirectory($env:CSHARPC_ZIP_SRC, $env:CSHARPC_ZIP_DST)'
  fi
  # tools/any/<rid>/...
  src="$(find "$OUT_ROOT/nupkg-extract-$RID/tools" -type d -name "$RID" | head -1)"
  [[ -n "$src" && -d "$src" ]] || { echo "pack-release: missing $RID directory in $NUPKG" >&2; exit 1; }
  cp -a "$src"/. "$PUBLISH"/
fi

# Ensure lib alias + license (MSBuild copies the primary libLLVM file).
mkdir -p "$PUBLISH/lib"
case "$RID" in
  linux-*)
    if [[ ! -e $PUBLISH/lib/libLLVM.so.20.1 ]]; then
      cp -L "$LIBLLVM" "$PUBLISH/lib/libLLVM.so.20.1"
    fi
    ln -sfn libLLVM.so.20.1 "$PUBLISH/lib/libLLVM-20.so"
    ;;
  osx-arm64)
    if [[ ! -e $PUBLISH/lib/libLLVM.dylib ]]; then
      cp -L "$LIBLLVM" "$PUBLISH/lib/libLLVM.dylib"
    fi
    ;;
  win-*)
    if [[ ! -e $PUBLISH/lib/libLLVM-20.dll ]]; then
      cp -L "$LIBLLVM" "$PUBLISH/lib/libLLVM-20.dll"
    fi
    ;;
esac
# License texts travel with the binaries (the csproj's CsharpcFinishLibLLVM copies them too; the
# archive must have them even when that target didn't run).
mkdir -p "$PUBLISH/licenses"
cp "$ROOT"/licenses/*.TXT "$ROOT/LICENSE" "$ROOT/THIRD-PARTY-NOTICES.md" "$PUBLISH/licenses/"
cp "$ROOT/licenses/LLVM-LICENSE.TXT" "$PUBLISH/lib/"
rm -f "$PUBLISH/lib/LLVM-LICENSE.txt"
mkdir -p "$PUBLISH/tools/gdb" "$PUBLISH/tools/lldb"
test -f "$PUBLISH/tools/csharpc_pretty_common.py" || cp "$ROOT/tools/csharpc_pretty_common.py" "$PUBLISH/tools/csharpc_pretty_common.py"
test -f "$PUBLISH/tools/gdb/csharpc.py" || cp "$ROOT/tools/gdb/csharpc.py" "$PUBLISH/tools/gdb/csharpc.py"
test -f "$PUBLISH/tools/lldb/csharpc.py" || cp "$ROOT/tools/lldb/csharpc.py" "$PUBLISH/tools/lldb/csharpc.py"
find "$PUBLISH" -type f \( -name '*.dbg' -o -name '*.pdb' \) -delete

test -d "$PUBLISH/corelib" || { echo "pack-release: missing corelib/ in publish output" >&2; exit 1; }
test -d "$PUBLISH/runtime" || { echo "pack-release: missing runtime/ in publish output" >&2; exit 1; }
test -f "$PUBLISH/tools/csharpc_pretty_common.py" || { echo "pack-release: missing tools/csharpc_pretty_common.py in publish output" >&2; exit 1; }
test -f "$PUBLISH/tools/gdb/csharpc.py" || { echo "pack-release: missing tools/gdb/csharpc.py in publish output" >&2; exit 1; }
test -f "$PUBLISH/tools/lldb/csharpc.py" || { echo "pack-release: missing tools/lldb/csharpc.py in publish output" >&2; exit 1; }
# The framework IL that Linq, Json, Regex ... are compiled from (#375): without it the bundle can't compile them where .NET isn't installed.
compgen -G "$PUBLISH/shared/Microsoft.NETCore.App/11.*/System.Private.CoreLib.dll" > /dev/null \
  || { echo "pack-release: missing shared/Microsoft.NETCore.App/<version>/ in publish output" >&2; exit 1; }
if [[ $RID == win-* ]]; then
  test -f "$PUBLISH/csharpc.exe" || { echo "pack-release: missing csharpc.exe" >&2; exit 1; }
else
  test -f "$PUBLISH/csharpc" || { echo "pack-release: missing csharpc" >&2; exit 1; }
fi

NAME="csharpc-${VERSION}-${RID}"
BUNDLE="$OUT_ROOT/$NAME"
rm -rf "$BUNDLE"
mkdir -p "$BUNDLE"
cp -a "$PUBLISH"/. "$BUNDLE"/

if [[ $RID == win-* ]]; then
  ARCHIVE="$ARCHIVE_DIR/${NAME}.zip"
  rm -f "$ARCHIVE"
  # Prefer Info-ZIP or Python: Compress-Archive stores backslash separators, which Info-ZIP
  # unzip (Git Bash) treats as literal characters and exits 1 on the warning.
  if command -v zip >/dev/null 2>&1; then
    (cd "$OUT_ROOT" && zip -qr "$ARCHIVE" "$NAME")
  else
    python="${PYTHON:-}"
    if [[ -z $python ]]; then
      for candidate in python3 python py; do
        if command -v "$candidate" >/dev/null 2>&1; then python=$candidate; break; fi
      done
    fi
    if [[ -n $python ]]; then
      "$python" - "$OUT_ROOT" "$NAME" "$ARCHIVE" <<'PY'
import os, sys, zipfile
out_root, name, archive = sys.argv[1], sys.argv[2], sys.argv[3]
root = os.path.join(out_root, name)
with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for dirpath, _, filenames in os.walk(root):
        for filename in filenames:
            path = os.path.join(dirpath, filename)
            # Always forward slashes in the zip (portable across unzip implementations).
            arcname = os.path.relpath(path, out_root).replace(os.sep, "/")
            zf.write(path, arcname)
PY
    elif command -v tar >/dev/null 2>&1; then
      (cd "$OUT_ROOT" && tar -a -cf "$(basename "$ARCHIVE")" "$NAME")
    else
      echo "pack-release: need zip, python, or tar to build the Windows archive" >&2
      exit 1
    fi
  fi
else
  ARCHIVE="$ARCHIVE_DIR/${NAME}.tar.gz"
  rm -f "$ARCHIVE"
  if tar --version 2>/dev/null | grep -q 'GNU tar'; then
    tar -C "$OUT_ROOT" --sort=name --owner=0 --group=0 --numeric-owner \
      --mtime="@${SOURCE_DATE_EPOCH:-0}" -cf - "$NAME" | gzip -n > "$ARCHIVE"
  else
    tar -C "$OUT_ROOT" -czf "$ARCHIVE" "$NAME"
  fi
fi

write_sha256 "$ARCHIVE"
write_sha256 "$NUPKG"
# Maintain a sorted combined SHA256SUMS matching release.yml alongside per-artifact .sha256 files.
update_sha256sums() {
  local sums="$ARCHIVE_DIR/SHA256SUMS"
  local tmp="${sums}.tmp.$$"
  {
    if [[ -f "$sums" ]]; then
      local skip_a skip_n
      skip_a="$(basename "$ARCHIVE")"
      skip_n="$(basename "$NUPKG")"
      awk -v a="$skip_a" -v n="$skip_n" '$2 != a && $2 != n' "$sums"
    fi
    cat "${ARCHIVE}.sha256" "${NUPKG}.sha256"
  } | LC_ALL=C sort -k2,2 > "$tmp"
  mv "$tmp" "$sums"
}
update_sha256sums

{
  echo "rid=$RID"
  echo "version=$VERSION"
  echo "archive=$(basename "$ARCHIVE")"
  echo "archive_bytes=$(bytes_of "$ARCHIVE")"
  echo "nupkg=$(basename "$NUPKG")"
  echo "nupkg_bytes=$(bytes_of "$NUPKG")"
  if [[ $RID == win-* ]]; then
    echo "binary_bytes=$(bytes_of "$BUNDLE/csharpc.exe")"
  else
    echo "binary_bytes=$(bytes_of "$BUNDLE/csharpc")"
  fi
  echo "libllvm_bytes=$(dir_bytes "$BUNDLE/lib")"
  echo "bundle_bytes=$(dir_bytes "$BUNDLE")"
} | tee "$ARCHIVE_DIR/${NAME}.sizes.txt"

echo "pack-release: wrote $ARCHIVE"
echo "pack-release: wrote ${ARCHIVE}.sha256"
echo "pack-release: wrote $NUPKG"
echo "pack-release: wrote ${NUPKG}.sha256"
echo "pack-release: updated $ARCHIVE_DIR/SHA256SUMS"
echo "$ARCHIVE"
