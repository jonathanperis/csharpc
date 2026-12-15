#!/usr/bin/env bash
# End-to-end tests for genuine `dotnet publish -c Release -p:PublishAot=true`
# wired to `csharpc --ilc` through .NET 11's Microsoft.NETCore.Native.targets.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
CC="${CC:-clang}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$WORK"' EXIT
source "$ROOT/tests/platform.sh"

FILTER="${1:-}"
pass=0
fail=0

should_run() {
  [[ -z "$FILTER" || "$1" == *"$FILTER"* ]]
}

win_path() {
  if [[ $HOST_OS == windows ]]; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

case "$HOST_OS:$TARGET_ARCH" in
  linux:x86-64)   RID=linux-x64 ;;
  linux:arm64)    RID=linux-arm64 ;;
  macos:arm64)    RID=osx-arm64 ;;
  macos:x86-64)   RID=osx-x64 ;;
  windows:x86-64) RID=win-x64 ;;
  *) echo "unsupported host $HOST_OS:$TARGET_ARCH"; exit 1 ;;
esac

NONEXISTENT_ILC="/nonexistent-ilc-check"
[[ $HOST_OS == windows ]] && NONEXISTENT_ILC='C:\nonexistent-ilc-check'

check_diff() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then
    echo "PASS $1"
    pass=$((pass + 1))
  else
    echo "FAIL $1"
    sed 's/^/     /' "$WORK/diff" | head -30
    fail=$((fail + 1))
  fi
}

check_true() { # name condition-result(0=ok) [detail]
  if [[ "$2" == 0 ]]; then
    echo "PASS $1"
    pass=$((pass + 1))
  else
    echo "FAIL $1${3:+: $3}"
    fail=$((fail + 1))
  fi
}

check_no_dlls() { # name dir
  local leftovers
  leftovers="$(find "$2" -maxdepth 1 -type f -name '*.dll' | sort)"
  if [[ -z "$leftovers" ]]; then
    echo "PASS $1: zero managed .dlls in publish dir"
    pass=$((pass + 1))
  else
    echo "FAIL $1: unexpected .dlls in publish dir: $leftovers"
    fail=$((fail + 1))
  fi
}

run_publish() { # log args...
  local log="$1"; shift
  pub_rc=0
  "$DOTNET" publish "$@" > "$log" 2>&1 || pub_rc=$?
  return "$pub_rc"
}

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }

CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets"
CSHARPC_DLL_MSBUILD="$(win_path "$CSHARPC_DLL")"
TARGETS_MSBUILD="$(win_path "$TARGETS")"

COMMON_PROPS=(
  "-p:IlcToolsPath=$NONEXISTENT_ILC"
  "-p:CustomAfterMicrosoftCommonTargets=$TARGETS_MSBUILD"
  "-p:CsharpcCompilerPath=$CSHARPC_DLL_MSBUILD"
)

# ---------------------------------------------------------------------------
# 1. Multi-project + LINQ + System.Text.Json source-gen + GZipStream +
#    exceptions + non-zero exit + incremental rebuild + zero .dlls
# ---------------------------------------------------------------------------
if should_run "multi"; then
  mkdir -p "$WORK/multi/CoreLib" "$WORK/multi/MultiApp"
  cat > "$WORK/multi/CoreLib/CoreLib.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsAotCompatible>true</IsAotCompatible>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/multi/CoreLib/Payload.cs" <<'CS'
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CoreLib;

public record Payload(string Label, int[] Numbers);

[JsonSerializable(typeof(Payload))]
public partial class PayloadJsonContext : JsonSerializerContext;

