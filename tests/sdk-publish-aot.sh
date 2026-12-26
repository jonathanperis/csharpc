#!/usr/bin/env bash
# Upstream dotnet/sdk (v11.0.100) GivenThatWeWantToPublishAnAotApp parity suite
# executed against our patched zero-ILCompiler fork SDK.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
WORK="$(cd "$(mktemp -d)" && pwd -P)"
cleanup() {
  kill $(jobs -p) 2>/dev/null || true
  if [[ -n "${FORK_DOTNET:-}" && -x "${FORK_DOTNET:-}" ]]; then
    DOTNET_ROOT="${FORK_DOTNET_ROOT:-}" "$FORK_DOTNET" build-server shutdown >/dev/null 2>&1 || true
  fi
  rm -rf "$WORK" 2>/dev/null || true
}
trap cleanup EXIT
source "$ROOT/tests/platform.sh"

FILTER="${1:-}"
pass=0
fail=0

should_run() {
  [[ -z "$FILTER" || "$1" == *"$FILTER"* ]]
}

win_path() {
  if [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1; then
    cygpath -w "$1"
  else
    printf '%s' "$1"
  fi
}

posix_path() {
  if [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1; then
    cygpath -u "$1"
  else
    printf '%s' "$1"
  fi
}

case "$HOST_OS:$TARGET_ARCH" in
  linux:x86-64)   RID=linux-x64 ;;
  linux:arm64)    RID=linux-arm64 ;;
  macos:arm64)    RID=osx-arm64 ;;
  macos:x86-64)   RID=osx-x64 ;;
  windows:x86-64) RID=win-x64 ;;
  *) echo "unsupported host $HOST_OS:$TARGET_ARCH"; exit 1 ;;
esac

check_true() { # name condition-result(0=ok) [detail]
  if [[ "$2" == 0 ]]; then
    echo "PASS $1"
    pass=$((pass + 1))
  else
    echo "FAIL $1${3:+: $3}"
    fail=$((fail + 1))
  fi
}

check_symbols_exist() { # name pub_dir base_name
  case "$HOST_OS" in
    linux)
      [[ -f "$2/$3.dbg" ]]
      check_true "$1: separate symbol file $3.dbg exists" "$?"
      ;;
    macos)
      [[ -d "$2/$3.dSYM" ]]
      check_true "$1: separate symbol bundle $3.dSYM exists" "$?"
      ;;
  esac
}

if [[ -n "${CSHARPC_FORK_SDK_DIR:-}" && -x "${CSHARPC_FORK_SDK_DIR}/dotnet$EXE_SUFFIX" ]]; then
  SDK_DIR="$CSHARPC_FORK_SDK_DIR"
else
  SDK_DIR="$WORK/sdk"
  BUILD_SDK_ARGS=(--out "$SDK_DIR")
  if [[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]]; then
    BUILD_SDK_ARGS+=(--no-build)
  fi
  if ! "$ROOT/tools/dotnet-fork/build-sdk.sh" "${BUILD_SDK_ARGS[@]}" > "$WORK/build-sdk.log" 2>&1; then
    echo "FAIL build-sdk: tools/dotnet-fork/build-sdk.sh failed"
    sed 's/^/     /' "$WORK/build-sdk.log" | tail -40
    exit 1
  fi
fi

FORK_DOTNET="$SDK_DIR/dotnet$EXE_SUFFIX"
FORK_DOTNET_ROOT="$(win_path "$SDK_DIR")"
NUGET_DIR="$WORK/nuget"
mkdir -p "$NUGET_DIR"
NUGET_DIR_WIN="$(win_path "$NUGET_DIR")"

run_fork() { # log subcmd proj_or_args...
  local log="$1" subcmd="$2"; shift 2
  cmd_rc=0
  DOTNET_ROOT="$FORK_DOTNET_ROOT" \
  NUGET_PACKAGES="$NUGET_DIR_WIN" \
  MSBUILDDISABLENODEREUSE=1 \
  DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 \
    "$FORK_DOTNET" "$subcmd" "$@" > "$log" 2>&1 || cmd_rc=$?
  return "$cmd_rc"
}

