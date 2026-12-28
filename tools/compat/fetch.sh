#!/usr/bin/env bash
# Downloads the pinned corpus sources (official Microsoft repositories) as tarballs at fixed commits
# and extracts only the directories the corpus uses. Nothing from the corpus is executed here.
#
#   tools/compat/fetch.sh [CORPUS_DIR]      (default /tmp/compat-corpus)
set -euo pipefail
CORPUS="${1:-/tmp/compat-corpus}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
# shellcheck source=../m8-common.sh
source "$ROOT/tools/m8-common.sh"
m8_require_safe_dir "compat/fetch" "$CORPUS" "$ROOT"
# repo  commit  paths-to-extract...
REPOS=(
  "dotnet/samples ab42c8a4251cb90787aa5d3c94b78d28d85bc46b core/console-apps snippets/csharp csharp core/linq core/tutorials"
  "dotnet/docs 705acf6d28963fdb60e49ddd1c5437b3e0419a66 docs/csharp docs/standard docs/fundamentals docs/core"
)
mkdir -p "$CORPUS"
archive=""
tar_err=""
trap 'rm -f "${archive:-}" "${tar_err:-}"' EXIT
for line in "${REPOS[@]}"; do
  read -r repo sha paths <<< "$line"
  name="${repo#*/}"
  dest="$CORPUS/$name"
  if [[ -f "$dest/.sha" && "$(cat "$dest/.sha")" == "$sha" ]]; then echo "$repo@$sha already present"; continue; fi
  m8_require_safe_dir "compat/fetch" "$dest" "$ROOT"
  rm -rf "$dest"; mkdir -p "$dest"
  echo "fetching $repo@$sha"
  archive="$(mktemp)"
  curl -fsSL "https://codeload.github.com/$repo/tar.gz/$sha" -o "$archive"
  wild=(--wildcards); for p in $paths; do wild+=("*/$p/*"); done
  # Some paths may not exist in a repo; tar then reports "not found in archive" -- tolerate only that.
  tar_err="$(mktemp)"
  if ! LC_ALL=C tar -xzf "$archive" -C "$dest" --strip-components=1 --no-same-owner --no-same-permissions \
      --exclude='*.png' --exclude='*.jpg' --exclude='*.gif' --exclude='*.svg' "${wild[@]}" 2>"$tar_err"; then
    if ! grep -q 'Not found in archive' "$tar_err" || grep -vqE 'Not found in archive|Exiting with failure status due to previous errors' "$tar_err"; then
      cat "$tar_err" >&2
      exit 1
    fi
    cat "$tar_err" >&2
  fi
  rm -f "$archive" "$tar_err"
  archive=""
  tar_err=""
  echo "$sha" > "$dest/.sha"
done