public static class PayloadHelpers
{
    public static string Process(Payload p)
    {
        var filtered = p.Numbers.Where(x => x % 2 == 0).Select(x => x * 3).ToArray();
        var updated = new Payload(p.Label + "-ok", filtered);
        var json = JsonSerializer.Serialize(updated, PayloadJsonContext.Default.Payload);

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            gz.Write(bytes, 0, bytes.Length);
        }
        ms.Position = 0;
        using var outMs = new MemoryStream();
        using (var gzIn = new GZipStream(ms, CompressionMode.Decompress))
            gzIn.CopyTo(outMs);
        return Encoding.UTF8.GetString(outMs.ToArray());
    }

    public static string ProbeException()
    {
        try
        {
            throw new InvalidOperationException("expected-failure");
        }
        catch (InvalidOperationException ex)
        {
            return $"{ex.GetType().Name}:{ex.Message}";
        }
    }
}
CS
  cat > "$WORK/multi/MultiApp/MultiApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\CoreLib\CoreLib.csproj" />
  </ItemGroup>
  <ItemGroup Condition="'$(TestExtraLinkerArg)' != ''">
    <LinkerArg Include="$(TestExtraLinkerArg)" />
  </ItemGroup>
</Project>
XML
  cat > "$WORK/multi/MultiApp/Program.cs" <<'CS'
using CoreLib;

var input = new Payload("m8", [1, 2, 3, 4, 5, 6]);
Console.WriteLine(PayloadHelpers.Process(input));
Console.WriteLine(PayloadHelpers.ProbeException());
return 5;
CS

  exp_rc=0
  "$DOTNET" build "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -v quiet -nologo > /dev/null
  (cd "$WORK/multi/MultiApp" && "$DOTNET" run -c Release --no-build -v quiet 2>/dev/null) > "$WORK/multi.expected" || exp_rc=$?

  pub_multi="$WORK/multi/pub"
  if run_publish "$WORK/multi.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_multi")"; then
    rsp="$WORK/multi/MultiApp/obj/Release/net11.0/$RID/native/MultiApp.ilc.rsp"
    [[ -f "$rsp" ]]
    check_true "multi: real WriteIlcRspFileForCompilation produced MultiApp.ilc.rsp" "$?" "$rsp missing"

    act_rc=0
    "$pub_multi/MultiApp$EXE_SUFFIX" > "$WORK/multi.actual" 2>&1 || act_rc=$?
    check_diff "multi: stdout matches dotnet run" "$WORK/multi.expected" "$WORK/multi.actual"
    [[ "$act_rc" == "$exp_rc" && "$act_rc" == 5 ]]
    check_true "multi: exit code == $exp_rc" "$?" "got $act_rc"
    check_no_dlls "multi" "$pub_multi"

    if run_publish "$WORK/multi-inc.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" -o "$(win_path "$pub_multi")"; then
      if grep -q "Generating native code (csharpc)" "$WORK/multi-inc.log"; then
        check_true "multi: incremental publish skips LinkNative" 1 "LinkNative ran again"
      else
        check_true "multi: incremental publish skips LinkNative" 0
      fi
    else
      echo "FAIL multi: incremental publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-inc.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    noop_linker_arg="-Wl,--as-needed"
    [[ $HOST_OS == macos ]] && noop_linker_arg="-Wl,-dead_strip"
    [[ $HOST_OS == windows ]] && noop_linker_arg="-Wl,--gc-sections"

    if run_publish "$WORK/multi-link-add.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" "-p:TestExtraLinkerArg=$noop_linker_arg" -o "$(win_path "$pub_multi")"; then
      grep -q "Generating native code (csharpc)" "$WORK/multi-link-add.log"
      check_true "multi: LinkerArg addition invalidates LinkNative" "$?" "LinkNative was skipped"
    else
      echo "FAIL multi: LinkerArg addition publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-link-add.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_publish "$WORK/multi-link-same.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" "-p:TestExtraLinkerArg=$noop_linker_arg" -o "$(win_path "$pub_multi")"; then
      if grep -q "Generating native code (csharpc)" "$WORK/multi-link-same.log"; then
        check_true "multi: unchanged LinkerArg skips LinkNative" 1 "LinkNative ran again"
      else
        check_true "multi: unchanged LinkerArg skips LinkNative" 0
      fi
    else
      echo "FAIL multi: unchanged LinkerArg publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-link-same.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi

    if run_publish "$WORK/multi-link-rem.log" "$WORK/multi/MultiApp/MultiApp.csproj" -c Release -r "$RID" \
        --no-restore "${COMMON_PROPS[@]}" -o "$(win_path "$pub_multi")"; then
      grep -q "Generating native code (csharpc)" "$WORK/multi-link-rem.log"
      check_true "multi: LinkerArg removal invalidates LinkNative" "$?" "LinkNative was skipped"
    else
      echo "FAIL multi: LinkerArg removal publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/multi-link-rem.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  else
    echo "FAIL multi: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/multi.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 2. OptimizationPreference=Size, StackTraceSupport=false,