write_warning_app() { # dir name
  local dir="$1" name="$2" extra_props="$3"
  mkdir -p "$dir"
  cat > "$dir/$name.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    $extra_props
  </PropertyGroup>
</Project>
XML
  cat > "$dir/$name.cs" <<'CS'
using System;
using System.Diagnostics.CodeAnalysis;

class C
{
    static void Main()
    {
        ProduceAotAnalysisWarning();
        ProduceTrimAnalysisWarning();
        ProduceSingleFileAnalysisWarning();
        Console.WriteLine("Hello world");
    }

    [RequiresDynamicCode("Aot analysis warning")]
    static void ProduceAotAnalysisWarning()
    {
    }

    [RequiresDynamicCode("Aot analysis warning")]
    static C()
    {
    }

    [RequiresUnreferencedCode("Trim analysis warning")]
    static void ProduceTrimAnalysisWarning()
    {
    }

    [RequiresAssemblyFiles("Single File analysis warning")]
    static void ProduceSingleFileAnalysisWarning()
    {
    }
}
CS
}

# ---------------------------------------------------------------------------
# 1. NativeAot_hw_runs_with_no_warnings_when_PublishAot_is_enabled
# ---------------------------------------------------------------------------
if should_run "hw_publish_no_warnings"; then
  d="$WORK/hw_on"
  mkdir -p "$d"
  strip_xml=""
  [[ $HOST_OS != windows ]] && strip_xml="<StripSymbols>true</StripSymbols>"
  cat > "$d/HellowWorldNativeAotApp.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    $strip_xml
  </PropertyGroup>
</Project>
XML
  cat > "$d/Program.cs" <<'CS'
System.Console.WriteLine("Hello World");
CS
  if run_fork "$d/pub.log" publish "$(win_path "$d/HellowWorldNativeAotApp.csproj")" \
      -p:UseCurrentRuntimeIdentifier=true -p:SelfContained=true -p:CheckEolTargetFramework=false; then
    ! grep -iE '(^|[[:space:]:])warning[[:space:]:]|IL2026|NETSDK1179' "$d/pub.log"
    check_true "hw_publish_no_warnings: publishes with zero warnings" "$?" "$(grep -iE '(^|[[:space:]:])warning[[:space:]:]' "$d/pub.log" | head -n 5)"
    pub_dir="$d/bin/Release/net11.0/$RID/publish"
    exe="$pub_dir/HellowWorldNativeAotApp$EXE_SUFFIX"
    [[ -x "$exe" && ! -f "$pub_dir/HellowWorldNativeAotApp.dll" && ! -f "$pub_dir/HellowWorldNativeAotApp.deps.json" && ! -f "$pub_dir/HellowWorldNativeAotApp.runtimeconfig.json" ]]
    check_true "hw_publish_no_warnings: native exe without managed dll/deps/runtimeconfig" "$?"
    check_symbols_exist "hw_publish_no_warnings" "$pub_dir" "HellowWorldNativeAotApp"
    "$exe" 2>&1 | tr -d '\r' | grep -qFx "Hello World"
    check_true "hw_publish_no_warnings: output contains Hello World" "$?"

    if [[ $HOST_OS == linux ]]; then
      if run_fork "$d/pub-nostrip.log" publish "$(win_path "$d/HellowWorldNativeAotApp.csproj")" \
          -p:UseCurrentRuntimeIdentifier=true -p:SelfContained=true -p:CheckEolTargetFramework=false \
          -p:StripSymbols=false -o "$(win_path "$d/pub-nostrip")"; then
        [[ ! -f "$d/bin/Release/net11.0/$RID/native/HellowWorldNativeAotApp.dbg" \
           && ! -f "$d/pub-nostrip/HellowWorldNativeAotApp.dbg" ]]
        check_true "hw_publish_no_warnings: toggling StripSymbols=false removes stale Linux .dbg symbols" "$?"
      else
        check_true "hw_publish_no_warnings: StripSymbols=false republish succeeded" 1 "$(tail -n 20 "$d/pub-nostrip.log")"
      fi
    fi
  else
    check_true "hw_publish_no_warnings: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 2. NativeAot_hw_runs_with_no_warnings_when_PublishAot_is_false
