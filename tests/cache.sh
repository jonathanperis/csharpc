#!/usr/bin/env bash
# Deterministic two-tier cache checks:
#   - Tier 1: whole-build BuildCache (<cacheDir>/build/<xx>/<key>.*)
#   - Tier 2: object/partition ObjectCache (<cacheDir>/<xx>/<key>.o)
#   - Default project-local obj/ cache for .csproj + opt-out (--no-cache / CSHARPC_NO_CACHE / CsharpcUseCache).
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1
if [[ "${CSHARPC_NO_BUILD:-0}" != 1 || ! -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]]; then
  "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null
fi
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")

case "$(uname -m)" in
  x86_64|amd64) CPU="x86-64-v2" ;;
  aarch64|arm64) CPU="generic" ;;
  *) CPU="generic" ;;
esac
# Under emulation Git Bash reports x86_64 even when dotnet runs natively on Windows ARM64.
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*)
    case "$("$DOTNET" --info)" in
      *win-arm64*) CPU="generic" ;;
    esac
    ;;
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

# 2. Single-module exact reproducibility & Tier 1 build cache hit
mkdir -p "$WORK/cache_sm"
"${CSHARPC[@]}" -O2 --cpu "$CPU" --no-cache "$ROOT/tests/samples/101_dictionary.cs" -o "$WORK/dict_uncached"
"${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_sm" -v "$ROOT/tests/samples/101_dictionary.cs" -o "$WORK/dict_cold" > /dev/null 2> "$WORK/dict_cold.log"
find "$WORK/cache_sm/build" -type f -exec touch -t 202001010000 {} +
touch "$WORK/mtime_ref"
"${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_sm" -v "$ROOT/tests/samples/101_dictionary.cs" -o "$WORK/dict_warm" > /dev/null 2> "$WORK/dict_warm.log"

if grep -q "build cache hit" "$WORK/dict_warm.log"; then
  h_unc="$(sha256sum "$WORK/dict_uncached" | awk '{print $1}')"
  h_cold="$(sha256sum "$WORK/dict_cold" | awk '{print $1}')"
  h_warm="$(sha256sum "$WORK/dict_warm" | awk '{print $1}')"
  if [[ "$h_unc" == "$h_cold" && "$h_cold" == "$h_warm" && ! "$WORK/dict_warm" -ot "$WORK/mtime_ref" ]] && diff -u "$ROOT/tests/samples/101_dictionary.expected" <("$WORK/dict_warm") > /dev/null; then
    ok "single-module-exact"
  else
    bad "single-module-exact" "hash, mtime, or stdout mismatch (unc=$h_unc cold=$h_cold warm=$h_warm)"
  fi
else
  bad "single-module-exact" "warm build did not report build cache hit: $(cat "$WORK/dict_warm.log")"
fi

# 3. Tier 1 invalidation (source, -D, -O0/-O2), warning replay, exportsfile replay, failed build never cached
mkdir -p "$WORK/cache_inv"
cat > "$WORK/inv.cs" <<'CS'
#if EXTRA
Console.WriteLine("extra");
#else
Console.WriteLine("base");
#endif
int unused = 42;
CS
"${CSHARPC[@]}" -O2 --cpu "$CPU" -W --cache-dir "$WORK/cache_inv" -v "$WORK/inv.cs" -o "$WORK/inv_base" > /dev/null 2> "$WORK/inv_base.log"
"${CSHARPC[@]}" -O2 --cpu "$CPU" -W --cache-dir "$WORK/cache_inv" -v "$WORK/inv.cs" -o "$WORK/inv_base2" > /dev/null 2> "$WORK/inv_base2.log"
if grep -q "build cache hit" "$WORK/inv_base2.log" && grep -q "CS0219" "$WORK/inv_base2.log"; then
  ok "build-cache-warning-replay"
else
  bad "build-cache-warning-replay" "expected hit and CS0219 replay: $(cat "$WORK/inv_base2.log")"
fi

"${CSHARPC[@]}" -O2 --cpu "$CPU" -W -D EXTRA --cache-dir "$WORK/cache_inv" -v "$WORK/inv.cs" -o "$WORK/inv_extra" > /dev/null 2> "$WORK/inv_extra.log"
if grep -q "build cache miss" "$WORK/inv_extra.log" && [[ "$("$WORK/inv_extra")" == "extra" ]]; then
  ok "build-cache-define-invalidation"
else
  bad "build-cache-define-invalidation" "define change did not miss or wrong output: $(cat "$WORK/inv_extra.log")"
fi

