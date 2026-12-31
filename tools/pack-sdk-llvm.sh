#!/usr/bin/env bash
# Pack the host-side LibLLVM runtime package for Csharpc.Sdk:
#   runtime.<rid>.Csharpc.LibLLVM.<version>.nupkg
#
# Layout (symlink-free for portable Windows/macOS/Linux NuGet extraction):
#   runtimes/<rid>/native/<libLLVM filename>
#   buildTransitive/runtime.<rid>.Csharpc.LibLLVM.props  (guarded by HOST OS + arch)
#   licenses/LLVM-LICENSE.TXT
#   README.md
#
# Usage:
#   tools/pack-sdk-llvm.sh <rid> [version] [output-dir]
#   rid: linux-x64 | linux-arm64 | osx-arm64 | win-x64 | win-arm64
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:?usage: pack-sdk-llvm.sh <rid> [version] [output-dir]}"
if [[ -z ${2:-} ]]; then
  VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/src/Csharpc.Sdk/Csharpc.Sdk.csproj" | head -1)"
else
  VERSION="$2"
fi
if [[ ! $VERSION =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]]; then
  echo "pack-sdk-llvm: invalid SemVer version: '$VERSION'" >&2
  exit 2
fi
OUT_DIR="${3:-$ROOT/artifacts/sdk-llvm}"
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

case "$RID" in
  linux-x64)
    HOST_COND="\$([MSBuild]::IsOSPlatform('Linux')) and '\$([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)' == 'X64'"
    DEFAULT_NAME="libLLVM.so.20.1"
    ;;
  linux-arm64)
    HOST_COND="\$([MSBuild]::IsOSPlatform('Linux')) and '\$([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)' == 'Arm64'"
    DEFAULT_NAME="libLLVM.so.20.1"
    ;;
  osx-arm64)
    HOST_COND="\$([MSBuild]::IsOSPlatform('OSX')) and '\$([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)' == 'Arm64'"
    DEFAULT_NAME="libLLVM.dylib"
    ;;
  win-x64)
    HOST_COND="\$([MSBuild]::IsOSPlatform('Windows')) and '\$([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)' == 'X64'"
    DEFAULT_NAME="libLLVM-20.dll"
    ;;
  win-arm64)
    HOST_COND="\$([MSBuild]::IsOSPlatform('Windows')) and '\$([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)' == 'Arm64'"
    DEFAULT_NAME="libLLVM-20.dll"
    ;;
  *)
    echo "pack-sdk-llvm: unsupported rid '$RID' (expected linux-x64, linux-arm64, osx-arm64, win-x64, win-arm64)" >&2
    exit 2
    ;;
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
  echo "pack-sdk-llvm: libLLVM 20 not found for '$RID'; set CSHARPC_LIBLLVM" >&2
  exit 1
}

LIBLLVM="$(resolve_libllvm)"
base_name="$(basename "$LIBLLVM")"
if [[ $RID == linux-* && ( $base_name == libLLVM.so.20* || $base_name == libLLVM-20.so* || $base_name == libLLVM.so ) ]]; then
  PKG_LIB_NAME="$DEFAULT_NAME"
elif [[ $RID == osx-arm64 && $base_name == libLLVM*.dylib ]]; then
  PKG_LIB_NAME="$DEFAULT_NAME"
elif [[ $RID == win-* && $base_name == libLLVM-20.dll ]]; then
  PKG_LIB_NAME="$DEFAULT_NAME"
else
  PKG_LIB_NAME="$base_name"
fi

PKG_ID="runtime.${RID}.Csharpc.LibLLVM"
STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
mkdir -p "$STAGE/runtimes/${RID}/native" "$STAGE/buildTransitive" "$STAGE/licenses" "$STAGE/package/services/metadata/core-properties" "$STAGE/_rels"

cp -L "$LIBLLVM" "$STAGE/runtimes/${RID}/native/${PKG_LIB_NAME}"
cp "$ROOT/licenses/LLVM-LICENSE.TXT" "$STAGE/licenses/LLVM-LICENSE.TXT"

cat > "$STAGE/README.md" <<EOF
# ${PKG_ID}