# ---------------------------------------------------------------------------
if should_run "hw_publish_aot_false"; then
  d="$WORK/hw_off"
  mkdir -p "$d"
  cat > "$d/HellowWorldNativeAotApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>false</PublishAot>
  </PropertyGroup>
</Project>
XML
  cat > "$d/Program.cs" <<'CS'
System.Console.WriteLine("Hello World");
CS
  if run_fork "$d/pub.log" publish "$(win_path "$d/HellowWorldNativeAotApp.csproj")" \
      -p:RuntimeIdentifier="$RID" -p:SelfContained=true -p:CheckEolTargetFramework=false; then
    ! grep -iE '(^|[[:space:]:])warning[[:space:]:]|IL2026|NETSDK1179' "$d/pub.log"
    check_true "hw_publish_aot_false: publishes with zero warnings" "$?"
    pub_dir="$d/bin/Release/net11.0/$RID/publish"
    exe="$pub_dir/HellowWorldNativeAotApp$EXE_SUFFIX"
    [[ -f "$pub_dir/HellowWorldNativeAotApp.dll" && -x "$exe" ]]
    check_true "hw_publish_aot_false: normal managed dll and apphost exist" "$?"
    "$exe" 2>&1 | tr -d '\r' | grep -qFx "Hello World"
    check_true "hw_publish_aot_false: output contains Hello World" "$?"
  else
    check_true "hw_publish_aot_false: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 3 & 4. Debug & Release config test: no deps/runtimeconfig in PublishDir,
#        separate symbol file exists, RuntimeHostConfigurationOption intact
# ---------------------------------------------------------------------------
for cfg_tag in debug release; do
  case "$cfg_tag" in
    debug) cfg="Debug"; test_id="app_debug_no_config" ;;
    release) cfg="Release"; test_id="app_release_no_config" ;;
  esac
  if should_run "$test_id"; then
    d="$WORK/$test_id"
    mkdir -p "$d"
    strip_xml=""
    [[ $HOST_OS != windows ]] && strip_xml="<StripSymbols>true</StripSymbols>"
    cat > "$d/NativeAotAppForConfigTest.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <Configuration>$cfg</Configuration>
    $strip_xml
  </PropertyGroup>
  <ItemGroup>
    <RuntimeHostConfigurationOption Include="key1" Value="value1" />
  </ItemGroup>
</Project>
XML
    cat > "$d/Program.cs" <<'CS'
using System;
var config1 = AppContext.GetData("key1");
string expected = "value1";
if (!expected.Equals(config1))
    throw new ArgumentException($"Test failed, expected:<{expected}>, returned:<{config1}>");
CS
    if run_fork "$d/pub.log" publish "$(win_path "$d/NativeAotAppForConfigTest.csproj")" \
        -c "$cfg" -p:UseCurrentRuntimeIdentifier=true -p:SelfContained=true; then
      pub_dir="$d/bin/$cfg/net11.0/$RID/publish"
      exe="$pub_dir/NativeAotAppForConfigTest$EXE_SUFFIX"
      [[ -x "$exe" && ! -f "$pub_dir/NativeAotAppForConfigTest.runtimeconfig.json" && ! -f "$pub_dir/NativeAotAppForConfigTest.deps.json" ]]
      check_true "$test_id: native exe without runtimeconfig.json or deps.json" "$?"
      check_symbols_exist "$test_id" "$pub_dir" "NativeAotAppForConfigTest"
      "$exe"
      check_true "$test_id: AppContext.GetData('key1') == 'value1'" "$?"
    else
      check_true "$test_id: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
    fi
  fi