"${CSHARPC[@]}" -O0 --cpu "$CPU" -W --cache-dir "$WORK/cache_inv" -v "$WORK/inv.cs" -o "$WORK/inv_o0" > /dev/null 2> "$WORK/inv_o0.log"
if grep -q "build cache miss" "$WORK/inv_o0.log" && [[ "$("$WORK/inv_o0")" == "base" ]]; then
  ok "build-cache-opt-invalidation"
else
  bad "build-cache-opt-invalidation" "-O0 change did not miss: $(cat "$WORK/inv_o0.log")"
fi

# Exports file sidecar replay
"${CSHARPC[@]}" -O2 --cpu "$CPU" --exportsfile "$WORK/inv1.exports" --cache-dir "$WORK/cache_inv" "$WORK/inv.cs" -o "$WORK/inv_exp1" > /dev/null 2>&1
rm -f "$WORK/inv2.exports"
"${CSHARPC[@]}" -O2 --cpu "$CPU" --exportsfile "$WORK/inv2.exports" --cache-dir "$WORK/cache_inv" -v "$WORK/inv.cs" -o "$WORK/inv_exp2" > /dev/null 2> "$WORK/inv_exp2.log"
if grep -q "build cache hit" "$WORK/inv_exp2.log" && [[ -f "$WORK/inv2.exports" ]] && diff -u "$WORK/inv1.exports" "$WORK/inv2.exports" > /dev/null; then
  ok "build-cache-exports-replay"
else
  bad "build-cache-exports-replay" "exports sidecar missing or mismatched: $(cat "$WORK/inv_exp2.log")"
fi

# Failed build must never be cached
cat > "$WORK/bad.cs" <<'CS'
this is not valid C#;
CS
if "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_inv" -v "$WORK/bad.cs" -o "$WORK/bad_bin" > /dev/null 2> "$WORK/bad1.log"; then
  bad "build-cache-no-fail-cache" "expected syntax error failure"
elif "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_inv" -v "$WORK/bad.cs" -o "$WORK/bad_bin" > /dev/null 2> "$WORK/bad2.log"; then
  bad "build-cache-no-fail-cache" "second run should also fail"
elif ! grep -q "build cache hit" "$WORK/bad2.log"; then
  ok "build-cache-no-fail-cache"
else
  bad "build-cache-no-fail-cache" "failed build was cached: $(cat "$WORK/bad2.log")"
fi

# 4. Multi-partition Tier 1 warm hit, comment-only Tier 2 4/4 hit, & 1-line edit incremental hit + determinism
mkdir -p "$WORK/cache_mp" "$WORK/cache_mp_ref"
cp "$ROOT/tests/size/uri.cs" "$WORK/app.cs"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --no-cache "$WORK/app.cs" -o "$WORK/uri_uncached"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp" -v "$WORK/app.cs" -o "$WORK/uri_cold" > /dev/null 2> "$WORK/uri_cold.log"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp" -v "$WORK/app.cs" -o "$WORK/uri_warm" > /dev/null 2> "$WORK/uri_warm.log"

h_cold="$(sha256sum "$WORK/uri_cold" | awk '{print $1}')"
h_warm="$(sha256sum "$WORK/uri_warm" | awk '{print $1}')"
if grep -q "build cache hit" "$WORK/uri_warm.log" && [[ "$h_cold" == "$h_warm" ]]; then
  ok "multipartition-tier1-warm"
else
  bad "multipartition-tier1-warm" "expected build cache hit and identical hash (cold=$h_cold warm=$h_warm): $(cat "$WORK/uri_warm.log")"
fi

printf '\n// comment-only edit\n' >> "$WORK/app.cs"
CSHARPC_OPT_UNITS=4 "${CSHARPC[@]}" -O2 --cpu "$CPU" --cache-dir "$WORK/cache_mp" -v "$WORK/app.cs" -o "$WORK/uri_comment" > /dev/null 2> "$WORK/uri_comment.log"
h_comment="$(sha256sum "$WORK/uri_comment" | awk '{print $1}')"
if grep -q "build cache miss" "$WORK/uri_comment.log" && grep -q "cache: 4/4 partition(s) hit" "$WORK/uri_comment.log" && [[ "$h_cold" == "$h_comment" ]]; then
  ok "multipartition-tier2-comment-4of4"
else
  bad "multipartition-tier2-comment-4of4" "expected Tier 1 miss + 4/4 Tier 2 hit (cold=$h_cold comment=$h_comment): $(grep -E 'cache' "$WORK/uri_comment.log" || true)"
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

