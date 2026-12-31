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

HOST_OS="linux"
EXE_SUFFIX=""
case "$(uname -s)" in
  Darwin*) HOST_OS="macos" ;;
  MINGW*|MSYS*|CYGWIN*) HOST_OS="windows"; EXE_SUFFIX=".exe" ;;
esac
host_path() {
  if [[ $HOST_OS == windows ]]; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}
hash_file() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | awk '{print $1}'
  else
    shasum -a 256 "$1" | awk '{print $1}'
  fi
}

case "$(uname -m)" in
  x86_64|amd64) CPU="x86-64-v2" ;;
  aarch64|arm64) CPU="generic" ;;
  *) CPU="generic" ;;
esac
# Under emulation Git Bash reports x86_64 even when dotnet runs natively on Windows ARM64.
if [[ $HOST_OS == windows ]]; then
  case "$("$DOTNET" --info)" in
    *win-arm64*) CPU="generic" ;;
  esac
fi
EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$ROOT" log -1 --format=%ct 2>/dev/null || echo 1700000000)}"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/cache1" "$WORK/cache2" "$WORK/out1" "$WORK/out2" "$WORK/out_warm" "$WORK/out_nocache"

pass=0
fail=0

compare_hash() {
  local label="$1" a="$2" b="$3"
  local h1 h2
  h1="$(hash_file "$a")"
  h2="$(hash_file "$b")"
  if [[ "$h1" == "$h2" ]]; then
    echo "PASS reproducible: $label ($h1)"
    pass=$((pass + 1))
  else
    echo "FAIL reproducible: $label ($h1 != $h2)" >&2
    fail=$((fail + 1))
  fi
}

echo "reproducible: os=$HOST_OS cpu=$CPU SOURCE_DATE_EPOCH=$EPOCH CSHARPC_OPT_UNITS=1"

CACHE1="$(host_path "$WORK/cache1")"
CACHE2="$(host_path "$WORK/cache2")"

for sample in 01_hello 101_dictionary 104_linq 311_json_escaping; do
  src="$ROOT/tests/samples/${sample}.cs"
  XDG_CACHE_HOME="$CACHE1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
    "${CSHARPC[@]}" -O2 --cpu "$CPU" "$src" -o "$WORK/out1/${sample}${EXE_SUFFIX}"
  XDG_CACHE_HOME="$CACHE2" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
    "${CSHARPC[@]}" -O2 --cpu "$CPU" "$src" -o "$WORK/out2/${sample}${EXE_SUFFIX}"
  compare_hash "$sample (-O2, isolated caches)" "$WORK/out1/${sample}${EXE_SUFFIX}" "$WORK/out2/${sample}${EXE_SUFFIX}"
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
if [[ $HOST_OS == windows ]]; then
  DIR_A="$(cygpath -w "$WORK/dirA")"
  DIR_B="$(cygpath -w "$WORK/dirB")"
else
  DIR_A="$WORK/dirA"
  DIR_B="$WORK/dirB"
fi
MSYS2_ARG_CONV_EXCL="-p:PathMap=" XDG_CACHE_HOME="$CACHE1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -p:PathMap="$DIR_A=/src" "$WORK/dirA/proj/ReproApp.csproj" -o "$WORK/out1/ReproApp${EXE_SUFFIX}"
MSYS2_ARG_CONV_EXCL="-p:PathMap=" XDG_CACHE_HOME="$CACHE2" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -p:PathMap="$DIR_B=/src" "$WORK/dirB/proj/ReproApp.csproj" -o "$WORK/out2/ReproApp${EXE_SUFFIX}"
compare_hash "ReproApp.csproj (-O2, different dirs + PathMap)" "$WORK/out1/ReproApp${EXE_SUFFIX}" "$WORK/out2/ReproApp${EXE_SUFFIX}"

# Verify default project-local obj/ cache (cold, warm hit, and --no-cache) produces identical bytes.
# Keep the output basename identical across dirs so macOS arm64 ad-hoc LC_CODE_SIGNATURE identifiers match.
MSYS2_ARG_CONV_EXCL="-p:PathMap=" XDG_CACHE_HOME="$CACHE1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" -p:PathMap="$DIR_A=/src" -v "$WORK/dirA/proj/ReproApp.csproj" -o "$WORK/out_warm/ReproApp${EXE_SUFFIX}" > /dev/null 2> "$WORK/repro_warm.log"
MSYS2_ARG_CONV_EXCL="-p:PathMap=" XDG_CACHE_HOME="$CACHE1" CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$EPOCH" \
  "${CSHARPC[@]}" -c Release -O2 --cpu "$CPU" --no-cache -p:PathMap="$DIR_A=/src" "$WORK/dirA/proj/ReproApp.csproj" -o "$WORK/out_nocache/ReproApp${EXE_SUFFIX}"
if grep -q "build cache hit" "$WORK/repro_warm.log"; then
  compare_hash "ReproApp.csproj (cold cached vs warm hit)" "$WORK/out1/ReproApp${EXE_SUFFIX}" "$WORK/out_warm/ReproApp${EXE_SUFFIX}"
  compare_hash "ReproApp.csproj (cold cached vs --no-cache)" "$WORK/out1/ReproApp${EXE_SUFFIX}" "$WORK/out_nocache/ReproApp${EXE_SUFFIX}"
else
  echo "FAIL reproducible: expected build cache hit on warm ReproApp.csproj rebuild" >&2
  cat "$WORK/repro_warm.log" >&2
  fail=$((fail + 1))
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