done

# ---------------------------------------------------------------------------
# 5. NativeAot_app_builds_with_config_when_PublishAot_is_enabled
# ---------------------------------------------------------------------------
if should_run "app_build_with_config"; then
  d="$WORK/build_cfg"
  mkdir -p "$d"
  cat > "$d/NativeAotAppForConfigTest.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <ItemGroup>
    <RuntimeHostConfigurationOption Include="key1" Value="value1" />
  </ItemGroup>
</Project>
XML
  cat > "$d/Program.cs" <<'CS'
System.Console.WriteLine(System.AppContext.GetData("key1"));
CS
  if run_fork "$d/build.log" build "$(win_path "$d/NativeAotAppForConfigTest.csproj")" \
      -p:UseCurrentRuntimeIdentifier=true -p:SelfContained=true; then
    out_dir="$d/bin/Debug/net11.0/$RID"
    [[ -f "$out_dir/NativeAotAppForConfigTest$EXE_SUFFIX" && -f "$out_dir/NativeAotAppForConfigTest.runtimeconfig.json" && -f "$out_dir/NativeAotAppForConfigTest.deps.json" ]]
    check_true "app_build_with_config: build dir retains runtimeconfig.json and deps.json" "$?"
  else
    check_true "app_build_with_config: build succeeded" 1 "$(tail -n 20 "$d/build.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 6. It_builds_with_dynamiccodesupport_false_when_publishaot_true
# ---------------------------------------------------------------------------
if should_run "build_dynamic_code_false"; then
  d="$WORK/dyncode_build"
  mkdir -p "$d"
  cat > "$d/DynamicCodeSupportFalseApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
  echo 'System.Console.WriteLine("ok");' > "$d/Program.cs"
  if run_fork "$d/build.log" build "$(win_path "$d/DynamicCodeSupportFalseApp.csproj")"; then
    rc_file="$(find "$d/bin/Debug/net11.0" -name 'DynamicCodeSupportFalseApp.runtimeconfig.json' | head -n 1)"
    if [[ -n "$rc_file" && -f "$rc_file" ]]; then
      python3 - "$rc_file" <<'PY'
import json, sys
data = json.load(open(sys.argv[1]))
assert data["runtimeOptions"]["configProperties"]["System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported"] is False
PY
      check_true "build_dynamic_code_false: runtimeconfig.json sets IsDynamicCodeSupported=false" "$?"
    else
      check_true "build_dynamic_code_false: runtimeconfig.json found" 1 "missing under $d/bin/Debug/net11.0"
    fi
  else
    check_true "build_dynamic_code_false: build succeeded" 1 "$(tail -n 20 "$d/build.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 7. It_publishes_with_implicit_rid_with_NativeAotApp
# ---------------------------------------------------------------------------
if should_run "implicit_rid"; then
  d="$WORK/implicit_rid"
  mkdir -p "$d"
  cat > "$d/ImplicitRidNativeAotApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
  echo 'System.Console.WriteLine("implicit-rid-ok");' > "$d/Program.cs"
  if run_fork "$d/pub.log" publish "$(win_path "$d/ImplicitRidNativeAotApp.csproj")"; then
    exe="$(find "$d/bin/Release/net11.0" "$d/bin/Debug/net11.0" -path "*/publish/ImplicitRidNativeAotApp$EXE_SUFFIX" ! -path '*.dSYM/*' -type f 2>/dev/null | head -n 1)"
    [[ -n "$exe" && -x "$exe" ]]
    check_true "implicit_rid: published native exe without explicit -r" "$?" "$exe"
    "$exe" 2>&1 | tr -d '\r' | grep -qFx "implicit-rid-ok"
    check_true "implicit_rid: native exe runs with expected output" "$?"
  else
    check_true "implicit_rid: implicit RID publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 8-12. AOT / Trim / SingleFile Analyzer matrix
