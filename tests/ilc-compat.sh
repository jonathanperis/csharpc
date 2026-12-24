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
  "$WORK/gen out/hello$EXE_SUFFIX" | tr -d '\r' > "$WORK/gen.actual"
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
    "$WORK/feat/feat$EXE_SUFFIX" | tr -d '\r' > "$WORK/feat.actual"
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
    "$WORK/feat/feat-base$EXE_SUFFIX" | tr -d '\r' > "$WORK/feat-base.actual"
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
    "$WORK/feat/feat-nested$EXE_SUFFIX" | tr -d '\r' > "$WORK/feat-nested.actual"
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
    "$WORK/with spaces/late out/feat-late$EXE_SUFFIX" | tr -d '\r' > "$WORK/feat-late.actual"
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
      *)       grep -qE '^[[:space:]]+CustomSym;$' "$WORK/eds/custom.exports" \
                 && grep -qE '^[[:space:]]+hidden_promoted_sym;$' "$WORK/eds/custom.exports" \
                 && nm -D "$WORK/eds/EdsApp$EXE_SUFFIX" | grep -qE ' D CustomSym(@@V1\.0)?$' \
                 && nm -D "$WORK/eds/EdsApp$EXE_SUFFIX" | grep -qE ' T hidden_promoted_sym(@@V1\.0)?$' && eds_ok=1 ;;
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

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