#    InvariantGlobalization=true, plus StripSymbols=false debug-info check
# ---------------------------------------------------------------------------
if should_run "options"; then
  mkdir -p "$WORK/options"
  cat > "$WORK/options/OptApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <OptimizationPreference>Size</OptimizationPreference>
    <StackTraceSupport>false</StackTraceSupport>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/options/Program.cs" <<'CS'
using System.Globalization;

AppContext.TryGetSwitch("System.Globalization.Invariant", out bool inv);
Console.WriteLine($"inv={inv};culture={CultureInfo.CurrentCulture.Name == ""}");
try
{
    throw new InvalidOperationException("boom");
}
catch (Exception ex)
{
    Console.WriteLine($"hasTrace={ex.StackTrace != null};msg={ex.Message}");
}
CS

  pub_opt="$WORK/options/pub"
  if run_publish "$WORK/opt.log" "$WORK/options/OptApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_opt")"; then
    rsp="$WORK/options/obj/Release/net11.0/$RID/native/OptApp.ilc.rsp"
    grep -q -- "--Os" "$rsp" \
      && grep -q -- "--feature:System.Globalization.Invariant=true" "$rsp" \
      && grep -q -- "--feature:System.Diagnostics.StackTrace.IsSupported=false" "$rsp"
    check_true "options: .ilc.rsp carries Size/Invariant/StackTrace=false flags" "$?"

    "$pub_opt/OptApp$EXE_SUFFIX" > "$WORK/opt.actual" 2>&1
    cat > "$WORK/opt.expected" <<'EOF'
inv=True;culture=True
hasTrace=False;msg=boom
EOF
    if [[ $HOST_OS == windows ]]; then
      perl -pi -e 's/\n/\r\n/g' "$WORK/opt.expected"
    fi
    check_diff "options: InvariantGlobalization + StackTraceSupport=false output" "$WORK/opt.expected" "$WORK/opt.actual"
    check_no_dlls "options" "$pub_opt"
  else
    echo "FAIL options: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/opt.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  if [[ $HOST_OS == linux ]]; then
    pub_unstripped="$WORK/options/pub-unstripped"
    if run_publish "$WORK/opt-nostrip.log" "$WORK/options/OptApp.csproj" -c Release -r "$RID" \
        "${COMMON_PROPS[@]}" -p:StripSymbols=false -o "$(win_path "$pub_unstripped")"; then
      readelf -S "$pub_unstripped/OptApp" | grep -q '\.debug_info' \
        && readelf -S "$pub_unstripped/OptApp" | grep -q '\.symtab'
      check_true "options: StripSymbols=false preserves DWARF .debug_info and .symtab" "$?"
    else
      echo "FAIL options: StripSymbols=false publish failed (rc=$pub_rc)"
      tail -n 30 "$WORK/opt-nostrip.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  fi
fi

# ---------------------------------------------------------------------------
# 3. DirectPInvoke + NativeLibrary (C static archive) + NativeSystemLibrary
#    (non-Windows)
# ---------------------------------------------------------------------------
if should_run "direct-pinvoke" && [[ $HOST_OS != windows ]]; then
  mkdir -p "$WORK/dp"
  cat > "$WORK/dp/native_math.c" <<'C'
