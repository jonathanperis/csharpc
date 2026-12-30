#!/usr/bin/env bash
# NativeAOT `ilc` CLI compatibility tests (Milestone M8):
#   1. Multi-assembly C# sample (`App` -> `Lib`: formatting, generics, JSON source-gen, LINQ, exceptions)
#      compiled via `csharpc --ilc @app.ilc.rsp` and compared byte-for-byte against `dotnet run`.
#   2. Object emission (`-o:app.o`) + `clang` native link + execution parity.
#   3. `CSHARPC_ILC_MODE=1`, `ilc` executable-name dispatch, and recursive `@file.rsp` expansion in general CLI mode.
#   4. Feature switches (`--feature`), runtime options (`--runtimeopt`), `--nostacktracedata`, `--instruction-set`,
#      `--nativelib` / `--exportsfile`, and explicit diagnostics for unsupported/conflicting modes.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
source "$ROOT/tests/platform.sh"

WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
pass=0; fail=0

check() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then
    echo "PASS $1"; pass=$((pass + 1))
  else
    echo "FAIL $1"
    sed 's/^/     /' "$WORK/diff" | head -20
    fail=$((fail + 1))
  fi
}

check_fail() { # name expected-substring cmd...
  local name="$1" needle="$2"; shift 2
  "$@" > "$WORK/err.log" 2>&1; local code=$?
  if [[ $code == 0 ]]; then
    echo "FAIL $name: succeeded unexpectedly"; fail=$((fail + 1))
  elif grep -qF -- "$needle" "$WORK/err.log"; then
    echo "PASS $name"; pass=$((pass + 1))
  else
    echo "FAIL $name: wrong diagnostic (exit $code)"
    sed 's/^/     /' "$WORK/err.log" | head -10
    echo "     expected substring: $needle"
    fail=$((fail + 1))
  fi
}

native_path() {
  if [[ $HOST_OS == windows ]]; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
CSHARPC_APPHOST="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc$EXE_SUFFIX"

# Map host OS/arch to NativeAOT --targetos / --targetarch.
case "$HOST_OS" in
  macos) ilc_os="osx"; rid_os="osx" ;;
  windows) ilc_os="win"; rid_os="win" ;;
  *) ilc_os="linux"; rid_os="linux" ;;
esac
case "$(uname -m)" in
  aarch64|arm64) ilc_arch="arm64"; rid_arch="arm64" ;;
  *) ilc_arch="x64"; rid_arch="x64" ;;
esac
HOST_RID="${rid_os}-${rid_arch}"

# ---------------------------------------------------------------------------
# 1. Build multi-assembly sample (`Lib` + `App`) using `dotnet build -c Release`
# ---------------------------------------------------------------------------
SRC="$WORK/with spaces/src"
mkdir -p "$SRC/Lib" "$SRC/App"

cat > "$SRC/Lib/Lib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
XML

cat > "$SRC/Lib/Toolkit.cs" <<'CS'
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lib;

public record MetricItem(string Name, int Score, decimal Weight);

[JsonSerializable(typeof(MetricItem[]))]
public partial class MetricsJsonContext : JsonSerializerContext { }

public static class Toolkit
{
    public static string Summarize<T>(IEnumerable<T> items, Func<T, int> keySelector, Func<T, string> formatter)
    {
        var ordered = items
            .Where(x => keySelector(x) > 0)
            .OrderByDescending(keySelector)
            .ThenBy(formatter, StringComparer.Ordinal)
            .Select(formatter)
            .ToArray();
        return string.Format(CultureInfo.InvariantCulture, "count={0};items=[{1}]", ordered.Length, string.Join("|", ordered));
    }

    public static string RoundTripJson(MetricItem[] items)
    {
        var json = JsonSerializer.Serialize(items, MetricsJsonContext.Default.MetricItemArray);
        var back = JsonSerializer.Deserialize(json, MetricsJsonContext.Default.MetricItemArray) ?? [];
        var total = back.Sum(m => m.Score);
        var weighted = back.Sum(m => m.Weight);
        return string.Format(CultureInfo.InvariantCulture, "json={0};sum={1};weight={2:0.00}", json, total, weighted);
    }

    public static int DivideChecked(int a, int b)
    {
        if (b == 0) throw new InvalidOperationException("divisor must be non-zero");
        return a / b;
    }
}
CS

cat > "$SRC/App/App.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Lib/Lib.csproj" />
  </ItemGroup>
</Project>
XML

cat > "$SRC/App/Program.cs" <<'CS'
using System.Globalization;
using Lib;

MetricItem[] items =
[
    new("alpha", 12, 1.50m),
    new("zero", 0, 9.99m),
    new("beta", 25, 2.25m),
    new("gamma", 25, 0.75m),
];