# ---------------------------------------------------------------------------
if should_run "only_aot_analyzer"; then
  d="$WORK/only_aot"
  write_warning_app "$d" "WarningAppWithAotAnalyzer" \
    "<EnableAotAnalyzer>true</EnableAotAnalyzer><SuppressTrimAnalysisWarnings>false</SuppressTrimAnalysisWarnings>"
  if run_fork "$d/pub.log" publish "$(win_path "$d/WarningAppWithAotAnalyzer.csproj")" -p:RuntimeIdentifier="$RID"; then
    grep -q "warning IL3050" "$d/pub.log" && grep -q "warning IL3056" "$d/pub.log" \
      && ! grep -q "warning IL2026" "$d/pub.log" && ! grep -q "warning IL3002" "$d/pub.log"
    check_true "only_aot_analyzer: IL3050+IL3056 without IL2026+IL3002" "$?"
  else
    check_true "only_aot_analyzer: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

if should_run "is_aot_compatible_analyzers"; then
  d="$WORK/is_aot_compat"
  write_warning_app "$d" "WarningAppIsAotCompatible" "<IsAotCompatible>true</IsAotCompatible>"
  if run_fork "$d/build.log" build "$(win_path "$d/WarningAppIsAotCompatible.csproj")"; then
    grep -q "warning IL3050" "$d/build.log" && grep -q "warning IL3056" "$d/build.log" \
      && grep -q "warning IL2026" "$d/build.log" && grep -q "warning IL3002" "$d/build.log"
    check_true "is_aot_compatible_analyzers: build emits IL3050/IL3056/IL2026/IL3002" "$?"
  else
    check_true "is_aot_compatible_analyzers: build succeeded" 1 "$(tail -n 20 "$d/build.log")"
  fi
  if run_fork "$d/pub.log" publish "$(win_path "$d/WarningAppIsAotCompatible.csproj")" \
      -p:RuntimeIdentifier="$RID" -p:RunAnalyzers=false; then
    ! grep -qE "warning IL3050|warning IL3056|warning IL2026|warning IL3002" "$d/pub.log"
    check_true "is_aot_compatible_analyzers: RunAnalyzers=false suppresses all 4 warnings" "$?"
  else
    check_true "is_aot_compatible_analyzers: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

if should_run "requires_analyzers_no_publish_aot"; then
  d="$WORK/req_analyzers"
  write_warning_app "$d" "WarningAppWithRequiresAnalyzers" \
    "<EnableAotAnalyzer>true</EnableAotAnalyzer><EnableTrimAnalyzer>true</EnableTrimAnalyzer><EnableSingleFileAnalyzer>true</EnableSingleFileAnalyzer><SuppressTrimAnalysisWarnings>false</SuppressTrimAnalysisWarnings>"
  if run_fork "$d/pub.log" publish "$(win_path "$d/WarningAppWithRequiresAnalyzers.csproj")" -p:RuntimeIdentifier="$RID"; then
    grep -q "warning IL3050" "$d/pub.log" && grep -q "warning IL3056" "$d/pub.log" \
      && grep -q "warning IL2026" "$d/pub.log" && grep -q "warning IL3002" "$d/pub.log"
    check_true "requires_analyzers_no_publish_aot: emits IL3050/IL3056/IL2026/IL3002" "$?"
  else
    check_true "requires_analyzers_no_publish_aot: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