int native_add(int a, int b) { return a + b; }
int native_scale(int x, int factor) { return x * factor; }
C
  "$CC" -c "$WORK/dp/native_math.c" -o "$WORK/dp/native_math.o"
  ar rcs "$WORK/dp/libnativemath.a" "$WORK/dp/native_math.o"

  cat > "$WORK/dp/DirectPInvokeApp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <ItemGroup>
    <DirectPInvoke Include="nativemath" />
    <NativeLibrary Include="libnativemath.a" />
    <NativeSystemLibrary Include="m" />
  </ItemGroup>
</Project>
XML
  cat > "$WORK/dp/Program.cs" <<'CS'
using System.Runtime.InteropServices;

Console.WriteLine($"add={Native.native_add(19, 23)} scale={Native.native_scale(5, 5)} floor={(int)Native.floor(3.75)}");

static partial class Native
{
    [DllImport("nativemath")]
    internal static extern int native_add(int a, int b);

    [DllImport("nativemath")]
    internal static extern int native_scale(int x, int factor);

    [DllImport("m")]
    internal static extern double floor(double x);
}
CS

  pub_dp="$WORK/dp/pub"
  if run_publish "$WORK/dp.log" "$WORK/dp/DirectPInvokeApp.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$pub_dp"; then
    "$pub_dp/DirectPInvokeApp" > "$WORK/dp.actual" 2>&1
    printf 'add=42 scale=25 floor=3\n' > "$WORK/dp.expected"
    check_diff "direct-pinvoke: static NativeLibrary + NativeSystemLibrary" "$WORK/dp.expected" "$WORK/dp.actual"
    check_no_dlls "direct-pinvoke" "$pub_dp"
  else
    echo "FAIL direct-pinvoke: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/dp.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 4. NativeLib=Shared and NativeLib=Static (Linux)
# ---------------------------------------------------------------------------
if should_run "nativelib" && [[ $HOST_OS == linux ]]; then
  mkdir -p "$WORK/nativelib"
  cat > "$WORK/nativelib/NativeExports.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/nativelib/Exports.cs" <<'CS'
using System.Runtime.InteropServices;

public static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "cs_add")]
    public static int Add(int a, int b) => a + b;

    [UnmanagedCallersOnly(EntryPoint = "cs_fib")]
    public static int Fib(int n)
    {
        if (n <= 1) return n;
        int a = 0, b = 1;
        for (int i = 2; i <= n; i++)
        {
            int next = a + b;
            a = b;
            b = next;
        }
        return b;
    }

    [UnmanagedCallersOnly(EntryPoint = "cs_log_sum")]
    public static int LogSum(int a, int b)
    {
        int sum = a + b;
        Console.WriteLine($"managed:{a}+{b}={sum}");
        return sum;
    }
}
CS

  cat > "$WORK/nativelib/host_shared.c" <<'C'
#include <dlfcn.h>
#include <stdio.h>

typedef int (*fn2)(int, int);
typedef int (*fn1)(int);

int main(int argc, char **argv) {
    void *h = dlopen(argv[1], RTLD_NOW);
    if (!h) { fprintf(stderr, "dlopen: %s\n", dlerror()); return 1; }
    fn2 cs_add = (fn2)dlsym(h, "cs_add");
    fn1 cs_fib = (fn1)dlsym(h, "cs_fib");
    fn2 cs_log_sum = (fn2)dlsym(h, "cs_log_sum");
    if (!cs_add || !cs_fib || !cs_log_sum) { fprintf(stderr, "dlsym failed\n"); return 2; }
    int s = cs_log_sum(10, 32);
    printf("add=%d fib=%d sum=%d\n", cs_add(7, 8), cs_fib(10), s);
    fflush(stdout);
    dlclose(h);
    return 0;
}
C

  cat > "$WORK/nativelib/host_static.c" <<'C'
#include <stdio.h>

extern int cs_add(int a, int b);
extern int cs_fib(int n);
extern int cs_log_sum(int a, int b);

int main(void) {
    int s = cs_log_sum(10, 32);
    printf("add=%d fib=%d sum=%d\n", cs_add(7, 8), cs_fib(10), s);
    fflush(stdout);
    return 0;
}
C

  cat > "$WORK/nativelib/expected" <<'EOF'