Console.WriteLine(Toolkit.Summarize(
    items,
    x => x.Score,
    x => string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2:0.00}", x.Name, x.Score, x.Weight)));

Console.WriteLine(Toolkit.RoundTripJson(items));

try
{
    Console.WriteLine(Toolkit.DivideChecked(42, 6));
    Console.WriteLine(Toolkit.DivideChecked(42, 0));
}
catch (InvalidOperationException ex)
{
    Console.WriteLine("caught=" + ex.GetType().Name + ":" + ex.Message);
}

return 7;
CS

"$DOTNET" build "$SRC/Lib/Lib.csproj" -c Release -v quiet -nologo > "$WORK/build.log" 2>&1 \
  || { echo "FAIL dotnet build Lib"; cat "$WORK/build.log"; exit 1; }
"$DOTNET" build "$SRC/App/App.csproj" -c Release -v quiet -nologo > "$WORK/build.log" 2>&1 \
  || { echo "FAIL dotnet build App"; cat "$WORK/build.log"; exit 1; }

# Oracle expectation from real .NET (capture exit code 7 too).
(cd "$SRC/App" && "$DOTNET" run -c Release --no-build 2>/dev/null) > "$WORK/expected.out"
expected_code=$?

# Use the intermediate App.dll (no sibling Lib.dll or runtimeconfig.json) + explicit -r:Lib.dll,
# exactly like .NET 11's WriteIlcRspFileForCompilation passes obj/.../App.dll!
APP_OBJ_DLL="$SRC/App/obj/Release/net11.0/App.dll"
LIB_DLL="$SRC/Lib/bin/Release/net11.0/Lib.dll"

# Also collect real NativeAOT pack framework DLLs if present in the local NuGet cache.
NUGET_ROOT="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
NATIVEAOT_PACK="$NUGET_ROOT/microsoft.netcore.app.runtime.nativeaot.$HOST_RID"
PACK_REFS=()
if [[ -d "$NATIVEAOT_PACK" ]]; then
  PACK_VER="$(ls -1 "$NATIVEAOT_PACK" | grep '^11\.' | sort -V | tail -1 || true)"
  if [[ -n "$PACK_VER" ]]; then
    PACK_NATIVE="$NATIVEAOT_PACK/$PACK_VER/runtimes/$HOST_RID/native"
    PACK_LIB="$NATIVEAOT_PACK/$PACK_VER/runtimes/$HOST_RID/lib/net11.0"
    for f in "$PACK_NATIVE"/System.Private.*.dll "$PACK_LIB"/System.Runtime.dll "$PACK_LIB"/System.Console.dll "$PACK_LIB"/System.Linq.dll "$PACK_LIB"/System.Text.Json.dll "$PACK_LIB"/mscorlib.dll "$PACK_LIB"/netstandard.dll; do
      [[ -f "$f" ]] && PACK_REFS+=("-r:$(native_path "$f")")
    done
  fi
fi

# ---------------------------------------------------------------------------
# 2. `csharpc --ilc @app.ilc.rsp` -> executable -> compare vs `dotnet run`
# ---------------------------------------------------------------------------
mkdir -p "$WORK/with spaces/rsp" "$WORK/with spaces/out"
cat > "$WORK/with spaces/rsp/common.ilc.rsp" <<EOF
# Common .NET 11 ilc options
-r:System.Private.CoreLib.dll
-r:System.Private.StackTraceMetadata.dll
-r:System.Private.TypeLoader.dll
-r:System.Private.Reflection.Execution.dll
-r:mscorlib.dll
-r:netstandard.dll
-r:"$(native_path "$LIB_DLL")"
--targetos:$ilc_os
--targetarch:$ilc_arch
--dehydrate
--notrimwarn
--noaotwarn
--singlewarn
--nowarn:"1701;1702"
--warnaserr:"IL2026"
--nowarnaserr:"IL3050"
--reflectiondata:all
--typemap-entry-assembly:App
--systemmodule:System.Private.CoreLib
--root:App
--initassembly:System.Private.CoreLib
--stacktracedata:frames
--methodbodyfolding:generic
--parallelism:2
--resilient
--export-dynamic-symbol:DotNetRuntimeContractDescriptor
--generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN
--feature:System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault=false
--feature:System.Diagnostics.Debugger.IsSupported=false
--runtimeopt:gcServer=1
--runtimeknob:RUNTIME_IDENTIFIER=$HOST_RID
EOF
for ref in "${PACK_REFS[@]}"; do
  printf '%s\n' "$ref" >> "$WORK/with spaces/rsp/common.ilc.rsp"
done

APP_EXE="$WORK/with spaces/out/App$EXE_SUFFIX"
cat > "$WORK/with spaces/rsp/app.ilc.rsp" <<EOF
$(native_path "$APP_OBJ_DLL")
-o:$(native_path "$APP_EXE")
-O
--Ot
@"common.ilc.rsp"
EOF

if "$DOTNET" "$CSHARPC_DLL" --ilc @"$WORK/with spaces/rsp/app.ilc.rsp" > "$WORK/ilc-exe.log" 2>&1; then
  "$APP_EXE" > "$WORK/actual.out" 2>&1
  actual_code=$?
  check "ilc @app.ilc.rsp -> executable stdout" "$WORK/expected.out" "$WORK/actual.out"
  if [[ $actual_code == "$expected_code" ]]; then
    echo "PASS ilc @app.ilc.rsp -> exit code ($actual_code)"
    pass=$((pass + 1))
  else
    echo "FAIL ilc @app.ilc.rsp -> exit code $actual_code, expected $expected_code"
    fail=$((fail + 1))
  fi
else
  echo "FAIL ilc @app.ilc.rsp compile"
  sed 's/^/     /' "$WORK/ilc-exe.log" | head -30
  fail=$((fail + 1))
fi

# ---------------------------------------------------------------------------
# 3. `-o:app.o` object emission + `clang` link + execute
# ---------------------------------------------------------------------------
OBJ_EXT=".o"; [[ $HOST_OS == windows ]] && OBJ_EXT=".obj"
APP_OBJ="$WORK/with spaces/out/App$OBJ_EXT"
cat > "$WORK/with spaces/rsp/obj.ilc.rsp" <<EOF
"$(native_path "$APP_OBJ_DLL")"
-o:"$(native_path "$APP_OBJ")"
-g
--gdwarf-5
@"common.ilc.rsp"
EOF

if "$DOTNET" "$CSHARPC_DLL" --ilc @"$WORK/with spaces/rsp/obj.ilc.rsp" > "$WORK/ilc-obj.log" 2>&1 && [[ -f "$APP_OBJ" ]]; then
  if file "$APP_OBJ" | grep -qiE "ELF.*relocatable|Mach-O.*object|COFF|Intel.*object|ARM aarch64"; then
    echo "PASS ilc -o:App$OBJ_EXT emits valid native object"
    pass=$((pass + 1))
  else
    echo "FAIL ilc -o:App$OBJ_EXT: unexpected file type: $(file "$APP_OBJ")"
    fail=$((fail + 1))
  fi

  if [[ -d "$NATIVEAOT_PACK" ]]; then
    PACK_VER="$(ls -1 "$NATIVEAOT_PACK" | grep '^11\.' | sort -V | tail -1 || true)"
    [[ -n "$PACK_VER" ]] && PACK_NATIVE="$NATIVEAOT_PACK/$PACK_VER/runtimes/$HOST_RID/native"
  fi

  CLANG_BIN="$(command -v clang || command -v clang-20 || command -v clang-18 || true)"
  if [[ -n "$CLANG_BIN" ]]; then
    LINKED_BIN="$WORK/with spaces/out/App-linked$EXE_SUFFIX"
    case "$HOST_OS" in
      linux) link_flags=(-lm -pthread -ldl) ;;
      macos)
        link_flags=(-lm -pthread)
        if [[ -n "${PACK_NATIVE:-}" && -f "$PACK_NATIVE/libSystem.Security.Cryptography.Native.Apple.a" ]]; then
          link_flags+=(
            "$PACK_NATIVE/libSystem.Security.Cryptography.Native.Apple.a"
            "-L${SDKROOT:-$(xcrun --sdk macosx --show-sdk-path)}/usr/lib/swift"
            -L/usr/lib/swift
            -Wl,-rpath,/usr/lib/swift
            -lobjc
            -lswiftCore
            -lswiftFoundation
            -framework Security
            -framework CoreFoundation
            -framework Foundation
            -framework CryptoKit
            -framework Network
          )
        fi
        ;;
      windows) link_flags=(-fuse-ld=lld -lole32 -lws2_32 -lntdll -lbcrypt -lssp -rtlib=compiler-rt -unwindlib=libunwind -static) ;;
    esac
    if "$CLANG_BIN" "$APP_OBJ" -o "$LINKED_BIN" "${link_flags[@]}" > "$WORK/clang-link.log" 2>&1; then
      "$LINKED_BIN" > "$WORK/obj-actual.out" 2>&1
      obj_code=$?
      check "ilc -o:App$OBJ_EXT + clang link -> stdout" "$WORK/expected.out" "$WORK/obj-actual.out"
      if [[ $obj_code == "$expected_code" ]]; then
        echo "PASS ilc -o:App$OBJ_EXT + clang link -> exit code ($obj_code)"
        pass=$((pass + 1))
      else
        echo "FAIL ilc -o:App$OBJ_EXT + clang link -> exit code $obj_code, expected $expected_code"
        fail=$((fail + 1))
      fi
    else
      echo "FAIL ilc -o:App$OBJ_EXT clang link"
      sed 's/^/     /' "$WORK/clang-link.log" | head -20
      fail=$((fail + 1))
    fi
  fi
else
  echo "FAIL ilc -o:App$OBJ_EXT compile"
  sed 's/^/     /' "$WORK/ilc-obj.log" | head -30
  fail=$((fail + 1))
fi

# ---------------------------------------------------------------------------
# 4. CSHARPC_ILC_MODE=1, `ilc` executable name dispatch, and general @file.rsp
# ---------------------------------------------------------------------------
ENV_EXE="$WORK/with spaces/out/App-env$EXE_SUFFIX"
cat > "$WORK/with spaces/rsp/env.ilc.rsp" <<EOF
$(native_path "$APP_OBJ_DLL")
-o:$(native_path "$ENV_EXE")
@"common.ilc.rsp"
EOF

if CSHARPC_ILC_MODE=1 "$DOTNET" "$CSHARPC_DLL" @"$WORK/with spaces/rsp/env.ilc.rsp" > "$WORK/ilc-env.log" 2>&1; then
  "$ENV_EXE" > "$WORK/env.out" 2>&1
  env_code=$?
  check "CSHARPC_ILC_MODE=1 @env.ilc.rsp -> stdout" "$WORK/expected.out" "$WORK/env.out"
  if [[ $env_code == "$expected_code" ]]; then
    echo "PASS CSHARPC_ILC_MODE=1 -> exit code ($env_code)"
    pass=$((pass + 1))
  else
    echo "FAIL CSHARPC_ILC_MODE=1 -> exit code $env_code, expected $expected_code"
    fail=$((fail + 1))
  fi
else
  echo "FAIL CSHARPC_ILC_MODE=1 compile"
  sed 's/^/     /' "$WORK/ilc-env.log" | head -20
  fail=$((fail + 1))
fi

# Symlink / renamed `ilc-*` apphost triggers ilc mode automatically via ProcessPath / argv[0].
if [[ $HOST_OS != windows && -x "$CSHARPC_APPHOST" ]]; then
  ln -sf "$CSHARPC_APPHOST" "$WORK/ilc-test$EXE_SUFFIX"
  DOTNET_BIN_RESOLVED="$(readlink -f "$(command -v "$DOTNET")" 2>/dev/null || command -v "$DOTNET")"
  if DOTNET_ROOT="$(dirname "$DOTNET_BIN_RESOLVED")" "$WORK/ilc-test$EXE_SUFFIX" -v > "$WORK/ilc-ver.log" 2>&1 \
     && grep -q "ilc-compat" "$WORK/ilc-ver.log"; then
    echo "PASS executable name 'ilc-test' activates ilc mode"
    pass=$((pass + 1))
  else
    echo "FAIL executable name 'ilc-test' activation"
    cat "$WORK/ilc-ver.log"
    fail=$((fail + 1))
  fi
fi

# General CLI mode @file.rsp (nested rsp + quotes + spaces).
mkdir -p "$WORK/gen src" "$WORK/gen out"
cat > "$WORK/gen src/Hello.cs" <<'CS'
Console.WriteLine("hello from general rsp");
CS
cat > "$WORK/gen-inner.rsp" <<EOF
# General CLI flags
-O2
-o "$(native_path "$WORK/gen out/hello$EXE_SUFFIX")"
EOF
cat > "$WORK/gen-outer.rsp" <<EOF
"$(native_path "$WORK/gen src/Hello.cs")"
@gen-inner.rsp
EOF

if "$DOTNET" "$CSHARPC_DLL" @"$WORK/gen-outer.rsp" > "$WORK/gen-rsp.log" 2>&1; then
  run_expect_zero "$WORK/gen.actual" "$WORK/gen out/hello$EXE_SUFFIX" || true
  printf 'hello from general rsp\n' > "$WORK/gen.expected"
  check "general CLI @file.rsp recursive expansion" "$WORK/gen.expected" "$WORK/gen.actual"
else
  echo "FAIL general CLI @file.rsp compile"
  sed 's/^/     /' "$WORK/gen-rsp.log" | head -20
  fail=$((fail + 1))
fi

# ---------------------------------------------------------------------------
# 5. Feature switches, --runtimeopt, --nostacktracedata, --instruction-set,
#    --nativelib + --exportsfile, and explicit diagnostics
# ---------------------------------------------------------------------------
mkdir -p "$WORK/feat"
cat > "$WORK/feat/Feat.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/feat/Program.cs" <<'CS'
AppContext.TryGetSwitch("Custom.Feature.Enabled", out var enabled);
Console.WriteLine($"feature={enabled}");
Console.WriteLine($"opt={AppContext.GetData("Custom.RuntimeOpt")}");
Console.WriteLine($"knob={AppContext.GetData("Custom.RuntimeKnob")}");
try
{
    throw new InvalidOperationException("boom");
}
catch (Exception ex)
{
    Console.WriteLine($"hasTrace={!string.IsNullOrEmpty(ex.StackTrace)}");
    Console.WriteLine($"msg={ex.Message}");
}
CS