# 5. Default project-local obj/ cache, opt-outs (--no-cache / CSHARPC_NO_CACHE=1), override, and loose .cs uncached
mkdir -p "$WORK/proj"
cat > "$WORK/proj/CacheApp.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/proj/Program.cs" <<'CS'
Console.WriteLine("proj-cache-ok");
CS
env -u CSHARPC_CACHE_DIR -u CSHARPC_NO_CACHE "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -v "$WORK/proj/CacheApp.csproj" -o "$WORK/proj_cold" > /dev/null 2> "$WORK/proj_cold.log"
env -u CSHARPC_CACHE_DIR -u CSHARPC_NO_CACHE "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -v "$WORK/proj/CacheApp.csproj" -o "$WORK/proj_warm" > /dev/null 2> "$WORK/proj_warm.log"
env -u CSHARPC_CACHE_DIR CSHARPC_NO_CACHE=1 "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -v "$WORK/proj/CacheApp.csproj" -o "$WORK/proj_env_nocache" > /dev/null 2> "$WORK/proj_env_nocache.log"
env -u CSHARPC_CACHE_DIR -u CSHARPC_NO_CACHE "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" --no-cache -v "$WORK/proj/CacheApp.csproj" -o "$WORK/proj_flag_nocache" > /dev/null 2> "$WORK/proj_flag_nocache.log"
mkdir -p "$WORK/override_cache"
CSHARPC_NO_CACHE=1 "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" --cache-dir "$WORK/override_cache" -v "$WORK/proj/CacheApp.csproj" -o "$WORK/proj_override" > /dev/null 2> "$WORK/proj_override.log"

hp_cold="$(sha256sum "$WORK/proj_cold" | awk '{print $1}')"
hp_warm="$(sha256sum "$WORK/proj_warm" | awk '{print $1}')"
hp_nc="$(sha256sum "$WORK/proj_flag_nocache" | awk '{print $1}')"
if [[ -d "$WORK/proj/obj/Release/net11.0/csharpc-cache/build" ]] \
   && grep -q "build cache hit" "$WORK/proj_warm.log" \
   && ! grep -q "build cache" "$WORK/proj_env_nocache.log" \
   && ! grep -q "build cache" "$WORK/proj_flag_nocache.log" \
   && grep -q "build cache miss" "$WORK/proj_override.log" \
   && [[ "$hp_cold" == "$hp_warm" && "$hp_warm" == "$hp_nc" ]]; then
  ok "default-csproj-obj-cache-and-opt-out"
else
  bad "default-csproj-obj-cache-and-opt-out" "dir=$(ls -d "$WORK/proj/obj/"*"/"*"/"* 2>/dev/null || true) warm=$(grep 'build cache' "$WORK/proj_warm.log" || true) env=$(grep 'build cache' "$WORK/proj_env_nocache.log" || true) flag=$(grep 'build cache' "$WORK/proj_flag_nocache.log" || true) ovr=$(grep 'build cache' "$WORK/proj_override.log" || true) cold=$hp_cold warm=$hp_warm nc=$hp_nc"
fi

# Loose .cs without --cache-dir must not create a cache dir in cwd
mkdir -p "$WORK/loose_cwd"
(cd "$WORK/loose_cwd" && env -u CSHARPC_CACHE_DIR -u CSHARPC_NO_CACHE "${CSHARPC[@]}" -O2 --cpu "$CPU" -v "$ROOT/tests/samples/01_hello.cs" -o "$WORK/loose_hello" > /dev/null 2> "$WORK/loose.log")
if [[ -z "$(find "$WORK/loose_cwd" -mindepth 1 -print -quit)" ]] && ! grep -q "build cache" "$WORK/loose.log"; then
  ok "loose-cs-uncached-by-default"
else
  bad "loose-cs-uncached-by-default" "unexpected cache artifacts or log: $(cat "$WORK/loose.log")"
fi

