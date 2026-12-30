#!/usr/bin/env bash
# Bit-for-bit reproducible build check (#1010): compile representative samples twice from
# separate clean XDG_CACHE_HOME directories and distinct output directories under a pinned
# environment (CSHARPC_OPT_UNITS=1, SOURCE_DATE_EPOCH, fixed --cpu) and verify identical sha256.
# Also verifies a minimal .csproj built from two different source directories produces identical
# output when MSBuild <PathMap> normalizes the source path used by stack traces.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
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
EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$ROOT" log -1 --format=%ct 2>/dev/null || echo 1700000000)}"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/cache1" "$WORK/cache2" "$WORK/out1" "$WORK/out2"

pass=0
fail=0

compare_hash() {
  local label="$1" a="$2" b="$3"
  local h1 h2
  h1="$(sha256sum "$a" | awk '{print $1}')"
  h2="$(sha256sum "$b" | awk '{print $1}')"
  if [[ "$h1" == "$h2" ]]; then
    echo "PASS reproducible: $label ($h1)"
    pass=$((pass + 1))
  else
    echo "FAIL reproducible: $label ($h1 != $h2)" >&2
    fail=$((fail + 1))
  fi
}

echo "reproducible: cpu=$CPU SOURCE_DATE_EPOCH=$EPOCH CSHARPC_OPT_UNITS=1"

for sample in 01_hello 101_dictionary 104_linq 311_json_escaping; do
  src="$ROOT/tests/samples/${sample}.cs"
  XDG_CACHE_HOME="$WORK/cache1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
    "${CSHARPC[@]}" -O2 --cpu "$CPU" "$src" -o "$WORK/out1/${sample}"
  XDG_CACHE_HOME="$WORK/cache2" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
    "${CSHARPC[@]}" -O2 --cpu "$CPU" "$src" -o "$WORK/out2/${sample}"
  compare_hash "$sample (-O2, isolated caches)" "$WORK/out1/${sample}" "$WORK/out2/${sample}"
done

# Cross-directory .csproj reproducibility with <PathMap> normalizing stack-trace source paths.
for dir in dirA dirB; do
  mkdir -p "$WORK/$dir/proj"
  cat > "$WORK/$dir/proj/ReproApp.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
PROJ
  cat > "$WORK/$dir/proj/Program.cs" <<'CS'
var items = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
if (args.Length > 99) throw new InvalidOperationException("unreachable");
Console.WriteLine(items["a"] + items["b"]);
CS
done
XDG_CACHE_HOME="$WORK/cache1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -p:PathMap="$WORK/dirA=/src" "$WORK/dirA/proj/ReproApp.csproj" -o "$WORK/out1/ReproApp"
XDG_CACHE_HOME="$WORK/cache2" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -p:PathMap="$WORK/dirB=/src" "$WORK/dirB/proj/ReproApp.csproj" -o "$WORK/out2/ReproApp"
compare_hash "ReproApp.csproj (-O2, different dirs + PathMap)" "$WORK/out1/ReproApp" "$WORK/out2/ReproApp"

# Verify default project-local obj/ cache (cold, warm hit, and --no-cache) produces identical bytes.
XDG_CACHE_HOME="$WORK/cache1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -p:PathMap="$WORK/dirA=/src" -v "$WORK/dirA/proj/ReproApp.csproj" -o "$WORK/out1/ReproApp_warm" > /dev/null 2> "$WORK/repro_warm.log"
XDG_CACHE_HOME="$WORK/cache1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" --no-cache -p:PathMap="$WORK/dirA=/src" "$WORK/dirA/proj/ReproApp.csproj" -o "$WORK/out1/ReproApp_nocache"
if grep -q "build cache hit" "$WORK/repro_warm.log"; then
  compare_hash "ReproApp.csproj (cold cached vs warm hit)" "$WORK/out1/ReproApp" "$WORK/out1/ReproApp_warm"
  compare_hash "ReproApp.csproj (cold cached vs --no-cache)" "$WORK/out1/ReproApp" "$WORK/out1/ReproApp_nocache"
else
  echo "FAIL reproducible: expected build cache hit on warm ReproApp.csproj rebuild" >&2
  cat "$WORK/repro_warm.log" >&2
  fail=$((fail + 1))
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