if "$DOTNET" build "$WORK/feat/Feat.csproj" -c Release -v quiet -nologo > "$WORK/feat.log" 2>&1; then
  isa_flag="x86-64-v2"
  [[ $ilc_arch == arm64 ]] && isa_flag="armv8-a"
  if "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/feat/obj/Release/net11.0/Feat.dll" \
       -o:"$WORK/feat/feat$EXE_SUFFIX" \
       --Os \
       --targetos:"$ilc_os" --targetarch:"$ilc_arch" \
       --instruction-set:"$isa_flag" \
       --feature:Custom.Feature.Enabled=true \
       --runtimeopt:Custom.RuntimeOpt=val123 \
       --runtimeknob:Custom.RuntimeKnob=knob456 \
       --nostacktracedata > "$WORK/feat.log" 2>&1; then
    run_expect_zero "$WORK/feat.actual" "$WORK/feat/feat$EXE_SUFFIX" || true
    printf 'feature=True\nopt=val123\nknob=knob456\nhasTrace=False\nmsg=boom\n' > "$WORK/feat.expected"
    check "ilc --feature / --runtimeopt / --nostacktracedata / --instruction-set" "$WORK/feat.expected" "$WORK/feat.actual"
  else
    echo "FAIL ilc feature/nostacktracedata compile"
    sed 's/^/     /' "$WORK/feat.log" | head -20
    fail=$((fail + 1))
  fi

  # --instruction-set:base
  if "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/feat/obj/Release/net11.0/Feat.dll" \
       -o:"$WORK/feat/feat-base$EXE_SUFFIX" \
       --targetos:"$ilc_os" --targetarch:"$ilc_arch" \
       --instruction-set:base \
       --feature:Custom.Feature.Enabled=true \
       --runtimeopt:Custom.RuntimeOpt=val123 \
       --runtimeknob:Custom.RuntimeKnob=knob456 \
       --nostacktracedata > "$WORK/feat-base.log" 2>&1; then
    run_expect_zero "$WORK/feat-base.actual" "$WORK/feat/feat-base$EXE_SUFFIX" || true
    check "ilc --instruction-set:base" "$WORK/feat.expected" "$WORK/feat-base.actual"
  else
    echo "FAIL ilc --instruction-set:base compile"
    sed 's/^/     /' "$WORK/feat-base.log" | head -20
    fail=$((fail + 1))
  fi

  # Unquoted nested @sub dir/nested.ilc.rsp resolved relative to parent .rsp from another CWD.
  mkdir -p "$WORK/rsp parent/sub dir" "$WORK/other cwd"
  cat > "$WORK/rsp parent/sub dir/nested.ilc.rsp" <<EOF
$(native_path "$WORK/feat/obj/Release/net11.0/Feat.dll")
-o:$(native_path "$WORK/feat/feat-nested$EXE_SUFFIX")
--targetos:$ilc_os
--targetarch:$ilc_arch
--feature:Custom.Feature.Enabled=true
--runtimeopt:Custom.RuntimeOpt=val123
--runtimeknob:Custom.RuntimeKnob=knob456
--nostacktracedata
EOF
  cat > "$WORK/rsp parent/parent.ilc.rsp" <<EOF
@sub dir/nested.ilc.rsp
EOF
  if (cd "$WORK/other cwd" && "$DOTNET" "$CSHARPC_DLL" --ilc @"$WORK/rsp parent/parent.ilc.rsp") > "$WORK/feat-nested.log" 2>&1; then
    run_expect_zero "$WORK/feat-nested.actual" "$WORK/feat/feat-nested$EXE_SUFFIX" || true
    check "ilc nested @sub dir/nested.ilc.rsp relative to parent from other cwd" "$WORK/feat.expected" "$WORK/feat-nested.actual"
  else
    echo "FAIL ilc nested @sub dir/nested.ilc.rsp compile"
    sed 's/^/     /' "$WORK/feat-nested.log" | head -20
    fail=$((fail + 1))
  fi

  # Late --ilc inside .rsp alongside unquoted paths containing spaces.
  mkdir -p "$WORK/with spaces/late dir" "$WORK/with spaces/late out"
  cp "$WORK/feat/obj/Release/net11.0/Feat.dll" "$WORK/with spaces/late dir/Feat.dll"
  cat > "$WORK/with spaces/rsp/late.rsp" <<EOF
$(native_path "$WORK/with spaces/late dir/Feat.dll")
-o:$(native_path "$WORK/with spaces/late out/feat-late$EXE_SUFFIX")
--ilc
--targetos:$ilc_os
--targetarch:$ilc_arch
--feature:Custom.Feature.Enabled=true
--runtimeopt:Custom.RuntimeOpt=val123
--runtimeknob:Custom.RuntimeKnob=knob456
--nostacktracedata
EOF
  if "$DOTNET" "$CSHARPC_DLL" @"$WORK/with spaces/rsp/late.rsp" > "$WORK/feat-late.log" 2>&1; then
    run_expect_zero "$WORK/feat-late.actual" "$WORK/with spaces/late out/feat-late$EXE_SUFFIX" || true
    check "late --ilc inside .rsp re-expands unquoted paths with spaces" "$WORK/feat.expected" "$WORK/feat-late.actual"
  else
    echo "FAIL late --ilc inside .rsp compile"
    sed 's/^/     /' "$WORK/feat-late.log" | head -20
    fail=$((fail + 1))
  fi
else
  echo "FAIL dotnet build Feat.csproj"; fail=$((fail + 1))
fi

# NativeLib + --exportsfile in ilc mode.
if [[ $HOST_OS == linux || $HOST_OS == macos || $HOST_OS == windows ]]; then
  nlib_file="libNLib.so"
  [[ $HOST_OS == macos ]] && nlib_file="libNLib.dylib"
  [[ $HOST_OS == windows ]] && nlib_file="NLib.dll"
  mkdir -p "$WORK/nlib"
  cat > "$WORK/nlib/NLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/nlib/Exports.cs" <<'CS'
using System.Runtime.InteropServices;
public static class NativeApi
{
    [UnmanagedCallersOnly(EntryPoint = "ilc_add")]
    public static int Add(int a, int b) => a + b;
}
CS
  if "$DOTNET" build "$WORK/nlib/NLib.csproj" -c Release -v quiet -nologo > "$WORK/nlib.log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" --ilc "$(native_path "$WORK/nlib/obj/Release/net11.0/NLib.dll")" \
          --nativelib --export-unmanaged-entrypoints \
          --exportsfile:"$(native_path "$WORK/nlib/NLib.exports")" \
          -o:"$(native_path "$WORK/nlib/$nlib_file")" > "$WORK/nlib.log" 2>&1 \
     && tr -d '\r' < "$WORK/nlib/NLib.exports" | grep -Eq '(^|[ _])ilc_add(;|$)' \
     && platform_exported_syms "$WORK/nlib/$nlib_file" | grep -qx 'ilc_add'; then
    echo "PASS ilc --nativelib --exportsfile --export-unmanaged-entrypoints"
    pass=$((pass + 1))
  else
    echo "FAIL ilc --nativelib --exportsfile"
    sed 's/^/     /' "$WORK/nlib.log" | head -20
    fail=$((fail + 1))
  fi

  nlib_static="libNLib.a"
  [[ $HOST_OS == windows ]] && nlib_static="NLib.lib"
  ar_tool="ar"; command -v llvm-ar > /dev/null 2>&1 && ar_tool="llvm-ar"
  if "$DOTNET" "$CSHARPC_DLL" --ilc "$(native_path "$WORK/nlib/obj/Release/net11.0/NLib.dll")" \
       --nativelib:static --export-unmanaged-entrypoints \
       -o:"$(native_path "$WORK/nlib/$nlib_static")" > "$WORK/nlib-static.log" 2>&1 \
     && "$ar_tool" t "$WORK/nlib/$nlib_static" | tr -d '\r' | grep -Eq '\.(o|obj)$'; then
    echo "PASS ilc --nativelib:static"
    pass=$((pass + 1))
  else
    echo "FAIL ilc --nativelib:static"
    sed 's/^/     /' "$WORK/nlib-static.log" | head -20
    fail=$((fail + 1))
  fi
fi

# Framework DirectPInvoke filtering + later -o/--emit override + StackTrace.IsSupported=false.
mkdir -p "$WORK/st"
cat > "$WORK/st/St.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/st/Program.cs" <<'CS'
try { throw new InvalidOperationException("st-off"); }
catch (Exception ex) { Console.WriteLine($"{ex.StackTrace != null}:{ex.Message}"); }
CS
if "$DOTNET" build "$WORK/st/St.csproj" -c Release -v quiet -nologo > "$WORK/st.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/st/obj/Release/net11.0/St.dll" \
        --directpinvoke:System.Native \
        --directpinvoke:System.Globalization.Native \
        --feature:System.Diagnostics.StackTrace.IsSupported=false \
        -o:"$WORK/st/St.o" \
        -o:"$WORK/st/St$EXE_SUFFIX" --emit:exe > "$WORK/st.log" 2>&1 \
   && [[ "$("$WORK/st/St$EXE_SUFFIX" | tr -d '\r')" == "False:st-off" ]]; then
  echo "PASS ilc framework DirectPInvoke + output override + StackTrace.IsSupported=false"
  pass=$((pass + 1))