Host-side LLVM C API shared library (\`${PKG_LIB_NAME}\`) for \`Csharpc.Sdk\`.
Licensed under Apache-2.0 WITH LLVM-exception (see \`licenses/LLVM-LICENSE.TXT\`).

Its \`buildTransitive/${PKG_ID}.props\` sets \`CsharpcBundledLibLLVM\` strictly when the build host matches \`${RID}\`, so cross-compilation keeps using the host's native libLLVM.
EOF

# Guard strictly by host OS and host process architecture (never target RuntimeIdentifier).
cat > "$STAGE/buildTransitive/${PKG_ID}.props" <<EOF
<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <PropertyGroup Condition="${HOST_COND}">
    <CsharpcBundledLibLLVM Condition="'\$(CsharpcBundledLibLLVM)' == ''">\$(MSBuildThisFileDirectory)../runtimes/${RID}/native/${PKG_LIB_NAME}</CsharpcBundledLibLLVM>
  </PropertyGroup>
</Project>
EOF

cat > "$STAGE/${PKG_ID}.nuspec" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>${PKG_ID}</id>
    <version>${VERSION}</version>
    <authors>csharpc contributors</authors>
    <description>Host-side LLVM C API shared library (${RID}) used by Csharpc.Sdk.</description>
    <projectUrl>https://github.com/jonathanperis/csharpc</projectUrl>
    <license type="expression">Apache-2.0 WITH LLVM-exception</license>
    <licenseUrl>https://licenses.nuget.org/Apache-2.0%20WITH%20LLVM-exception</licenseUrl>
    <repository type="git" url="https://github.com/jonathanperis/csharpc" />
    <readme>README.md</readme>
  </metadata>
</package>
EOF

cat > "$STAGE/[Content_Types].xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
  <Default Extension="psmdcp" ContentType="application/vnd.openxmlformats-package.core-properties+xml" />
  <Default Extension="props" ContentType="application/xml" />
  <Default Extension="md" ContentType="text/markdown" />
  <Default Extension="TXT" ContentType="text/plain" />
  <Default Extension="nuspec" ContentType="application/octet" />
  <Default Extension="1" ContentType="application/octet" />
  <Default Extension="so" ContentType="application/octet" />
  <Default Extension="dylib" ContentType="application/octet" />
  <Default Extension="dll" ContentType="application/octet" />
</Types>
EOF

cat > "$STAGE/_rels/.rels" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/${PKG_ID}.nuspec" Id="R1" />
  <Relationship Type="http://schemas.microsoft.com/packaging/2011/10/metadata/core-properties" Target="/package/services/metadata/core-properties/core.psmdcp" Id="R2" />
</Relationships>
EOF

cat > "$STAGE/package/services/metadata/core-properties/core.psmdcp" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<coreProperties xmlns="http://schemas.openxmlformats.org/package/2006/metadata/core-properties">
  <id>${PKG_ID}</id>
  <version>${VERSION}</version>
  <authors>csharpc contributors</authors>
  <description>Host-side LLVM C API shared library (${RID}) used by Csharpc.Sdk</description>
</coreProperties>
EOF

NUPKG="$OUT_DIR/${PKG_ID}.${VERSION}.nupkg"
rm -f "$NUPKG"

if command -v python3 >/dev/null 2>&1; then
  python3 - "$STAGE" "$NUPKG" <<'PY'
import os, sys, zipfile
stage, out_path = sys.argv[1], sys.argv[2]
epoch = int(os.environ.get("SOURCE_DATE_EPOCH", "1704067200"))
import time
dt = time.gmtime(epoch)[:6]
entries = []
for dirpath, _, filenames in os.walk(stage):
    for fn in filenames:
        full = os.path.join(dirpath, fn)
        rel = os.path.relpath(full, stage).replace(os.sep, "/")
        entries.append((rel, full))
entries.sort()
with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for rel, full in entries:
        zi = zipfile.ZipInfo(rel, date_time=dt)
        zi.compress_type = zipfile.ZIP_DEFLATED
        zi.external_attr = 0o644 << 16
        with open(full, "rb") as f:
            zf.writestr(zi, f.read())
PY
elif command -v zip >/dev/null 2>&1; then
  (cd "$STAGE" && zip -qr "$NUPKG" .)
else
  (cd "$STAGE" && tar --format zip -cf "$NUPKG" .)
fi

test -f "$NUPKG" || { echo "pack-sdk-llvm: failed to write $NUPKG" >&2; exit 1; }
echo "pack-sdk-llvm: wrote $NUPKG ($(wc -c < "$NUPKG" | tr -d '[:space:]') bytes, lib=${PKG_LIB_NAME})"
echo "$NUPKG"
