#!/usr/bin/env bash
# Deterministic content-addressed object cache checks (--cache-dir / $CSHARPC_CACHE_DIR).
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
if [[ "${CSHARPC_NO_BUILD:-0}" != 1 || ! -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]]; then
  "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null
fi
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")

case "$(uname -m)" in
  x86_64|amd64) CPU="x86-64-v2" ;;
  aarch64|arm64) CPU="generic" ;;
  *) CPU="generic" ;;
esac

WORK="$(mktemp -d)"
trap 'chmod -R u+w "$WORK" 2>/dev/null || true; rm -rf "$WORK"' EXIT

pass=0
fail=0
ok() { echo "PASS $1"; pass=$((pass + 1)); }
bad() { echo "FAIL $1: $2" >&2; fail=$((fail + 1)); }

# 1. Empty --cache-dir= diagnostic
if out="$("${CSHARPC[@]}" --cache-dir= "$ROOT/tests/samples/01_hello.cs" -o "$WORK/never" 2>&1)"; then
  bad "diag-empty" "expected non-zero exit"
elif [[ "$out" == *"--cache-dir"* ]]; then
  ok "diag-empty"
else
  bad "diag-empty" "unexpected diagnostic: $out"
fi

# 2. Single-module exact reproducibility & warm hit
mkdir -p "$WORK/cache_sm"
"${CSHARPC[@]}" -O2 --cpu "$CPU" "$ROOT/tests/samples/101_dictionary.cs" -o "$WORK/dict_uncached"
"${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_sm" -v "$ROOT/tests/samples/101_dictionary.cs" -o "$WORK/dict_cold" > /dev/null 2> "$WORK/dict_cold.log"
"${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_sm" -v "$ROOT/tests/samples/101_dictionary.cs" -o "$WORK/dict_warm" > /dev/null 2> "$WORK/dict_warm.log"

if grep -q "cache hit" "$WORK/dict_warm.log"; then
  h_unc="$(sha256sum "$WORK/dict_uncached" | awk '{print $1}')"
  h_cold="$(sha256sum "$WORK/dict_cold" | awk '{print $1}')"
  h_warm="$(sha256sum "$WORK/dict_warm" | awk '{print $1}')"
  if [[ "$h_unc" == "$h_cold" && "$h_cold" == "$h_warm" ]] && diff -u "$ROOT/tests/samples/101_dictionary.expected" <("$WORK/dict_warm") > /dev/null; then
    ok "single-module-exact"
  else
    bad "single-module-exact" "hash or stdout mismatch (unc=$h_unc cold=$h_cold warm=$h_warm)"
  fi
else
  bad "single-module-exact" "warm build did not report cache hit: $(cat "$WORK/dict_warm.log")"
fi

# 3. Multi-partition warm hit & 1-line edit incremental hit + determinism (same filename/assembly)
mkdir -p "$WORK/cache_mp" "$WORK/cache_mp_ref"
cp "$ROOT/tests/size/uri.cs" "$WORK/app.cs"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" "$WORK/app.cs" -o "$WORK/uri_uncached"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp" -v "$WORK/app.cs" -o "$WORK/uri_cold" > /dev/null 2> "$WORK/uri_cold.log"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp" -v "$WORK/app.cs" -o "$WORK/uri_warm" > /dev/null 2> "$WORK/uri_warm.log"

h_cold="$(sha256sum "$WORK/uri_cold" | awk '{print $1}')"
h_warm="$(sha256sum "$WORK/uri_warm" | awk '{print $1}')"
if grep -q "cache: 4/4 partition(s) hit" "$WORK/uri_warm.log" && [[ "$h_cold" == "$h_warm" ]]; then
  ok "multipartition-warm"
else
  bad "multipartition-warm" "expected 4/4 hit and identical hash (cold=$h_cold warm=$h_warm): $(grep 'cache:' "$WORK/uri_warm.log" || true)"
fi

printf '\nConsole.WriteLine("edit-marker");\n' >> "$WORK/app.cs"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp" -v "$WORK/app.cs" -o "$WORK/uri_edit" > /dev/null 2> "$WORK/uri_edit.log"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp_ref" -v "$WORK/app.cs" -o "$WORK/uri_edit_ref" > /dev/null 2> "$WORK/uri_edit_ref.log"

hit_line="$(grep -oE 'cache: [0-9]+/4 partition\(s\) hit' "$WORK/uri_edit.log" | tail -n 1 || true)"
hits="$(echo "$hit_line" | sed -E 's/cache: ([0-9]+)\/4.*/\1/')"
h_edit="$(sha256sum "$WORK/uri_edit" | awk '{print $1}')"
h_ref="$(sha256sum "$WORK/uri_edit_ref" | awk '{print $1}')"
"$WORK/uri_uncached" > "$WORK/uri_want.txt"
printf 'edit-marker\n' >> "$WORK/uri_want.txt"
if [[ -n "$hits" && "$hits" -ge 2 && "$h_edit" == "$h_ref" ]] && diff -u "$WORK/uri_want.txt" <("$WORK/uri_edit") > /dev/null; then
  ok "multipartition-incremental ($hits/4 hit)"
else
  bad "multipartition-incremental" "hits='$hits' edit=$h_edit ref=$h_ref log='$hit_line'"
fi

# 4. Read-only --cache-dir must not abort an otherwise successful compilation
if [[ "$(id -u)" -ne 0 ]]; then
  mkdir -p "$WORK/cache_ro"
  chmod 555 "$WORK/cache_ro"
  if "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_ro" "$ROOT/tests/samples/01_hello.cs" -o "$WORK/hello_ro" > /dev/null 2> "$WORK/hello_ro.log" \
     && diff -u "$ROOT/tests/samples/01_hello.expected" <("$WORK/hello_ro") > /dev/null; then
    ok "readonly-cache-dir"
  else
    bad "readonly-cache-dir" "build or output failed with read-only --cache-dir: $(cat "$WORK/hello_ro.log")"
  fi
  chmod 755 "$WORK/cache_ro"
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