else
  echo "FAIL ilc framework DirectPInvoke + output override + StackTrace.IsSupported=false"
  sed 's/^/     /' "$WORK/st.log" | head -20
  fail=$((fail + 1))
fi

# Explicit diagnostics for unsupported / conflicting modes.
check_fail "diagnostic: --multifile" "not supported by csharpc yet" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --multifile -o:"$WORK/bad.o"
check_fail "diagnostic: -o:app.o --emit exe mismatch" "conflicting output options" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" -o:"$WORK/bad.o" --emit exe
check_fail "diagnostic: unknown instruction set" "unknown or unsupported" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --instruction-set:no_such_isa_xyz -o:"$WORK/bad.o"
check_fail "diagnostic: --instruction-set:-base" "cannot be disabled" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --instruction-set:-base -o:"$WORK/bad.o"
check_fail "diagnostic: missing input assembly" "no input assembly specified" \
  "$DOTNET" "$CSHARPC_DLL" --ilc -O
check_fail "diagnostic: missing response file" "not found" \
  "$DOTNET" "$CSHARPC_DLL" --ilc @"$WORK/does-not-exist.rsp"

cat > "$WORK/cyc-a.rsp" <<EOF
@$(native_path "$WORK/cyc-b.rsp")
EOF
cat > "$WORK/cyc-b.rsp" <<EOF
@$(native_path "$WORK/cyc-a.rsp")
EOF
check_fail "diagnostic: circular response file" "circular response file" \
  "$DOTNET" "$CSHARPC_DLL" @"$WORK/cyc-a.rsp"

# --order + --method-layout:explicit reorders emitted functions in native code.
mkdir -p "$WORK/ord"
cat > "$WORK/ord/OrderIlc.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/ord/Program.cs" <<'CS'
using System.Runtime.CompilerServices;

unsafe class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Alpha() => 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Beta() => 2;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Gamma() => 3;

    static int Main()
    {
        delegate*<int> a = &Alpha, b = &Beta, c = &Gamma;
        Console.WriteLine($"{(nint)c < (nint)a && (nint)a < (nint)b}:{a() + b() + c()}");
        return 0;
    }
}
CS
cat > "$WORK/ord/order.txt" <<'TXT'
# NativeAOT assembly-qualified and unprefixed symbol ordering
OrderIlc_Program__Gamma
Program__Alpha
OrderIlc_Program__Beta
TXT
if "$DOTNET" build "$WORK/ord/OrderIlc.csproj" -c Release -v quiet -nologo > "$WORK/ord.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ord/obj/Release/net11.0/OrderIlc.dll" \
        --method-layout:explicit \
        --order:"$WORK/ord/order.txt" \
        -o:"$WORK/ord/OrderIlc$EXE_SUFFIX" --emit:exe > "$WORK/ord.log" 2>&1 \
   && [[ "$("$WORK/ord/OrderIlc$EXE_SUFFIX" | tr -d '\r')" == "True:6" ]]; then
  echo "PASS ilc --order + --method-layout:explicit reorders native functions"
  pass=$((pass + 1))
else
  echo "FAIL ilc --order + --method-layout:explicit reorders native functions"
  sed 's/^/     /' "$WORK/ord.log" | head -20
  fail=$((fail + 1))
fi

# Unprefixed exact match beats assembly-prefix stripping when assembly name equals namespace prefix.
mkdir -p "$WORK/ord-asm"
cat > "$WORK/ord-asm/App.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/ord-asm/Program.cs" <<'CS'
using System.Runtime.CompilerServices;

class Box
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Foo() => 2;
}

namespace App
{
    class Box
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Foo() => 1;
    }
}

unsafe class Runner
{
    static int Main()
    {
        delegate*<int> nsFoo = &global::App.Box.Foo;
        delegate*<int> topFoo = &global::Box.Foo;
        Console.WriteLine($"{(nint)nsFoo < (nint)topFoo}:{nsFoo() + topFoo()}");
        return 0;
    }
}
CS
cat > "$WORK/ord-asm/order.txt" <<'TXT'
App_Box__Foo
Box__Foo
TXT
if "$DOTNET" build "$WORK/ord-asm/App.csproj" -c Release -v quiet -nologo > "$WORK/ord-asm.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ord-asm/obj/Release/net11.0/App.dll" \
        --order:"$WORK/ord-asm/order.txt" \
        -o:"$WORK/ord-asm/App$EXE_SUFFIX" --emit:exe > "$WORK/ord-asm.log" 2>&1 \
   && [[ "$("$WORK/ord-asm/App$EXE_SUFFIX" | tr -d '\r')" == "True:3" ]]; then
  echo "PASS ilc --order prefers unprefixed namespace match over assembly prefix stripping"
  pass=$((pass + 1))
else
  echo "FAIL ilc --order prefers unprefixed namespace match over assembly prefix stripping"
  sed 's/^/     /' "$WORK/ord-asm.log" | head -20
  fail=$((fail + 1))
fi

# ServerGarbageCollection / IsServerGC via --runtimeknob:System.GC.Server=true and --runtimeopt:gcServer=1, plus DOTNET_gcServer=0 override.
mkdir -p "$WORK/gc"
cat > "$WORK/gc/GcIlc.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/gc/Program.cs" <<'CS'
using System.Runtime;
Console.WriteLine($"{GCSettings.IsServerGC == (Environment.ProcessorCount > 1)}:{GCSettings.IsServerGC}");
CS
if "$DOTNET" build "$WORK/gc/GcIlc.csproj" -c Release -v quiet -nologo > "$WORK/gc.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/gc/obj/Release/net11.0/GcIlc.dll" \
        --runtimeknob:System.GC.Server=true \
        -o:"$WORK/gc/GcKnob$EXE_SUFFIX" --emit:exe > "$WORK/gc.log" 2>&1 \
   && [[ "$("$WORK/gc/GcKnob$EXE_SUFFIX" | tr -d '\r')" == True:* ]] \
   && [[ "$(DOTNET_gcServer=0 "$WORK/gc/GcKnob$EXE_SUFFIX" | tr -d '\r')" == *:False ]] \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/gc/obj/Release/net11.0/GcIlc.dll" \
        --runtimeopt:gcServer=1 \
        -o:"$WORK/gc/GcOpt$EXE_SUFFIX" --emit:exe > "$WORK/gc.log" 2>&1 \
   && [[ "$("$WORK/gc/GcOpt$EXE_SUFFIX" | tr -d '\r')" == True:* ]] \
   && [[ "$(COMPlus_gcServer=0 "$WORK/gc/GcOpt$EXE_SUFFIX" | tr -d '\r')" == *:False ]]; then
  echo "PASS ilc GCSettings.IsServerGC via --runtimeknob, --runtimeopt:gcServer=1, and env override"
  pass=$((pass + 1))
else
  echo "FAIL ilc GCSettings.IsServerGC via --runtimeknob, --runtimeopt:gcServer=1, and env override"
  sed 's/^/     /' "$WORK/gc.log" | head -20
  fail=$((fail + 1))
fi

# ILLink substitutions via --substitution: embedded ILLink.Substitutions.xml + external overrides, fields, dead catch/finally, and resource removal.
mkdir -p "$WORK/subst"
cat > "$WORK/subst/SubstApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>SubstApp</AssemblyName>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <EmbeddedResource Include="ILLink.Substitutions.xml"><LogicalName>ILLink.Substitutions.xml</LogicalName></EmbeddedResource>
    <EmbeddedResource Include="a.txt"><LogicalName>RemovedEmbedded</LogicalName></EmbeddedResource>
    <EmbeddedResource Include="b.txt"><LogicalName>RemovedExternal</LogicalName></EmbeddedResource>
    <EmbeddedResource Include="c.txt"><LogicalName>KeptResource</LogicalName></EmbeddedResource>
  </ItemGroup>
</Project>
XML
printf 'a' > "$WORK/subst/a.txt"
printf 'b' > "$WORK/subst/b.txt"
printf 'c' > "$WORK/subst/c.txt"
cat > "$WORK/subst/ILLink.Substitutions.xml" <<'XML'
<linker>
  <type fullname="SubstTarget">
    <method signature="System.Boolean IsOn()" body="stub" />
    <method signature="System.Int32 GetCookie()" body="stub" value="42" />
    <field name="s_flag" value="false" />
  </type>
  <resource name="RemovedEmbedded" action="remove" />
</linker>
XML
cat > "$WORK/subst/ext.xml" <<'XML'
<linker>
  <assembly fullname="SubstApp">
    <type fullname="SubstTarget">
      <method signature="System.Int32 GetCookie()" body="stub" value="100" />
    </type>
    <resource name="RemovedExternal" action="remove" />
  </assembly>
</linker>
XML
cat > "$WORK/subst/Program.cs" <<'CS'
using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

Console.WriteLine(SubstTarget.Run());

static class SubstTarget
{
    static bool IsOn() => true;
    static int GetCookie() => 7;
    static bool s_flag = true;
    class DeadInIf { }
    class DeadInCatch { }
    class DeadInFinally { }