if should_run "publish_aot_analyzers_and_run"; then
  d="$WORK/pub_analyzers"
  write_warning_app "$d" "WarningAppWithPublishAot" \
    "<PublishAot>true</PublishAot><SuppressTrimAnalysisWarnings>false</SuppressTrimAnalysisWarnings>"
  if run_fork "$d/pub.log" publish "$(win_path "$d/WarningAppWithPublishAot.csproj")" \
      -p:UseCurrentRuntimeIdentifier=true -p:SelfContained=true; then
    grep -q "warning IL3050" "$d/pub.log" && grep -q "warning IL3056" "$d/pub.log" \
      && grep -q "warning IL2026" "$d/pub.log" && grep -q "warning IL3002" "$d/pub.log"
    check_true "publish_aot_analyzers_and_run: emits IL3050/IL3056/IL2026/IL3002" "$?"
    exe="$d/bin/Release/net11.0/$RID/publish/WarningAppWithPublishAot$EXE_SUFFIX"
    [[ -x "$exe" ]] && "$exe" 2>&1 | tr -d '\r' | grep -qFx "Hello world"
    check_true "publish_aot_analyzers_and_run: native exe prints Hello world" "$?"
  else
    check_true "publish_aot_analyzers_and_run: publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
  fi
fi

if should_run "build_analyzers_toggle"; then
  d="$WORK/build_analyzers"
  write_warning_app "$d" "WarningAppWithPublishAotAnalyzers" \
    "<PublishAot>true</PublishAot><SelfContained>true</SelfContained>"
  if run_fork "$d/build_on.log" build "$(win_path "$d/WarningAppWithPublishAotAnalyzers.csproj")" \
      -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true -p:EnableSingleFileAnalyzer=true; then
    grep -q "warning IL3050" "$d/build_on.log" && grep -q "warning IL3056" "$d/build_on.log" \
      && grep -q "warning IL2026" "$d/build_on.log" && grep -q "warning IL3002" "$d/build_on.log"
    check_true "build_analyzers_toggle: build emits IL3050/IL3056/IL2026/IL3002 when enabled" "$?"
  else
    check_true "build_analyzers_toggle: enabled build succeeded" 1 "$(tail -n 20 "$d/build_on.log")"
  fi
  if run_fork "$d/build_off.log" build "$(win_path "$d/WarningAppWithPublishAotAnalyzers.csproj")" \
      --no-incremental -p:EnableAotAnalyzer=false -p:EnableTrimAnalyzer=false -p:EnableSingleFileAnalyzer=false; then
    ! grep -qE "warning IL3050|warning IL3056|warning IL2026|warning IL3002" "$d/build_off.log"
    check_true "build_analyzers_toggle: disabling analyzers suppresses warnings on build" "$?"
  else
    check_true "build_analyzers_toggle: disabled build succeeded" 1 "$(tail -n 20 "$d/build_off.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 13 & 14. Unsupported TFM error & IsAotCompatible multi-targeting NETSDK1210
# ---------------------------------------------------------------------------
if should_run "unsupported_tfm"; then
  d="$WORK/unsupported_tfm"
  mkdir -p "$d"
  cat > "$d/HelloWorld.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net6.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
</Project>
XML
  echo 'System.Console.WriteLine("hi");' > "$d/Program.cs"
  ! run_fork "$d/pub.log" publish "$(win_path "$d/HelloWorld.csproj")" \
      -p:RuntimeIdentifier="$RID" -p:SelfContained=true \
    && grep -qiE 'error NETSDK|native compilation|PublishAot' "$d/pub.log"
  check_true "unsupported_tfm: PublishAot on net6.0 fails with SDK error" "$?" "$(tail -n 10 "$d/pub.log")"
fi

if should_run "is_aot_compatible_multitarget"; then
  d="$WORK/mt_warn"
  mkdir -p "$d"
  cat > "$d/ClassLibWarn.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0</TargetFrameworks>
    <IsAotCompatible>true</IsAotCompatible>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
</Project>
XML
  echo 'public class Class1 {}' > "$d/Class1.cs"
  if run_fork "$d/build.log" build "$(win_path "$d/ClassLibWarn.csproj")"; then
    grep -q "warning NETSDK1210" "$d/build.log"
    check_true "is_aot_compatible_multitarget: netstandard2.0 warns NETSDK1210" "$?"
  else
    check_true "is_aot_compatible_multitarget: warn build succeeded" 1 "$(tail -n 15 "$d/build.log")"
  fi

  d2="$WORK/mt_ok"
  mkdir -p "$d2"
  cat > "$d2/ClassLibOk.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
    <IsAotCompatible>true</IsAotCompatible>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