managed:10+32=42
add=15 fib=55 sum=42
EOF

  pub_shared="$WORK/nativelib/pub-shared"
  if run_publish "$WORK/nl-shared.log" "$WORK/nativelib/NativeExports.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -p:NativeLib=Shared -o "$pub_shared"; then
    [[ -f "$pub_shared/libNativeExports.so" ]]
    check_true "nativelib-shared: produced libNativeExports.so" "$?"
    "$CC" "$WORK/nativelib/host_shared.c" -ldl -o "$WORK/nativelib/host_shared"
    "$WORK/nativelib/host_shared" "$pub_shared/libNativeExports.so" > "$WORK/nl-shared.actual" 2>&1
    check_diff "nativelib-shared: dlopen/dlsym host output" "$WORK/nativelib/expected" "$WORK/nl-shared.actual"
    check_no_dlls "nativelib-shared" "$pub_shared"
  else
    echo "FAIL nativelib-shared: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/nl-shared.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi

  pub_static="$WORK/nativelib/pub-static"
  if run_publish "$WORK/nl-static.log" "$WORK/nativelib/NativeExports.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -p:NativeLib=Static -o "$pub_static"; then
    static_lib="$pub_static/NativeExports.a"
    [[ -f "$pub_static/libNativeExports.a" ]] && static_lib="$pub_static/libNativeExports.a"
    [[ -f "$static_lib" ]]
    check_true "nativelib-static: produced static archive" "$?"
    "$CC" "$WORK/nativelib/host_static.c" "$static_lib" -lpthread -ldl -lm -o "$WORK/nativelib/host_static"
    "$WORK/nativelib/host_static" > "$WORK/nl-static.actual" 2>&1
    check_diff "nativelib-static: linked C host output" "$WORK/nativelib/expected" "$WORK/nl-static.actual"
    check_no_dlls "nativelib-static" "$pub_static"
  else
    echo "FAIL nativelib-static: dotnet publish failed (rc=$pub_rc)"
    tail -n 30 "$WORK/nl-static.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 5. Small ASP.NET Core minimal API app under PublishAot=true (Linux: Kestrel)
# ---------------------------------------------------------------------------
if should_run "webapi" && [[ $HOST_OS == linux ]]; then
  mkdir -p "$WORK/web"
  cat > "$WORK/web/WebApi.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
</Project>
XML
  cat > "$WORK/web/Program.cs" <<'CS'
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
var app = builder.Build();
app.MapGet("/ping", () => "pong");
app.MapGet("/sum/{a:int}/{b:int}", (int a, int b) => $"{a + b}");
await app.StartAsync();
var port = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
    .Addresses.Select(a => new Uri(a).Port).Single();

foreach (var path in new[] { "/ping", "/sum/19/23", "/missing" })
    Console.WriteLine(path + " -> " + await Get(port, path));

await app.StopAsync();

static async Task<string> Get(int port, string path)
{
    using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port));
    await s.SendAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"), SocketFlags.None);
    using var ms = new MemoryStream();
    var buf = new byte[4096];
    int n;
    while ((n = await s.ReceiveAsync(buf, SocketFlags.None)) > 0)
        ms.Write(buf, 0, n);
    var text = Encoding.UTF8.GetString(ms.ToArray());
    var parts = text.Split("\r\n\r\n", 2);
    return parts[0].Split("\r\n")[0] + "|" + (parts.Length > 1 ? parts[1] : "");
}
CS

  "$DOTNET" build "$WORK/web/WebApi.csproj" -c Release -v quiet -nologo > /dev/null
  (cd "$WORK/web" && "$DOTNET" run -c Release --no-build -v quiet 2>/dev/null) > "$WORK/web.expected" || {
    echo "FAIL webapi: dotnet run failed"
    fail=$((fail + 1))
  }
  pub_web="$WORK/web/pub"
  if run_publish "$WORK/web.log" "$WORK/web/WebApi.csproj" -c Release -r "$RID" \
      "${COMMON_PROPS[@]}" -o "$(win_path "$pub_web")"; then
    "$pub_web/WebApi$EXE_SUFFIX" > "$WORK/web.actual" 2>&1
    check_diff "webapi: Kestrel MapGet self-request matches dotnet run" "$WORK/web.expected" "$WORK/web.actual"
    check_no_dlls "webapi" "$pub_web"
  else
    echo "FAIL webapi: dotnet publish failed (rc=$pub_rc)"
    cat "$WORK/web.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