    public static string Run()
    {
        if (IsOn()) EnsurePresent(typeof(DeadInIf));
        if (IsOn()) { try { throw null!; } catch (NullReferenceException) { EnsurePresent(typeof(DeadInCatch)); } }
        try { } finally { if (IsOn()) EnsurePresent(typeof(DeadInFinally)); }
        if (s_flag) EnsurePresent(typeof(DeadInIf));
        bool anyDead = HasNested(typeof(SubstTarget), "DeadInIf")
            || HasNested(typeof(SubstTarget), "DeadInCatch")
            || HasNested(typeof(SubstTarget), "DeadInFinally");
        string res = string.Join(",", Assembly.GetExecutingAssembly().GetManifestResourceNames());
        string cultureLoad;
        try { _ = Assembly.Load("SubstApp, Culture=fr"); cultureLoad = "OK"; }
        catch (Exception ex) { cultureLoad = ex.GetType().Name; }
        return $"{IsOn()}:{GetCookie()}:{s_flag}:{anyDead}:{res}:{cultureLoad}";
    }

    static bool HasNested(Type t, string name) => t.GetNestedType(name, BindingFlags.NonPublic) != null;

    static void EnsurePresent([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type t) => _ = t.GetConstructors().Length;
}
CS
if "$DOTNET" build "$WORK/subst/SubstApp.csproj" -c Release -v quiet -nologo > "$WORK/subst.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/subst/obj/Release/net11.0/SubstApp.dll" \
        --substitution:"$WORK/subst/ext.xml" \
        -o:"$WORK/subst/SubstApp$EXE_SUFFIX" --emit:exe > "$WORK/subst.log" 2>&1 \
   && [[ "$("$WORK/subst/SubstApp$EXE_SUFFIX" | tr -d '\r')" == "False:100:False:False:KeptResource:FileNotFoundException" ]]; then
  echo "PASS ilc --substitution folds stubs/fields, prunes dead branches/handlers, strips resources, and applies overrides"
  pass=$((pass + 1))
else
  echo "FAIL ilc --substitution"
  sed 's/^/     /' "$WORK/subst.log" | head -20
  fail=$((fail + 1))
fi

# Additional diagnostics for --feature, --method-layout, --order, --descriptor, and --substitution.
check_fail "diagnostic: --feature invalid bool" "expected --feature:Key=true|false" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --feature:Foo=bar -o:"$WORK/bad.o"
check_fail "diagnostic: --method-layout invalid" "unknown --method-layout" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --method-layout:bogus -o:"$WORK/bad.o"
check_fail "diagnostic: --order missing file" "not found" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --order:"$WORK/does-not-exist.order" -o:"$WORK/bad$EXE_SUFFIX" --emit:exe
check_fail "diagnostic: --descriptor missing file" "not found" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --descriptor:"$WORK/does-not-exist.xml" -o:"$WORK/bad.o"
check_fail "diagnostic: --substitution missing file" "not found" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --substitution:"$WORK/does-not-exist.xml" -o:"$WORK/bad.o"
printf '<linker/>\n' > "$WORK/empty.xml"
check_fail "diagnostic: --descriptor unsupported" "not supported by csharpc yet" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --descriptor:"$WORK/empty.xml" -o:"$WORK/bad.o"
printf '<linker\n' > "$WORK/bad-subst.xml"
check_fail "diagnostic: --substitution invalid XML" "invalid XML" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --substitution:"$WORK/bad-subst.xml" -o:"$WORK/bad.o"
if [[ $HOST_OS != windows ]]; then
  check_fail "diagnostic: --order with --emit obj unsupported" "not supported by csharpc yet" \
    "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --order:"$WORK/ord/order.txt" -o:"$WORK/bad-ord.o"
  check_fail "diagnostic: --order with --nativelib static unsupported" "not supported by csharpc yet" \
    "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --order:"$WORK/ord/order.txt" --nativelib:static -o:"$WORK/bad-ord.a"
fi

# --export-dynamic-symbol: NativeAOT runtime symbols (with COFF ,DATA suffix), CustomSym,DATA, HIDDEN promotion, and invalid suffixes.
check_fail "diagnostic: --export-dynamic-symbol invalid suffix" "disallowed character U+002C" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --export-dynamic-symbol:Bad,OTHER -o:"$WORK/bad-eds.o"
check_fail "diagnostic: --export-dynamic-symbol empty before ,DATA" "cannot be empty" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --export-dynamic-symbol:,DATA -o:"$WORK/bad-eds.o"
check_fail "diagnostic: --export-dynamic-symbol embedded comma before ,DATA" "disallowed character U+002C" \
  "$DOTNET" "$CSHARPC_DLL" --ilc "$APP_OBJ_DLL" --export-dynamic-symbol:A,B,DATA -o:"$WORK/bad-eds.o"
mkdir -p "$WORK/eds"
cat > "$WORK/eds/EdsApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/eds/Program.cs" <<'CS'
using System.Runtime.InteropServices;

Console.WriteLine("ok");

static class EdsExports
{
    [UnmanagedCallersOnly(EntryPoint = "hidden_promoted_sym")]
    public static int HiddenPromoted(int x) => x + 1;
}
CS
if "$DOTNET" build "$WORK/eds/EdsApp.csproj" -c Release -v quiet -nologo > "$WORK/eds-skip.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/eds/obj/Release/net11.0/EdsApp.dll" \
        --export-dynamic-symbol:DotNetRuntimeContractDescriptor,DATA \
        --export-dynamic-symbol:DotNetRuntimeDebugHeader,DATA \
        -o:"$WORK/eds-skip$OBJ_EXT" > "$WORK/eds-skip.log" 2>&1 \
   && [[ ! -s "$WORK/eds-skip.log" ]]; then
  echo "PASS ilc --export-dynamic-symbol skips NativeAOT runtime ,DATA symbols silently"
  pass=$((pass + 1))
else
  echo "FAIL ilc --export-dynamic-symbol skips NativeAOT runtime ,DATA symbols silently"
  sed 's/^/     /' "$WORK/eds-skip.log" | head -20
  fail=$((fail + 1))
fi
printf 'int CustomSym = 42;\n' > "$WORK/eds/custom.c"
AR_BIN="$(command -v llvm-ar || command -v ar || true)"
if [[ -n "${CLANG_BIN:-}" && -n "$AR_BIN" && -f "$WORK/eds/obj/Release/net11.0/EdsApp.dll" ]]; then
  if "$CLANG_BIN" -c "$WORK/eds/custom.c" -o "$WORK/eds/custom.o" > "$WORK/eds.log" 2>&1 \
     && "$AR_BIN" rcs "$WORK/eds/libcustom.a" "$WORK/eds/custom.o" >> "$WORK/eds.log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/eds/obj/Release/net11.0/EdsApp.dll" \
          --native-library:"$WORK/eds/libcustom.a" \
          --generateunmanagedentrypoints:EdsApp,HIDDEN \
          --export-dynamic-symbol:CustomSym,DATA \
          --export-dynamic-symbol:hidden_promoted_sym \
          --exportsfile:"$WORK/eds/custom.exports" \
          -o:"$WORK/eds/EdsApp$EXE_SUFFIX" --emit:exe -O > "$WORK/eds.log" 2>&1 \
     && [[ ! -s "$WORK/eds.log" ]]; then
    eds_ok=0
    case "$HOST_OS" in
      windows) grep -qFx '   CustomSym DATA' "$WORK/eds/custom.exports" \
                 && grep -qFx '   hidden_promoted_sym' "$WORK/eds/custom.exports" && eds_ok=1 ;;
      macos)   grep -qFx '_CustomSym' "$WORK/eds/custom.exports" \
                 && grep -qFx '_hidden_promoted_sym' "$WORK/eds/custom.exports" && eds_ok=1 ;;
      *)       # Capture nm -D before grep -q so set -o pipefail does not turn an early grep match into SIGPIPE (141).
               eds_nm="$(nm -D "$WORK/eds/EdsApp$EXE_SUFFIX")"
               grep -qE '^[[:space:]]+CustomSym;$' "$WORK/eds/custom.exports" \
                 && grep -qE '^[[:space:]]+hidden_promoted_sym;$' "$WORK/eds/custom.exports" \
                 && grep -qE ' D CustomSym(@@V1\.0)?$' <<< "$eds_nm" \
                 && grep -qE ' T hidden_promoted_sym(@@V1\.0)?$' <<< "$eds_nm" && eds_ok=1 ;;
    esac
    if [[ $eds_ok == 1 ]]; then
      echo "PASS ilc --export-dynamic-symbol:CustomSym,DATA and HIDDEN promotion export symbols"
      pass=$((pass + 1))
    else
      echo "FAIL ilc --export-dynamic-symbol:CustomSym,DATA and HIDDEN promotion mismatch"
      sed 's/^/     /' "$WORK/eds/custom.exports" | head -20
      fail=$((fail + 1))
    fi
  else
    echo "FAIL ilc --export-dynamic-symbol:CustomSym,DATA and HIDDEN promotion build"
    sed 's/^/     /' "$WORK/eds.log" | head -20
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# --typemap-entry-assembly and --root (#1176)
# ---------------------------------------------------------------------------
mkdir -p "$WORK/tm/CustomMapAsm" "$WORK/tm/RootedLib" "$WORK/tm/TmApp"
cat > "$WORK/tm/CustomMapAsm/CustomMapAsm.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/tm/CustomMapAsm/Map.cs" <<'CS'
using System.Runtime.InteropServices;
[assembly: TypeMap<CustomMapAsm.Group>("custom-key", typeof(CustomMapAsm.TargetType))]
namespace CustomMapAsm;
public class Group { }
public class TargetType { }
CS
cat > "$WORK/tm/RootedLib/RootedLib.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/tm/RootedLib/Hidden.cs" <<'CS'
namespace RootedLib;
public class HiddenType
{
    public static string Greet() => "rooted-ok";
}
CS
cat > "$WORK/tm/TmApp/TmApp.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../CustomMapAsm/CustomMapAsm.csproj" />
    <ProjectReference Include="../RootedLib/RootedLib.csproj" />
  </ItemGroup>
