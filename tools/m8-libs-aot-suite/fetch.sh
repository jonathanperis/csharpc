#!/usr/bin/env bash
# Sparsely fetches dotnet/runtime's src/libraries/**/TrimmingTests at the pinned v11.0.0 commit
# into /tmp/m8-libs-aot-suite-src (never inside the repository). Nothing from upstream is executed here.
#
#   tools/m8-libs-aot-suite/fetch.sh [SRC_DIR]
set -euo pipefail

SRC_DIR="${1:-/tmp/m8-libs-aot-suite-src}"
REPO_URL="https://github.com/dotnet/runtime.git"
RUNTIME_TAG="v11.0.0"
RUNTIME_SHA="deae2e32bf0e018e09d64597b7c59b62b73bb3ce"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
# shellcheck source=../m8-common.sh
source "$ROOT/tools/m8-common.sh"

SPARSE_DIRS=(
  src/libraries/Microsoft.Extensions.Caching.Abstractions/tests/TrimmingTests
  src/libraries/Microsoft.Extensions.DependencyInjection/tests/TrimmingTests
  src/libraries/Microsoft.Extensions.Hosting/tests/TrimmingTests
  src/libraries/Microsoft.Extensions.Http/tests/TrimmingTests
  src/libraries/Microsoft.Extensions.Logging.Console/tests/TrimmingTests
  src/libraries/Microsoft.Extensions.Options/tests/TrimmingTests
  src/libraries/System.ComponentModel.Primitives/tests/TrimmingTests
  src/libraries/System.ComponentModel.TypeConverter/tests/TrimmingTests
  src/libraries/System.Data.Common/tests/TrimmingTests
  src/libraries/System.Diagnostics.DiagnosticSource/tests/TrimmingTests
  src/libraries/System.Diagnostics.Tracing/tests/TrimmingTests
  src/libraries/System.Linq.Expressions/tests/TrimmingTests
  src/libraries/System.Linq.Queryable/tests/TrimmingTests
  src/libraries/System.Net.Http/tests/TrimmingTests
  src/libraries/System.Net.HttpListener/tests/TrimmingTests
  src/libraries/System.ObjectModel/tests/TrimmingTests
  src/libraries/System.Private.Xml.Linq/tests/TrimmingTests
  src/libraries/System.Private.Xml/tests/TrimmingTests
  src/libraries/System.Reflection.DispatchProxy/tests/TrimmingTests
  src/libraries/System.Runtime.InteropServices/tests/TrimmingTests
  src/libraries/System.Runtime.Serialization.Xml/tests/TrimmingTests
  src/libraries/System.Runtime/tests/System.Runtime.Tests/TrimmingTests
  src/libraries/System.Security.Cryptography.Csp/tests/TrimmingTests
  src/libraries/System.Security.Cryptography/tests/TrimmingTests
  src/libraries/System.Text.Json/tests/System.Text.Json.Tests/TrimmingTests
)

if [[ -f "$SRC_DIR/.sha" && "$(cat "$SRC_DIR/.sha")" == "$RUNTIME_SHA" && -d "$SRC_DIR/src/libraries/System.Runtime/tests/System.Runtime.Tests/TrimmingTests" ]]; then
  echo "dotnet/runtime@$RUNTIME_SHA ($RUNTIME_TAG) libraries TrimmingTests already present at $SRC_DIR"
  exit 0
fi

m8_require_safe_dir "m8-libs-aot-suite/fetch" "$SRC_DIR" "$ROOT"
rm -rf "$SRC_DIR"
echo "fetching dotnet/runtime@$RUNTIME_SHA ($RUNTIME_TAG, sparse: 25 libraries TrimmingTests dirs) -> $SRC_DIR"
git clone --filter=blob:none --no-checkout --depth=1 --branch "$RUNTIME_TAG" "$REPO_URL" "$SRC_DIR"
(
  cd "$SRC_DIR"
  git sparse-checkout init --cone
  git sparse-checkout set "${SPARSE_DIRS[@]}"
  git checkout -q "$RUNTIME_SHA"
  actual="$(git rev-parse HEAD)"
  if [[ "$actual" != "$RUNTIME_SHA" ]]; then
    echo "error: expected commit $RUNTIME_SHA, got $actual" >&2
    exit 1
  fi
)
printf '%s\n' "$RUNTIME_SHA" > "$SRC_DIR/.sha"
