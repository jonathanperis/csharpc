#!/usr/bin/env bash
# Sparsely fetches dotnet/runtime's src/tests/nativeaot at a pinned release commit
# into /tmp/m8-aot-suite-src (never inside the repository). Nothing from upstream is executed here.
#
#   tools/m8-aot-suite/fetch.sh [SRC_DIR]
set -euo pipefail

SRC_DIR="${1:-/tmp/m8-aot-suite-src}"
REPO_URL="https://github.com/dotnet/runtime.git"
RUNTIME_TAG="v11.0.0"
RUNTIME_SHA="deae2e32bf0e018e09d64597b7c59b62b73bb3ce"
SPARSE_PATH="src/tests/nativeaot"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
# shellcheck source=../m8-common.sh
source "$ROOT/tools/m8-common.sh"

if [[ -f "$SRC_DIR/.sha" && "$(cat "$SRC_DIR/.sha")" == "$RUNTIME_SHA" && -d "$SRC_DIR/$SPARSE_PATH/SmokeTests" && -d "$SRC_DIR/$SPARSE_PATH/StartupHook" ]]; then
  echo "dotnet/runtime@$RUNTIME_SHA ($RUNTIME_TAG) already present at $SRC_DIR"
  exit 0
fi

m8_require_safe_dir "m8-aot-suite/fetch" "$SRC_DIR" "$ROOT"
rm -rf "$SRC_DIR"
echo "fetching dotnet/runtime@$RUNTIME_SHA ($RUNTIME_TAG, sparse: $SPARSE_PATH) -> $SRC_DIR"
git clone --filter=blob:none --no-checkout --depth=1 --branch "$RUNTIME_TAG" "$REPO_URL" "$SRC_DIR"
(
  cd "$SRC_DIR"
  git sparse-checkout init --cone
  git sparse-checkout set "$SPARSE_PATH"
  git checkout -q "$RUNTIME_SHA"
  actual="$(git rev-parse HEAD)"
  if [[ "$actual" != "$RUNTIME_SHA" ]]; then
    echo "error: expected commit $RUNTIME_SHA, got $actual" >&2
    exit 1
  fi
)
printf '%s\n' "$RUNTIME_SHA" > "$SRC_DIR/.sha"