# 6. --ilc warm build cache (< 1s) and --emit:obj caching + --no-cache
"$DOTNET" build "$WORK/proj/CacheApp.csproj" -c Release -o "$WORK/ilc_bin" -nologo -v quiet > /dev/null
mkdir -p "$WORK/cache_ilc"
"${CSHARPC[@]}" --ilc "$WORK/ilc_bin/CacheApp.dll" -O --cpu "$CPU" --no-cache -o "$WORK/ilc_uncached" > /dev/null 2>&1
"${CSHARPC[@]}" --ilc "$WORK/ilc_bin/CacheApp.dll" -O --cpu "$CPU" --cache-dir "$WORK/cache_ilc" --verbose -o "$WORK/ilc_cold" > /dev/null 2> "$WORK/ilc_cold.log"
t0=$(date +%s%3N)
"${CSHARPC[@]}" --ilc "$WORK/ilc_bin/CacheApp.dll" -O --cpu "$CPU" --cache-dir "$WORK/cache_ilc" --verbose -o "$WORK/ilc_warm" > /dev/null 2> "$WORK/ilc_warm.log"
t1=$(date +%s%3N)
ilc_warm_ms=$((t1 - t0))
"${CSHARPC[@]}" --ilc "$WORK/ilc_bin/CacheApp.dll" -O --cpu "$CPU" --no-cache --verbose -o "$WORK/ilc_nc" > /dev/null 2> "$WORK/ilc_nc.log"
hi_unc="$(sha256sum "$WORK/ilc_uncached" | awk '{print $1}')"
hi_cold="$(sha256sum "$WORK/ilc_cold" | awk '{print $1}')"
hi_warm="$(sha256sum "$WORK/ilc_warm" | awk '{print $1}')"
if grep -q "build cache hit" "$WORK/ilc_warm.log" && ! grep -q "build cache" "$WORK/ilc_nc.log" \
   && [[ "$ilc_warm_ms" -lt 1000 && "$hi_unc" == "$hi_cold" && "$hi_cold" == "$hi_warm" ]]; then
  ok "ilc-warm-build-cache (${ilc_warm_ms} ms)"
else
  bad "ilc-warm-build-cache" "warm_ms=$ilc_warm_ms unc=$hi_unc cold=$hi_cold warm=$hi_warm log=$(grep 'build cache' "$WORK/ilc_warm.log" || true)"
fi

"${CSHARPC[@]}" --ilc "$WORK/ilc_bin/CacheApp.dll" -O --cpu "$CPU" --cache-dir "$WORK/cache_ilc" --emit:obj --verbose -o "$WORK/ilc_obj1.o" > /dev/null 2> "$WORK/ilc_obj1.log"
"${CSHARPC[@]}" --ilc "$WORK/ilc_bin/CacheApp.dll" -O --cpu "$CPU" --cache-dir "$WORK/cache_ilc" --emit:obj --verbose -o "$WORK/ilc_obj2.o" > /dev/null 2> "$WORK/ilc_obj2.log"
if grep -q "build cache hit" "$WORK/ilc_obj2.log" && [[ "$(sha256sum "$WORK/ilc_obj1.o" | awk '{print $1}')" == "$(sha256sum "$WORK/ilc_obj2.o" | awk '{print $1}')" ]]; then
  ok "ilc-obj-build-cache"
else
  bad "ilc-obj-build-cache" "obj warm build did not hit or mismatched: $(cat "$WORK/ilc_obj2.log")"
fi

# 7. MSBuild CsharpcUseCache property default vs false (Csharpc.Sdk.targets)
mkdir -p "$WORK/msbuild_proj"
cat > "$WORK/msbuild_proj/MsbApp.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <UseCsharpc>true</UseCsharpc>
    <CsharpcCompilerPath>$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll</CsharpcCompilerPath>
  </PropertyGroup>
  <Import Project="$ROOT/src/Csharpc.Sdk/build/Csharpc.Sdk.targets" />
</Project>
XML
cat > "$WORK/msbuild_proj/Program.cs" <<'CS'
Console.WriteLine("msb-cache");
CS
env -u CSHARPC_CACHE_DIR -u CSHARPC_NO_CACHE "$DOTNET" msbuild "$WORK/msbuild_proj/MsbApp.csproj" -t:_CsharpcValidate -p:Configuration=Release -getItem:_CsharpcRspArg -nologo > "$WORK/msb_default.json"
env -u CSHARPC_CACHE_DIR -u CSHARPC_NO_CACHE "$DOTNET" msbuild "$WORK/msbuild_proj/MsbApp.csproj" -t:_CsharpcValidate -p:Configuration=Release -p:CsharpcUseCache=false -getItem:_CsharpcRspArg -nologo > "$WORK/msb_false.json"
if grep -q -- "--cache-dir" "$WORK/msb_default.json" && grep -q "csharpc/cache" "$WORK/msb_default.json" \
   && grep -q -- "--no-cache" "$WORK/msb_false.json" && ! grep -q -- "--cache-dir" "$WORK/msb_false.json"; then
  ok "msbuild-use-cache-property"
else
  bad "msbuild-use-cache-property" "default=$(cat "$WORK/msb_default.json") false=$(cat "$WORK/msb_false.json")"
fi

# 8. Read-only --cache-dir must not abort an otherwise successful compilation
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