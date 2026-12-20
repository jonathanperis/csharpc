#!/usr/bin/env bash
# Pack Csharpc.Sdk as a pure cross-platform IL NuGet package (no ReadyToRun images).
#
# Usage:
#   tools/pack-sdk.sh [version] [output-dir]
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ -z ${1:-} ]]; then
  VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/src/Csharpc.Sdk/Csharpc.Sdk.csproj" | head -1)"
else
  VERSION="$1"
fi
if [[ ! $VERSION =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]]; then
  echo "pack-sdk: invalid SemVer version: '$VERSION'" >&2
  exit 2
fi
OUT_DIR="${2:-$ROOT/artifacts/sdk}"
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

echo "pack-sdk: restoring Csharpc (pure IL)"
dotnet restore "$ROOT/src/Csharpc/Csharpc.csproj" -p:CsharpcReadyToRun=false -v:m

echo "pack-sdk: packing Csharpc.Sdk $VERSION into $OUT_DIR"
dotnet pack "$ROOT/src/Csharpc.Sdk/Csharpc.Sdk.csproj" -c Release -o "$OUT_DIR" \
  -p:Version="$VERSION" \
  -p:PackageVersion="$VERSION" \
  -p:CsharpcReadyToRun=false \
  -v:m

NUPKG="$OUT_DIR/Csharpc.Sdk.${VERSION}.nupkg"
test -f "$NUPKG" || { echo "pack-sdk: missing $NUPKG" >&2; ls -la "$OUT_DIR" >&2; exit 1; }
bytes="$(wc -c < "$NUPKG" | tr -d '[:space:]')"
echo "pack-sdk: wrote $NUPKG ($bytes bytes)"
echo "$NUPKG"
