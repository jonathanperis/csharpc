#!/usr/bin/env bash
# Fails if any numeric sample prefix >= 2083 appears more than once in tests/samples/.
# Legacy duplicates (<= 2082) predate this check and are grandfathered.
set -euo pipefail

repo_root=$(cd "$(dirname "$0")/.." && pwd)
dups=$(find "$repo_root/tests/samples" -maxdepth 1 -name '*.cs' -printf '%f\n' \
    | sed -nE 's/^([0-9]+)_.*/\1/p' \
    | awk '$1 >= 2083' \
    | sort | uniq -d)

if [[ -n "$dups" ]]; then
    echo "error: duplicate tests/samples numeric prefix(es) >= 2083:" >&2
    for p in $dups; do
        find "$repo_root/tests/samples" -maxdepth 1 -name "${p}_*.cs" -printf '  %f\n' | sort >&2
    done
    exit 1
fi
echo "sample-prefixes: ok"