</Project>
XML
  echo 'public class Class1 {}' > "$d2/Class1.cs"
  if run_fork "$d2/build.log" build "$(win_path "$d2/ClassLibOk.csproj")"; then
    ! grep -iE '(^|[[:space:]:])warning[[:space:]:]|NETSDK' "$d2/build.log"
    check_true "is_aot_compatible_multitarget: netstandard2.0;net8.0 builds with no warnings" "$?"
  else
    check_true "is_aot_compatible_multitarget: ok build succeeded" 1 "$(tail -n 15 "$d2/build.log")"
  fi
fi

# ---------------------------------------------------------------------------
# 15. NativeAotStaticLib / NativeAotSharedLib & EventSourceSupport warning
# ---------------------------------------------------------------------------
if should_run "native_libs_and_eventpipe"; then
  lib_prefix="lib"; shared_ext=".so"; static_ext=".a"
  if [[ $HOST_OS == macos ]]; then
    shared_ext=".dylib"
  elif [[ $HOST_OS == windows ]]; then
    lib_prefix=""; shared_ext=".dll"; static_ext=".lib"
  fi

  for kind in Static Shared; do
    d="$WORK/lib_${kind}"
    mkdir -p "$d"
    cat > "$d/AotLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
    cat > "$d/Lib.cs" <<'CS'
public class NativeLibraryClass
{
    public void LibraryMethod()
    {
    }
}
CS
    if [[ "$kind" == "Static" ]]; then
      expected_file="${lib_prefix}AotLib${static_ext}"
    else
      expected_file="${lib_prefix}AotLib${shared_ext}"
    fi
    if run_fork "$d/pub.log" publish "$(win_path "$d/AotLib.csproj")" \
        -p:UseCurrentRuntimeIdentifier=true -p:SelfContained=true -p:NativeLib="$kind"; then
      pub_dir="$d/bin/Release/net11.0/$RID/publish"
      [[ -f "$pub_dir/$expected_file" ]]
      check_true "native_libs_and_eventpipe: NativeLib=$kind produced $expected_file" "$?"
    else
      check_true "native_libs_and_eventpipe: NativeLib=$kind publish succeeded" 1 "$(tail -n 20 "$d/pub.log")"
    fi

    if run_fork "$d/ev.log" publish "$(win_path "$d/AotLib.csproj")" \
        -p:RuntimeIdentifier="$RID" -p:SelfContained=true -p:NativeLib="$kind" -p:EventSourceSupport=true; then
      grep -q "EventSource is not supported or recommended when compiling to a native library" "$d/ev.log"
      check_true "native_libs_and_eventpipe: NativeLib=$kind EventSourceSupport=true warns" "$?"
    else
      check_true "native_libs_and_eventpipe: NativeLib=$kind EventSourceSupport=true publish succeeded" 1 "$(tail -n 20 "$d/ev.log")"
    fi
  done
fi

# ---------------------------------------------------------------------------
# 16. Zero ILCompiler or NativeAOT NuGet packages restored
# ---------------------------------------------------------------------------
if should_run "zero_ilcompiler_nuget"; then
  ilc_pkgs="$(find "$NUGET_DIR" \( -iname '*ilcompiler*' -o -iname '*nativeaot*' \) | sort)"
  if [[ -z "$ilc_pkgs" ]]; then
    check_true "zero_ilcompiler_nuget: isolated NUGET_PACKAGES contains zero ILCompiler/NativeAOT packages" 0
  else
    check_true "zero_ilcompiler_nuget: isolated NUGET_PACKAGES contains zero ILCompiler/NativeAOT packages" 1 "$ilc_pkgs"
  fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
