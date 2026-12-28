#!/usr/bin/env bash
# Native WASI Preview 2 (wasm32-wasip2) components and finalized exnref WebAssembly EH (try_table + throw) (#1064).
# Exercises:
#   1. Native --target wasm32-wasip2 CLI (from C# source at -O2/-O0 and from compiled IL .dll):
#      try/catch/finally, `when` filters (including a throwing filter), rethrow (`throw;`),
#      Exception.StackTrace, async/await, and CSRT_GC_STRESS=1; verifies Preview 2 component magic
#      (00 61 73 6d 0d 00 01 00) and `wasm-tools validate --features all`.
#   2. Unhandled exception on wasm32-wasip2 exits 134 with "Unhandled exception. " on stderr.
#   3. Native --target wasm32-wasip2 --nativelib produces a valid Preview 2 component.
#   4. A -O2 wasm32-wasip1 binary with try/catch emits `try_table` and `throw` with zero `csrt_pending_exception`.
#   5. CSHARPC_WASM_EH=polling fallback on wasm32-wasip1 still compiles and matches output.
source "$(dirname "${BASH_SOURCE[0]}")/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
WASMTIME="${WASMTIME:-wasmtime}"
WASM_TOOLS="${WASM_TOOLS:-wasm-tools}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false

if ! command -v "$WASMTIME" >/dev/null 2>&1; then
  echo "SKIP wasm-wasip2: wasmtime not on PATH"
  exit 0
fi
if ! command -v "$WASM_TOOLS" >/dev/null 2>&1; then
  echo "SKIP wasm-wasip2: wasm-tools not on PATH"
  exit 0