</Project>
PROJ
cat > "$WORK/tm/TmApp/Program.cs" <<'CS'
using System;
using System.Runtime.InteropServices;
using CustomMapAsm;

var map = TypeMapping.GetOrCreateExternalTypeMapping<Group>();
Console.WriteLine(map.TryGetValue("custom-key", out var t) ? t.FullName : "MISSING");
var rooted = Type.GetType("RootedLib.HiddenType, RootedLib");
Console.WriteLine(rooted?.FullName ?? "UNROOTED");
CS
printf 'CustomMapAsm.TargetType\nRootedLib.HiddenType\n' > "$WORK/tm/expected.out"
if "$DOTNET" build "$WORK/tm/TmApp/TmApp.csproj" -c Release -v quiet -nologo > "$WORK/tm.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/tm/TmApp/bin/Release/net11.0/TmApp.dll" \
        -r:"$WORK/tm/TmApp/bin/Release/net11.0/CustomMapAsm.dll" \
        -r:"$WORK/tm/TmApp/bin/Release/net11.0/RootedLib.dll" \
        --typemap-entry-assembly:CustomMapAsm \
        --root:RootedLib \
        -o:"$WORK/tm/TmApp.out$EXE_SUFFIX" > "$WORK/tm-compile.log" 2>&1 \
   && ! grep -qE "typemap-entry-assembly is not supported|--root is not supported" "$WORK/tm-compile.log" \
   && "$WORK/tm/TmApp.out$EXE_SUFFIX" 2>&1 | tr -d '\r' > "$WORK/tm-actual.out"; then
  check "ilc --typemap-entry-assembly and --root resolve external map and keep rooted type" "$WORK/tm/expected.out" "$WORK/tm-actual.out"
else
  echo "FAIL ilc --typemap-entry-assembly and --root"
  sed 's/^/     /' "$WORK/tm.log" "$WORK/tm-compile.log" 2>/dev/null | head -30
  fail=$((fail + 1))
fi
cp "$WORK/tm/TmApp/bin/Release/net11.0/RootedLib.dll" "$WORK/tm/RenamedRootFile.dll"
if "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/tm/TmApp/bin/Release/net11.0/TmApp.dll" \
     -r:"$WORK/tm/TmApp/bin/Release/net11.0/CustomMapAsm.dll" \
     --typemap-entry-assembly:CustomMapAsm \
     --root:"$WORK/tm/RenamedRootFile.dll" \
     -o:"$WORK/tm/TmAppRenamed.out$EXE_SUFFIX" > "$WORK/tm-renamed.log" 2>&1 \
   && "$WORK/tm/TmAppRenamed.out$EXE_SUFFIX" 2>&1 | tr -d '\r' > "$WORK/tm-renamed-actual.out"; then
  check "ilc --root:<path> roots by assembly identity even when filename differs" "$WORK/tm/expected.out" "$WORK/tm-renamed-actual.out"
else
  echo "FAIL ilc --root:<path> with renamed file"
  sed 's/^/     /' "$WORK/tm-renamed.log" 2>/dev/null | head -30
  fail=$((fail + 1))
fi

# ---------------------------------------------------------------------------
# Synthetic PEAssemblyBuilder-style typemap DLLs (dotnet/android, #1204):
# - AssemblyRefs to System.Runtime / System.Runtime.InteropServices with NO PublicKeyToken
# - Self-qualified names, unreferenced assemblies, multi-arg closed generics with ", " spacing,
#   nested proxy types, self-applied custom attribute proxy instantiation -> proxy map fixed point
# - Negative checks: duplicate key throws BadImageFormatException, missing target throws FileNotFoundException
# ---------------------------------------------------------------------------
mkdir -p "$WORK/tma/Contracts" "$WORK/tma/App" "$WORK/tma/ExtraPeers" "$WORK/tma/Gen" "$WORK/tma/Host"
cat > "$WORK/tma/Contracts/Contracts.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/tma/Contracts/Contracts.cs" <<'CS'
namespace AndroidFake;

public abstract class PeerProxy : System.Attribute
{
    public abstract object CreateInstance();
}

public class TypeMapGroup { }
CS
cat > "$WORK/tma/App/App.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Contracts/Contracts.csproj" />
  </ItemGroup>
</Project>
PROJ
cat > "$WORK/tma/App/Peers.cs" <<'CS'
namespace App;

public class MainActivity { }
CS
cat > "$WORK/tma/ExtraPeers/ExtraPeers.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/tma/ExtraPeers/Peers.cs" <<'CS'
namespace Extra;

public class UsedPeer { }
public class UnusedPeer { }
public class Box<T1, T2> { }
CS
cat > "$WORK/tma/Gen/Gen.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/tma/Gen/Program.cs" <<'CS'
using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

static class EmitFakeAndroidTypeMaps
{
    static void Main(string[] args)
    {
        var outDir = args[0];
        EmitEntryAsm(Path.Combine(outDir, "_Fake.Android.TypeMaps.dll"), "_Fake.Android.TypeMaps", "_Fake.App.TypeMap");
        EmitEntryAsm(Path.Combine(outDir, "_Fake.Missing.TypeMaps.dll"), "_Fake.Missing.TypeMaps", "_No.Such.Assembly");
        EmitPayloadAsm(Path.Combine(outDir, "_Fake.App.TypeMap.dll"), "_Fake.App.TypeMap", duplicateKey: false);
        EmitPayloadAsm(Path.Combine(outDir, "_Fake.Dup.TypeMap.dll"), "_Fake.Dup.TypeMap", duplicateKey: true);
        EmitEntryAsm(Path.Combine(outDir, "_Fake.Dup.Entry.dll"), "_Fake.Dup.Entry", "_Fake.Dup.TypeMap");
    }

    static MemberReferenceHandle AddTypeMapCtor(MetadataBuilder md, AssemblyReferenceHandle interopRef, AssemblyReferenceHandle runtimeRef,
        TypeReferenceHandle groupRef, string attrName, int paramCount, bool firstIsType)
    {
        var attrRef = md.AddTypeReference(interopRef, md.GetOrAddString("System.Runtime.InteropServices"), md.GetOrAddString(attrName));
        var sysTypeRef = md.AddTypeReference(runtimeRef, md.GetOrAddString("System"), md.GetOrAddString("Type"));
        var specBlob = new BlobBuilder();
        new BlobEncoder(specBlob).TypeSpecificationSignature()
            .GenericInstantiation(attrRef, 1, isValueType: false)
            .AddArgument().Type(groupRef, isValueType: false);
        var specHandle = md.AddTypeSpecification(md.GetOrAddBlob(specBlob));

        var sig = new BlobBuilder();
        new BlobEncoder(sig).MethodSignature(isInstanceMethod: true)
            .Parameters(paramCount,
                ret => ret.Void(),
                ps =>
                {
                    if (firstIsType)
                        ps.AddParameter().Type().Type(sysTypeRef, isValueType: false);
                    else
                        ps.AddParameter().Type().String();
                    if (paramCount >= 2)
                        ps.AddParameter().Type().Type(sysTypeRef, isValueType: false);
                    if (paramCount >= 3)
                        ps.AddParameter().Type().Type(sysTypeRef, isValueType: false);
                });
        return md.AddMemberReference(specHandle, md.GetOrAddString(".ctor"), md.GetOrAddBlob(sig));
    }

    static BlobHandle AttrStrings(MetadataBuilder md, params string[] values)
    {
        var b = new BlobBuilder();
        b.WriteUInt16(1);
        foreach (var v in values) b.WriteSerializedString(v);
        b.WriteUInt16(0);
        return md.GetOrAddBlob(b);
    }