# ---------------------------------------------------------------------------
# 6. NuGet package integration (<UseCsharpcPublishAot>true</UseCsharpcPublishAot>)
# ---------------------------------------------------------------------------
if should_run "nuget"; then
  mkdir -p "$WORK/nuget/feed" "$WORK/nuget/pkgs" "$WORK/nuget/app"
  VER="0.1.0-publishaot.$$"
  if "$DOTNET" pack "$ROOT/src/Csharpc.Sdk/Csharpc.Sdk.csproj" -c Release \
      -p:PackageVersion="$VER" -o "$(win_path "$WORK/nuget/feed")" -v quiet > "$WORK/nuget-pack.log" 2>&1; then
    cat > "$WORK/nuget/nuget.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="csharpc-local" value="$(win_path "$WORK/nuget/feed")" />
  </packageSources>
</configuration>
XML
    cat > "$WORK/nuget/app/NugetPublishAot.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="$VER" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML
    cat > "$WORK/nuget/app/Program.cs" <<'CS'
using System.Text.Json;
using System.Text.Json.Serialization;

var item = new Item("pkg", [10, 20, 30]);
Console.WriteLine(JsonSerializer.Serialize(item, AppJsonContext.Default.Item));

record Item(string Name, int[] Values);

[JsonSerializable(typeof(Item))]
partial class AppJsonContext : JsonSerializerContext;
CS

    pkgs_win="$(win_path "$WORK/nuget/pkgs")"
    feed_win="$(win_path "$WORK/nuget/feed")"
    cache_win="$(win_path "${NUGET_PACKAGES:-$HOME/.nuget/packages}")"
    if "$DOTNET" restore "$WORK/nuget/app/NugetPublishAot.csproj" \
        --configfile "$(win_path "$WORK/nuget/nuget.config")" \
        -r "$RID" -p:RestorePackagesPath="$pkgs_win" \
        --source "$feed_win" --source "$cache_win" -v quiet > "$WORK/nuget-restore.log" 2>&1; then
      (cd "$WORK/nuget/app" && "$DOTNET" run -c Release -r "$RID" --no-restore -v quiet \
        -p:RestorePackagesPath="$pkgs_win" 2>/dev/null) > "$WORK/nuget.expected"
      pub_nuget="$WORK/nuget/pub"
      if run_publish "$WORK/nuget-pub.log" "$WORK/nuget/app/NugetPublishAot.csproj" -c Release -r "$RID" \
          --no-restore -p:RestorePackagesPath="$pkgs_win" \
          -p:IlcToolsPath="$NONEXISTENT_ILC" \
          -o "$(win_path "$pub_nuget")"; then
        "$pub_nuget/NugetPublishAot$EXE_SUFFIX" > "$WORK/nuget.actual" 2>&1
        check_diff "nuget: UseCsharpcPublishAot=true matches dotnet run" "$WORK/nuget.expected" "$WORK/nuget.actual"
        check_no_dlls "nuget" "$pub_nuget"
      else
        echo "FAIL nuget: dotnet publish failed (rc=$pub_rc)"
        tail -n 30 "$WORK/nuget-pub.log" | sed 's/^/     /'
        fail=$((fail + 1))
      fi
    else
      echo "FAIL nuget: dotnet restore failed"
      tail -n 30 "$WORK/nuget-restore.log" | sed 's/^/     /'
      fail=$((fail + 1))
    fi
  else
    echo "FAIL nuget: dotnet pack Csharpc.Sdk failed"
    tail -n 30 "$WORK/nuget-pack.log" | sed 's/^/     /'
    fail=$((fail + 1))
  fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