fi

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -m:1 -v quiet -nologo >/dev/null \
  || { echo "FAIL wasm-wasip2: compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
pass=0
fail=0

ok() { echo "PASS $1"; pass=$((pass + 1)); }
bad() { echo "FAIL $1: $2"; fail=$((fail + 1)); }

check_component_magic() {
  local label="$1" wasm="$2" magic
  magic="$(od -An -tx1 -N 8 "$wasm" | tr -s ' ' | sed 's/^ //; s/ $//')"
  if [[ "$magic" == "00 61 73 6d 0d 00 01 00" ]]; then
    ok "$label component magic"
  else
    bad "$label component magic" "got '$magic' (expected '00 61 73 6d 0d 00 01 00')"
  fi
}

cat > "$WORK/App.cs" << 'EOF'
using System;
using System.Threading.Tasks;

public static class Program
{
    private static int FilterCalls = 0;

    private static bool FilterCheck(Exception e, bool throwInFilter)
    {
        FilterCalls++;
        if (throwInFilter) throw new InvalidOperationException("inside filter");
        return e.Message == "match";
    }

    private static void ThrowMsg(string msg) => throw new ArgumentException(msg);

    private static void RethrowHelper()
    {
        try
        {
            ThrowMsg("rethrow-me");
        }
        catch (ArgumentException)
        {
            throw;
        }
    }

    private static async Task<string> AsyncEh()
    {
        await Task.Yield();
        try
        {
            throw new InvalidOperationException("async-boom");
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    public static async Task<int> Main()
    {
        // 1. Basic try/catch/finally
        string log = "";
        try
        {
            log += "try:";
            ThrowMsg("boom");
        }
        catch (ArgumentException ex)
        {
            log += $"catch({ex.Message}):";
        }
        finally
        {
            log += "finally";
        }
        Console.WriteLine(log);

        // 2. Filter matching and throwing filter (ECMA-335: throwing filter declines)
        try
        {
            ThrowMsg("skip");
        }
        catch (ArgumentException e) when (FilterCheck(e, throwInFilter: true))
        {
            Console.WriteLine("filter:wrong-throw");
        }
        catch (ArgumentException e) when (FilterCheck(e, throwInFilter: false))
        {
            Console.WriteLine("filter:wrong-match");
        }
        catch (ArgumentException)
        {
            Console.WriteLine($"filter:fallback:{FilterCalls}");
        }

        // 3. Rethrow preserves stack trace frames
        try
        {
            RethrowHelper();
        }
        catch (ArgumentException ex)
        {
            string st = ex.StackTrace ?? "";
            Console.WriteLine($"rethrow:{ex.Message}:has_throw={st.Contains("ThrowMsg")}:has_helper={st.Contains("RethrowHelper")}");
        }

        // 4. Async try/catch
        Console.WriteLine("async:" + await AsyncEh());

        // 5. Allocate strings across calls to exercise RootSpilling + invoke safepoints
        int sum = 0;
        for (int i = 1; i <= 20; i++)
        {
            string s = i.ToString();
            sum += s.Length;
        }
        Console.WriteLine("alloc:" + sum);
        return 0;
    }
}
EOF

cat > "$WORK/expected.txt" << 'EOF'
try:catch(boom):finally
filter:fallback:2
rethrow:rethrow-me:has_throw=True:has_helper=True
async:async-boom
alloc:31
EOF

cat > "$WORK/Unhandled.cs" << 'EOF'
using System;
throw new InvalidOperationException("top-level-boom");
EOF

cat > "$WORK/Reactor.cs" << 'EOF'
using System.Runtime.InteropServices;
public static class Lib
{
    [UnmanagedCallersOnly(EntryPoint = "add")]
    public static int Add(int a, int b) => a + b;
}
EOF

# Build App.cs as an IL assembly too.
mkdir -p "$WORK/app-il"
cat > "$WORK/app-il/AppIl.csproj" << 'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>AppIl</AssemblyName>
  </PropertyGroup>
</Project>
EOF
cp "$WORK/App.cs" "$WORK/app-il/"
"$DOTNET" build "$WORK/app-il/AppIl.csproj" -c Release -m:1 -v quiet -nologo >/dev/null \
  || { echo "FAIL wasm-wasip2: building AppIl.dll failed"; exit 1; }
APP_DLL="$WORK/app-il/bin/Release/net11.0/AppIl.dll"

check_cli_run() {
  local label="$1" wasm="$2" extra_env="${3:-}"
  if ! "$WASM_TOOLS" validate --features all "$wasm" >"$WORK/log" 2>&1; then
    bad "$label validate" "$(cat "$WORK/log")"; return
  fi
  local got rc
  if [[ -n "$extra_env" ]]; then
    got="$(env $extra_env "$ROOT/tests/wasm-run.sh" "$wasm" 2>"$WORK/err")"
  else
    got="$("$ROOT/tests/wasm-run.sh" "$wasm" 2>"$WORK/err")"
  fi
  rc=$?
  if [[ $rc -ne 0 ]]; then
    bad "$label run" "exit=$rc err='$(cat "$WORK/err")' out='$got'"
    return
  fi
  if diff -u "$WORK/expected.txt" <(printf '%s\n' "$got") >"$WORK/diff" 2>&1; then
    ok "$label run"
  else
    bad "$label output" "$(cat "$WORK/diff")"
  fi
}

# 1. Native wasm32-wasip2 from source (-O2 and -O0) + GC stress
for opt in -O2 -O0; do
  wasm="$WORK/app-p2${opt}.wasm"
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/App.cs" --target wasm32-wasip2 "$opt" -o "$wasm" >"$WORK/log" 2>&1; then
    check_component_magic "wasip2 source ($opt)" "$wasm"
    check_cli_run "wasip2 source ($opt)" "$wasm"
    if [[ "$opt" == "-O2" ]]; then
      check_cli_run "wasip2 source ($opt) [GC stress]" "$wasm" "CSRT_GC_STRESS=1"
    fi
  else
    bad "compile wasip2 source ($opt)" "$(cat "$WORK/log")"
  fi
done

# 2. Native wasm32-wasip2 from IL (-O2)
wasm_il="$WORK/app-p2-il.wasm"
if "$DOTNET" "$CSHARPC_DLL" "$APP_DLL" --target wasm32-wasip2 -O2 -o "$wasm_il" >"$WORK/log" 2>&1; then
  check_component_magic "wasip2 IL (-O2)" "$wasm_il"
  check_cli_run "wasip2 IL (-O2)" "$wasm_il"
else
  bad "compile wasip2 IL (-O2)" "$(cat "$WORK/log")"
fi

# 3. Unhandled exception on wasm32-wasip2 exits 134 with "Unhandled exception. "
wasm_unh="$WORK/unhandled-p2.wasm"
if "$DOTNET" "$CSHARPC_DLL" "$WORK/Unhandled.cs" --target wasm32-wasip2 -O2 -o "$wasm_unh" >"$WORK/log" 2>&1; then
  "$ROOT/tests/wasm-run.sh" "$wasm_unh" >"$WORK/out" 2>"$WORK/err"
  rc=$?
  if [[ $rc -eq 134 ]] && grep -q "Unhandled exception\. System\.InvalidOperationException: top-level-boom" "$WORK/err"; then
    ok "wasip2 unhandled exception exit 134"
  else
    bad "wasip2 unhandled exception" "exit=$rc stderr='$(cat "$WORK/err")'"
  fi
else
  bad "compile wasip2 unhandled" "$(cat "$WORK/log")"
fi

# 4. Native wasm32-wasip2 --nativelib reactor component
wasm_reactor="$WORK/reactor-p2.wasm"
if "$DOTNET" "$CSHARPC_DLL" "$WORK/Reactor.cs" --target wasm32-wasip2 --nativelib -O2 -o "$wasm_reactor" >"$WORK/log" 2>&1; then
  check_component_magic "wasip2 reactor (-O2)" "$wasm_reactor"
  if "$WASM_TOOLS" validate --features all "$wasm_reactor" >"$WORK/log" 2>&1; then
    ok "wasip2 reactor validate"
  else
    bad "wasip2 reactor validate" "$(cat "$WORK/log")"
  fi
else
  bad "compile wasip2 reactor" "$(cat "$WORK/log")"
fi

# 5. Verify exnref try_table/throw emitted on wasm32-wasip1 -O2 with zero csrt_pending_exception
wasm_p1="$WORK/app-p1-exnref.wasm"
if "$DOTNET" "$CSHARPC_DLL" "$WORK/App.cs" --target wasm32-wasip1 -O2 -o "$wasm_p1" >"$WORK/log" 2>&1; then
  check_cli_run "wasip1 exnref (-O2)" "$wasm_p1"
  if "$WASM_TOOLS" print "$wasm_p1" >"$WORK/app-p1.wat" 2>"$WORK/log"; then
    if grep -q "try_table" "$WORK/app-p1.wat" && grep -qE "^\s*throw\b" "$WORK/app-p1.wat" && grep -qE "^\s*\(tag\b" "$WORK/app-p1.wat"; then
      ok "wasip1 exnref emits try_table, throw, and tag"
    else
      bad "wasip1 exnref WAT check" "missing try_table, throw, or tag in WAT"
    fi
  else
    bad "wasip1 exnref wasm-tools print" "$(cat "$WORK/log")"
  fi
  # Stripped -O2 .wasm has no name section, so verify csrt_pending_exception absence in LLVM IR.
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/App.cs" --target wasm32-wasip1 -O2 --emit llvm-ir -o "$WORK/app-p1-exnref.ll" >"$WORK/log" 2>&1; then
    if grep -q "csrt_pending_exception" "$WORK/app-p1-exnref.ll"; then
      bad "wasip1 exnref no pending global" "csrt_pending_exception still present in LLVM IR"
    else
      ok "wasip1 exnref zero csrt_pending_exception"
    fi
  else
    bad "wasip1 exnref emit llvm-ir" "$(cat "$WORK/log")"
  fi
else
  bad "compile wasip1 exnref" "$(cat "$WORK/log")"
fi

# 6. Polling fallback on wasm32-wasip1
wasm_poll="$WORK/app-p1-polling.wasm"
if CSHARPC_WASM_EH=polling "$DOTNET" "$CSHARPC_DLL" "$WORK/App.cs" --target wasm32-wasip1 -O2 -o "$wasm_poll" >"$WORK/log" 2>&1; then
  check_cli_run "wasip1 polling fallback (-O2)" "$wasm_poll"
  if "$WASM_TOOLS" print "$wasm_poll" >"$WORK/app-p1-poll.wat" 2>"$WORK/log"; then
    if ! grep -q "try_table" "$WORK/app-p1-poll.wat" && ! grep -qE "^\s*throw\b" "$WORK/app-p1-poll.wat" && ! grep -qE "^\s*\(tag\b" "$WORK/app-p1-poll.wat"; then
      ok "wasip1 polling fallback WAT omits try_table, throw, and tag"
    else
      bad "wasip1 polling fallback WAT check" "unexpected try_table, throw, or tag in WAT"
    fi
  else
    bad "wasip1 polling fallback wasm-tools print" "$(cat "$WORK/log")"
  fi
  # Stripped -O2 .wasm has no name section, so verify csrt_pending_exception usage in LLVM IR.
  if CSHARPC_WASM_EH=polling "$DOTNET" "$CSHARPC_DLL" "$WORK/App.cs" --target wasm32-wasip1 -O2 --emit llvm-ir -o "$WORK/app-p1-poll.ll" >"$WORK/log" 2>&1; then
    if grep -q "csrt_pending_exception" "$WORK/app-p1-poll.ll"; then
      ok "wasip1 polling fallback LLVM IR uses csrt_pending_exception"
    else
      bad "wasip1 polling fallback LLVM IR check" "missing csrt_pending_exception in LLVM IR"
    fi
  else
    bad "wasip1 polling fallback emit llvm-ir" "$(cat "$WORK/log")"
  fi
else
  bad "compile wasip1 polling fallback" "$(cat "$WORK/log")"
fi

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