    static void WritePe(MetadataBuilder md, BlobBuilder il, string path)
    {
        var peHeader = new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll);
        var peBuilder = new ManagedPEBuilder(peHeader, new MetadataRootBuilder(md), il);
        var outBlob = new BlobBuilder();
        peBuilder.Serialize(outBlob);
        using var fs = File.Create(path);
        outBlob.WriteContentTo(fs);
    }

    static void EmitEntryAsm(string path, string asmName, string targetAsm)
    {
        var md = new MetadataBuilder();
        md.AddModule(0, md.GetOrAddString(asmName + ".dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
        var asmDef = md.AddAssembly(md.GetOrAddString(asmName), new Version(0, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
        // Deliberately omit PublicKeyToken (default) just like dotnet/android's PEAssemblyBuilder.
        var runtimeRef = md.AddAssemblyReference(md.GetOrAddString("System.Runtime"), new Version(11, 0, 0, 0), default, default, 0, default);
        var interopRef = md.AddAssemblyReference(md.GetOrAddString("System.Runtime.InteropServices"), new Version(11, 0, 0, 0), default, default, 0, default);
        var contractsRef = md.AddAssemblyReference(md.GetOrAddString("Contracts"), new Version(1, 0, 0, 0), default, default, 0, default);
        var groupRef = md.AddTypeReference(contractsRef, md.GetOrAddString("AndroidFake"), md.GetOrAddString("TypeMapGroup"));

        var ctor = AddTypeMapCtor(md, interopRef, runtimeRef, groupRef, "TypeMapAssemblyTargetAttribute`1", 1, firstIsType: false);
        md.AddCustomAttribute(asmDef, ctor, AttrStrings(md, targetAsm));
        WritePe(md, new BlobBuilder(), path);
    }

    static void EmitPayloadAsm(string path, string asmName, bool duplicateKey)
    {
        var md = new MetadataBuilder();
        md.AddModule(0, md.GetOrAddString(asmName + ".dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
        var asmDef = md.AddAssembly(md.GetOrAddString(asmName), new Version(0, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
        // Deliberately omit PublicKeyToken on System.Runtime and System.Runtime.InteropServices
        // and use Version(0, 0, 0, 0) like dotnet/android's PEAssemblyBuilder,
        // and deliberately do NOT add an AssemblyRef to "ExtraPeers" (passed only via -r).
        var runtimeRef = md.AddAssemblyReference(md.GetOrAddString("System.Runtime"), new Version(0, 0, 0, 0), default, default, 0, default);
        var interopRef = md.AddAssemblyReference(md.GetOrAddString("System.Runtime.InteropServices"), new Version(0, 0, 0, 0), default, default, 0, default);
        var contractsRef = md.AddAssemblyReference(md.GetOrAddString("Contracts"), new Version(1, 0, 0, 0), default, default, 0, default);
        var appRef = md.AddAssemblyReference(md.GetOrAddString("App"), new Version(1, 0, 0, 0), default, default, 0, default);

        var objRef = md.AddTypeReference(runtimeRef, md.GetOrAddString("System"), md.GetOrAddString("Object"));
        var groupRef = md.AddTypeReference(contractsRef, md.GetOrAddString("AndroidFake"), md.GetOrAddString("TypeMapGroup"));
        var peerProxyRef = md.AddTypeReference(contractsRef, md.GetOrAddString("AndroidFake"), md.GetOrAddString("PeerProxy"));
        var mainActRef = md.AddTypeReference(appRef, md.GetOrAddString("App"), md.GetOrAddString("MainActivity"));

        var emptyCtorSig = new BlobBuilder();
        new BlobEncoder(emptyCtorSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
        var emptyCtorSigBlob = md.GetOrAddBlob(emptyCtorSig);
        var peerProxyCtor = md.AddMemberReference(peerProxyRef, md.GetOrAddString(".ctor"), emptyCtorSigBlob);
        var mainActCtor = md.AddMemberReference(mainActRef, md.GetOrAddString(".ctor"), emptyCtorSigBlob);
        var objCtor = md.AddMemberReference(objRef, md.GetOrAddString(".ctor"), emptyCtorSigBlob);

        var createSig = new BlobBuilder();
        new BlobEncoder(createSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Type().Object(), _ => { });
        var createSigBlob = md.GetOrAddBlob(createSig);

        md.AddTypeDefinition(0, default, md.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var il = new BlobBuilder();
        var bodyEncoder = new MethodBodyStreamEncoder(il);

        var ctorIl = new BlobBuilder();
        var cg = new InstructionEncoder(ctorIl);
        cg.OpCode(ILOpCode.Ldarg_0);
        cg.Call(peerProxyCtor);
        cg.OpCode(ILOpCode.Ret);
        var ctorOff = bodyEncoder.AddMethodBody(cg);

        var objCtorIl = new BlobBuilder();
        var ocg = new InstructionEncoder(objCtorIl);
        ocg.OpCode(ILOpCode.Ldarg_0);
        ocg.Call(objCtor);
        ocg.OpCode(ILOpCode.Ret);
        var objCtorOff = bodyEncoder.AddMethodBody(ocg);

        var createIl = new BlobBuilder();
        var cr = new InstructionEncoder(createIl);
        cr.OpCode(ILOpCode.Newobj);
        cr.Token(mainActCtor);
        cr.OpCode(ILOpCode.Ret);
        var createOff = bodyEncoder.AddMethodBody(cr);

        // Emit sealed class _TypeMap.MainActivity_Proxy : PeerProxy with self-applied [_TypeMap.MainActivity_Proxy]
        var proxyCtor = md.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL, md.GetOrAddString(".ctor"), emptyCtorSigBlob, ctorOff, MetadataTokens.ParameterHandle(1));
        md.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            MethodImplAttributes.IL, md.GetOrAddString("CreateInstance"), createSigBlob, createOff, MetadataTokens.ParameterHandle(1));
        var proxyTd = md.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            md.GetOrAddString("_TypeMap"), md.GetOrAddString("MainActivity_Proxy"), peerProxyRef,
            MetadataTokens.FieldDefinitionHandle(1), proxyCtor);
        // Self-applied attribute matching dotnet/android TrimmableTypeMap.
        var selfAttrBlob = new BlobBuilder();
        selfAttrBlob.WriteUInt16(1);
        selfAttrBlob.WriteUInt16(0);
        md.AddCustomAttribute(proxyTd, proxyCtor, md.GetOrAddBlob(selfAttrBlob));

        // Emit nested proxy _TypeMap.Outer+NestedProxy : System.Object
        var outerCtor = md.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL, md.GetOrAddString(".ctor"), emptyCtorSigBlob, objCtorOff, MetadataTokens.ParameterHandle(1));
        var outerTd = md.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.BeforeFieldInit,
            md.GetOrAddString("_TypeMap"), md.GetOrAddString("Outer"), objRef,
            MetadataTokens.FieldDefinitionHandle(1), outerCtor);
        var nestedCtor = md.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL, md.GetOrAddString(".ctor"), emptyCtorSigBlob, objCtorOff, MetadataTokens.ParameterHandle(1));
        var nestedTd = md.AddTypeDefinition(TypeAttributes.NestedPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            default, md.GetOrAddString("NestedProxy"), objRef,
            MetadataTokens.FieldDefinitionHandle(1), nestedCtor);
        md.AddNestedType(nestedTd, outerTd);

        // Assembly-level typemap attributes (without PublicKeyToken in System.Runtime / InteropServices refs)
        var tm2 = AddTypeMapCtor(md, interopRef, runtimeRef, groupRef, "TypeMapAttribute`1", 2, firstIsType: false);
        var tm3 = AddTypeMapCtor(md, interopRef, runtimeRef, groupRef, "TypeMapAttribute`1", 3, firstIsType: false);
        var assoc = AddTypeMapCtor(md, interopRef, runtimeRef, groupRef, "TypeMapAssociationAttribute`1", 2, firstIsType: true);

        md.AddCustomAttribute(asmDef, tm2, AttrStrings(md, "com/example/MainActivity", $"_TypeMap.MainActivity_Proxy, {asmName}"));
        md.AddCustomAttribute(asmDef, tm2, AttrStrings(md, "com/example/Nested", $"_TypeMap.Outer+NestedProxy, {asmName}"));
        md.AddCustomAttribute(asmDef, tm2, AttrStrings(md, "com/example/Generic", "Extra.Box`2[[System.Int32, System.Runtime], [System.String, System.Runtime]], ExtraPeers"));
        md.AddCustomAttribute(asmDef, tm3, AttrStrings(md, "com/example/Used", "Extra.UsedPeer, ExtraPeers", "Extra.UsedPeer, ExtraPeers"));
        md.AddCustomAttribute(asmDef, tm3, AttrStrings(md, "com/example/Unused", "Extra.UnusedPeer, ExtraPeers", "Extra.UnusedPeer, ExtraPeers"));
        if (duplicateKey)
            md.AddCustomAttribute(asmDef, tm2, AttrStrings(md, "com/example/MainActivity", $"_TypeMap.Outer+NestedProxy, {asmName}"));
        md.AddCustomAttribute(asmDef, assoc, AttrStrings(md, "App.MainActivity, App", $"_TypeMap.MainActivity_Proxy, {asmName}"));

        WritePe(md, il, path);
    }
}
CS
cat > "$WORK/tma/Host/Host.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Contracts/Contracts.csproj" />
    <ProjectReference Include="../App/App.csproj" />
    <ProjectReference Include="../ExtraPeers/ExtraPeers.csproj" />
  </ItemGroup>
</Project>
PROJ
cat > "$WORK/tma/Host/Program.cs" <<'CS'
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using AndroidFake;
using Extra;

GC.KeepAlive(typeof(UsedPeer));
try
{
    var ext = TypeMapping.GetOrCreateExternalTypeMapping<TypeMapGroup>();
    Console.WriteLine($"ext-main={ext["com/example/MainActivity"].FullName}");
    Console.WriteLine($"ext-nested={ext["com/example/Nested"].FullName}");
    Console.WriteLine($"ext-generic={ext["com/example/Generic"].FullName}");
    Console.WriteLine($"ext-used={ext["com/example/Used"].FullName}");
    Console.WriteLine($"ext-unused={ext.TryGetValue("com/example/Unused", out _)}");
    var proxyAttr = ext["com/example/MainActivity"].GetCustomAttribute<PeerProxy>();
    var created = proxyAttr!.CreateInstance();
    Console.WriteLine($"created={created.GetType().FullName}");
    var proxy = TypeMapping.GetOrCreateProxyTypeMapping<TypeMapGroup>();
    Console.WriteLine($"proxy-main={proxy[created.GetType()].FullName}");
}
catch (Exception ex)
{
    Console.WriteLine($"EX:{ex.GetType().Name}");
}
CS
cat > "$WORK/tma/expected-norm.out" <<'EOF'
ext-main=_TypeMap.MainActivity_Proxy
ext-nested=_TypeMap.Outer+NestedProxy
ext-generic=Extra.Box`2
ext-used=Extra.UsedPeer
ext-unused=False
created=App.MainActivity
proxy-main=_TypeMap.MainActivity_Proxy
EOF
printf 'EX:FileNotFoundException\n' > "$WORK/tma/expected-missing.out"
printf 'EX:BadImageFormatException\n' > "$WORK/tma/expected-dup.out"
if "$DOTNET" build "$WORK/tma/Gen/Gen.csproj" -c Release -m:1 --disable-build-servers -v quiet -nologo > "$WORK/tma-gen.log" 2>&1 \
   && "$DOTNET" build "$WORK/tma/Host/Host.csproj" -c Release -m:1 --disable-build-servers -v quiet -nologo > "$WORK/tma-host.log" 2>&1 \
   && mkdir -p "$WORK/tma/pe" \
   && "$DOTNET" "$WORK/tma/Gen/bin/Release/net11.0/Gen.dll" "$WORK/tma/pe" > "$WORK/tma-emit.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/tma/Host/bin/Release/net11.0/Host.dll" \
        -r:"$WORK/tma/Host/bin/Release/net11.0/Contracts.dll" \
        -r:"$WORK/tma/Host/bin/Release/net11.0/App.dll" \
        -r:"$WORK/tma/Host/bin/Release/net11.0/ExtraPeers.dll" \
        -r:"$WORK/tma/pe/_Fake.Android.TypeMaps.dll" \
        -r:"$WORK/tma/pe/_Fake.App.TypeMap.dll" \
        --typemap-entry-assembly:_Fake.Android.TypeMaps \
        --scandgmllog:"$WORK/tma/dgml/Host.scan.dgml.xml" \
        --dgmllog:"$WORK/tma/dgml/Host.codegen.dgml.xml" \
        -o:"$WORK/tma/Host.out$EXE_SUFFIX" > "$WORK/tma-compile.log" 2>&1 \
   && "$WORK/tma/Host.out$EXE_SUFFIX" 2>&1 | tr -d '\r' | sed 's/^ext-generic=Extra\.Box`2.*/ext-generic=Extra.Box`2/' > "$WORK/tma-actual.out"; then
  check "ilc typemap PE without PublicKeyToken decodes self/cross/generic/nested/proxy attrs (#1204)" "$WORK/tma/expected-norm.out" "$WORK/tma-actual.out"
  if python3 - "$WORK/tma/dgml/Host.scan.dgml.xml" "$WORK/tma/dgml/Host.codegen.dgml.xml" > "$WORK/tma-dgml.log" 2>&1 <<'PY'; then
import sys, xml.etree.ElementTree as ET
ns = {"d": "http://schemas.microsoft.com/vs/2009/dgml"}
expected = [
    "Type metadata: [App]App.MainActivity",
    "Type metadata: [_Fake.App.TypeMap]_TypeMap.Outer+NestedProxy",
    "Type metadata: [ExtraPeers]Extra.Box`2",
    "Type metadata: [ExtraPeers]Extra.UsedPeer",
]
for path in sys.argv[1:]:
    root = ET.parse(path).getroot()
    labels = {n.attrib.get("Label", "") for n in root.findall("./d:Nodes/d:Node", ns)}
    missing = [e for e in expected if e not in labels]
    assert not missing, f"{path}: missing {missing}"
    assert not any("Extra.UnusedPeer" in l for l in labels), f"{path}: unexpectedly retained Extra.UnusedPeer"
PY
    echo "PASS ilc --scandgmllog and --dgmllog emit valid DGML type metadata (#1205)"
    pass=$((pass + 1))
  else
    echo "FAIL ilc --scandgmllog and --dgmllog (#1205)"
    sed 's/^/     /' "$WORK/tma-dgml.log"
    fail=$((fail + 1))
  fi
else
  echo "FAIL ilc typemap PE without PublicKeyToken (#1204)"
  sed 's/^/     /' "$WORK/tma-gen.log" "$WORK/tma-host.log" "$WORK/tma-emit.log" "$WORK/tma-compile.log" 2>/dev/null | head -40
  fail=$((fail + 1))
fi
if "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/tma/Host/bin/Release/net11.0/Host.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/Contracts.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/App.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/ExtraPeers.dll" \
     -r:"$WORK/tma/pe/_Fake.Missing.TypeMaps.dll" \
     --typemap-entry-assembly:_Fake.Missing.TypeMaps \
     -o:"$WORK/tma/HostMissing.out$EXE_SUFFIX" > "$WORK/tma-missing.log" 2>&1 \
   && "$WORK/tma/HostMissing.out$EXE_SUFFIX" 2>&1 | tr -d '\r' > "$WORK/tma-missing-actual.out"; then
  check "ilc typemap missing target assembly throws FileNotFoundException (#1204)" "$WORK/tma/expected-missing.out" "$WORK/tma-missing-actual.out"
else
  echo "FAIL ilc typemap missing target assembly (#1204)"
  sed 's/^/     /' "$WORK/tma-missing.log" 2>/dev/null | head -30
  fail=$((fail + 1))
fi
if "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/tma/Host/bin/Release/net11.0/Host.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/Contracts.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/App.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/ExtraPeers.dll" \
     -r:"$WORK/tma/pe/_Fake.Dup.Entry.dll" \
     -r:"$WORK/tma/pe/_Fake.Dup.TypeMap.dll" \
     --typemap-entry-assembly:_Fake.Dup.Entry \
     -o:"$WORK/tma/HostDup.out$EXE_SUFFIX" > "$WORK/tma-dup.log" 2>&1 \
   && "$WORK/tma/HostDup.out$EXE_SUFFIX" 2>&1 | tr -d '\r' > "$WORK/tma-dup-actual.out"; then
  check "ilc typemap duplicate key throws BadImageFormatException (#1204)" "$WORK/tma/expected-dup.out" "$WORK/tma-dup-actual.out"
else
  echo "FAIL ilc typemap duplicate key (#1204)"
  sed 's/^/     /' "$WORK/tma-dup.log" 2>/dev/null | head -30
  fail=$((fail + 1))
fi

if "$DOTNET" "$CSHARPC_DLL" --ilc --help 2>&1 | grep -qF -- "--no-cache" \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/tma/Host/bin/Release/net11.0/Host.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/Contracts.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/App.dll" \
     -r:"$WORK/tma/Host/bin/Release/net11.0/ExtraPeers.dll" \
     --no-cache \
     -o:"$WORK/tma/HostNoCache.out$EXE_SUFFIX" > "$WORK/tma-nocache.log" 2>&1; then
  echo "PASS ilc --no-cache accepted and documented in --help"
  pass=$((pass + 1))
else
  echo "FAIL ilc --no-cache"
  sed 's/^/     /' "$WORK/tma-nocache.log" 2>/dev/null | head -20
  fail=$((fail + 1))
fi

# Verify --directpinvoke:System.Security.Cryptography.Native.Android and Android crypto ModuleRef retention
# Windows hosts reject cross-compiling to Unix targets (--targetos:android) due to the shared-framework Environment.NewLine guard (Compiler.cs).
if [[ $HOST_OS != windows ]]; then
mkdir -p "$WORK/and-crypto/System.Security.Cryptography" "$WORK/and-crypto/App"
cat > "$WORK/and-crypto/System.Security.Cryptography/System.Security.Cryptography.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>System.Security.Cryptography</AssemblyName>
    <Version>99.0.0.0</Version>
  </PropertyGroup>
</Project>
PROJ
cat > "$WORK/and-crypto/System.Security.Cryptography/Probe.cs" <<'CS'
using System.Runtime.InteropServices;

namespace AndroidCryptoProbe;

public static class Native
{
    [DllImport("libSystem.Security.Cryptography.Native.Android")]
    public static extern int AndroidCryptoNative_FakeProbe();
}
CS
cat > "$WORK/and-crypto/App/App.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../System.Security.Cryptography/System.Security.Cryptography.csproj" />
  </ItemGroup>
</Project>
PROJ
cat > "$WORK/and-crypto/App/Program.cs" <<'CS'
using System;
Console.WriteLine(AndroidCryptoProbe.Native.AndroidCryptoNative_FakeProbe());
CS
if "$DOTNET" build "$WORK/and-crypto/App/App.csproj" -c Release -v quiet -nologo > "$WORK/and-crypto.log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/and-crypto/App/bin/Release/net11.0/App.dll" \
        -r:"$WORK/and-crypto/App/bin/Release/net11.0/System.Security.Cryptography.dll" \
        --directpinvoke:System.Security.Cryptography.Native.Android \
        --targetos:android --targetarch:x64 \
        --emit:llvm-ir -O2 -o:"$WORK/and-crypto/out.ll" > "$WORK/and-crypto-ilc.log" 2>&1 \
   && grep -qE '^declare.*@AndroidCryptoNative_FakeProbe\(' "$WORK/and-crypto/out.ll" \
   && ! grep -q 'libSystem.Security.Cryptography.Native.Android' "$WORK/and-crypto/out.ll"; then
  echo "PASS ilc preserves Android System.Security.Cryptography ModuleRef and binds unprefixed --directpinvoke directly"
  pass=$((pass + 1))
else
  echo "FAIL ilc Android System.Security.Cryptography DirectPInvoke binding"
  sed 's/^/     /' "$WORK/and-crypto.log" "$WORK/and-crypto-ilc.log" 2>/dev/null | head -30
  fail=$((fail + 1))
fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
