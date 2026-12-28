#!/usr/bin/env bash
# --framework-native-path (NativeAOT's IlcFrameworkNativePath): .NET's native shims linked from a directory instead of the NativeAOT
# runtime pack, which is how WebAssembly, which has no pack, gets System.IO.Compression. tests/framework-native/shim.c stands in for
# libSystem.IO.Compression.Native (CompressionNative_Crc32 for real, the zlib entry points as failing stubs), so
# tests/framework-native/ZipStored.cs (stored zip entries) prints what `dotnet run` prints only if that directory's archive is linked.
#
#   tests/framework-native.sh                                     native code (Linux, macOS)
#   CSHARPC_TEST_TARGET=wasm32-wasip1 tests/framework-native.sh   WebAssembly (the WASI SDK's clang, wasmtime)
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
source "$ROOT/tests/platform.sh"
pass=0; fail=0

if [[ $HOST_OS == windows ]]; then echo "SKIP framework-native: the Windows shim archives are MSVC libraries (not covered yet)"; exit 0; fi
if [[ $TARGET_OS == wasi ]]; then
  : "${WASI_SDK_PATH:?set WASI_SDK_PATH to a wasi-sdk 27 install}"
  CC=("$WASI_SDK_PATH/bin/clang" --target=wasm32-wasip1 "--sysroot=$WASI_SDK_PATH/share/wasi-sysroot")
  AR="$WASI_SDK_PATH/bin/llvm-ar"
else
  CC=(clang -fPIC)
  AR=ar
fi

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" "${TARGET_FLAGS[@]}")

# The shim's archives, under the names NativeAotPack.Shims lists: the stand-in, and empty zlib, Brotli and Zstandard archives.
shims="$WORK/shims"; mkdir -p "$shims"
"${CC[@]}" -O2 -c "$ROOT/tests/framework-native/shim.c" -o "$WORK/shim.o" || { echo "FAIL framework-native: could not build the test shim"; exit 1; }
"$AR" rcs "$shims/libSystem.IO.Compression.Native.a" "$WORK/shim.o"
for a in libbrotlienc.a libbrotlidec.a libbrotlicommon.a libz.a libzstd.a; do
  sym="${a//[^a-zA-Z0-9]/_}"
  printf 'int _csharpc_stub_%s;
' "$sym" | "${CC[@]}" -O2 -x c -c - -o "$WORK/$sym.o" || { echo "FAIL framework-native: could not build empty stub"; exit 1; }
  "$AR" rcs "$shims/$a" "$WORK/$sym.o"
done

cp "$ROOT/tests/framework-native/ZipStored.cs" "$WORK/"

# On macOS (NativeTls.On), System.IO.Compression's WinZipAesStream pulls in System.Security.Cryptography
# from IL, which needs the NativeAOT pack's Apple crypto and System.Native archives in --framework-native-path
# alongside our custom compression shim.
if [[ $TARGET_OS == macos ]]; then
  pack_root="${NUGET_PACKAGES:-$HOME/.nuget/packages}/microsoft.netcore.app.runtime.nativeaot.osx-arm64"
  pack_dir="$(find "$pack_root" -path '*/runtimes/osx-arm64/native' -type d 2>/dev/null | sort | tail -1)"
  if [[ -z "$pack_dir" ]]; then
    "${CSHARPC[@]}" -O0 "$WORK/ZipStored.cs" -o "$WORK/restore-pack$EXE_SUFFIX" > /dev/null 2>&1 || true
    pack_dir="$(find "$pack_root" -path '*/runtimes/osx-arm64/native' -type d 2>/dev/null | sort | tail -1)"
  fi
  for extra in libSystem.Security.Cryptography.Native.Apple.a libSystem.Native.a libaotminipal.a; do
    [[ -n "$pack_dir" && -f "$pack_dir/$extra" ]] && cp "$pack_dir/$extra" "$shims/"
  done
fi
(cd "$WORK" && "$DOTNET" run ZipStored.cs 2>/dev/null) | platform_expected > "$WORK/expected" \
  || { echo "FAIL framework-native: dotnet run failed"; exit 1; }

# 1. The archives come from the directory.
for opt in -O0 -O2; do
  if "${CSHARPC[@]}" "$opt" --framework-native-path "$shims" "$WORK/ZipStored.cs" -o "$WORK/zip$opt$EXE_SUFFIX" > "$WORK/log" 2>&1; then
    if run_expect_zero_raw "$WORK/actual" "${RUN_PREFIX[@]}" "$WORK/zip$opt$EXE_SUFFIX" && diff -u "$WORK/expected" "$WORK/actual" > "$WORK/diff"; then echo "PASS framework-native: shims linked from the directory [$opt]"; pass=$((pass+1));
    else echo "FAIL framework-native: shims linked from the directory [$opt]"; sed 's/^/     /' "$WORK/actual" "$WORK/diff" 2>/dev/null | head -20; fail=$((fail+1)); fi
  else echo "FAIL framework-native: compile [$opt]"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
done

# 2. A directory without the shim's archive: the explicit diagnostic names it.
mkdir -p "$WORK/partial"; cp "$shims/libz.a" "$WORK/partial/"
"${CSHARPC[@]}" --framework-native-path "$WORK/partial" "$WORK/ZipStored.cs" -o "$WORK/partial-out$EXE_SUFFIX" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "libSystem.IO.Compression.Native, which --framework-native-path ($WORK/partial) doesn't ship as a static library" "$WORK/log"; then
  echo "PASS framework-native: a missing archive is a diagnostic naming the directory"; pass=$((pass+1))
else echo "FAIL framework-native: missing archive (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# 3. A directory that doesn't exist.
"${CSHARPC[@]}" --framework-native-path "$WORK/missing" "$WORK/ZipStored.cs" -o "$WORK/missing-out$EXE_SUFFIX" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q -- "--framework-native-path: directory '$WORK/missing' not found" "$WORK/log"; then
  echo "PASS framework-native: a missing directory is an error"; pass=$((pass+1))
else echo "FAIL framework-native: missing directory (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# 4. WebAssembly has no NativeAOT pack: without the option, the diagnostic says which option provides the archives.
if [[ $TARGET_OS == wasi ]]; then
  "${CSHARPC[@]}" "$WORK/ZipStored.cs" -o "$WORK/nopack$EXE_SUFFIX" > "$WORK/log" 2>&1; code=$?
  if [[ $code == 1 ]] && grep -q "there is no NativeAOT runtime pack for it: --framework-native-path" "$WORK/log"; then
    echo "PASS framework-native: no pack for wasm32, the diagnostic names --framework-native-path"; pass=$((pass+1))
  else echo "FAIL framework-native: no pack for wasm32 (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
