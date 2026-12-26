#!/usr/bin/env bash
# End-to-end LLVM PGO and profile-guided devirtualization / layout tests:
#   - Validation diagnostics (--pgo-gen/-O0, wasm32, mutually exclusive, missing profile, missing llvm-bolt)
#   - --sample-profile text format
#   - --pgo-gen=<path> embedding (@__llvm_profile_filename), LLVM_PROFILE_FILE override, directory output mode
#   - llvm-profdata merge -> --pgo-use across single-module and multi-partition (CSHARPC_OPT_UNITS=2) builds
#   - Hot-first guard promotion and unscrambled branch_weights metadata on a reverse-declared polymorphic program
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
CSHARPC="${CSHARPC:-$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
source "$ROOT/tests/platform.sh"

if [[ $HOST_OS != linux && $HOST_OS != macos && $HOST_OS != windows ]]; then
  echo "SKIP pgo: unsupported OS ($HOST_OS)"
  exit 0
fi

WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/cwd1" "$WORK/cwd2" "$WORK/pgo_dir"
pass=0; fail=0

ok() { echo "PASS $1"; pass=$((pass + 1)); }
bad() { echo "FAIL $1: $2"; fail=$((fail + 1)); }

host_path() {
  if [[ $HOST_OS == windows ]]; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

exe_ext=""
[[ $HOST_OS == windows ]] && exe_ext=".exe"

run_cs() {
  "$DOTNET" "$CSHARPC" "$@"
}

find_profdata() {
  if [[ -n "${CSHARPC_LLVM_PROFDATA:-}" && -x "${CSHARPC_LLVM_PROFDATA}" ]]; then
    printf '%s\n' "$CSHARPC_LLVM_PROFDATA"
    return 0
  fi
  for cand in llvm-profdata-20 llvm-profdata-19 llvm-profdata-18 llvm-profdata; do
    if command -v "$cand" > /dev/null 2>&1; then
      command -v "$cand"
      return 0
    fi
  done
  if [[ -d /usr/lib/llvm-20/bin && -x /usr/lib/llvm-20/bin/llvm-profdata ]]; then
    printf '%s\n' /usr/lib/llvm-20/bin/llvm-profdata
    return 0
  fi
  return 1
}

cat > "$WORK/poly_rev.cs" <<'EOF'
using System;

interface IOp { int Apply(int x); }
sealed class ColdOp1 : IOp { public int Apply(int x) => x + 7; }
sealed class ColdOp2 : IOp { public int Apply(int x) => x - 11; }
sealed class WarmOp : IOp { public int Apply(int x) => x ^ 0x5a5a; }
sealed class HotOp : IOp { public int Apply(int x) => x * 3 + 1; }

abstract class BaseWork { public abstract int Step(int x); }
sealed class ColdWork1 : BaseWork { public override int Step(int x) => x + 19; }
sealed class ColdWork2 : BaseWork { public override int Step(int x) => x - 23; }
sealed class WarmWork : BaseWork { public override int Step(int x) => x * 5 - 3; }
sealed class HotWork : BaseWork { public override int Step(int x) => (x + 13) ^ (x >> 1); }

static class Program
{
    static int RunIface(IOp op, int x) => op.Apply(x);
    static int RunVirt(BaseWork w, int x) => w.Step(x);
    static void NeverCalled() => Console.WriteLine("cold");

    static void Main()
    {
        IOp[] ops = [new HotOp(), new WarmOp(), new ColdOp1(), new ColdOp2()];
        BaseWork[] works = [new HotWork(), new WarmWork(), new ColdWork1(), new ColdWork2()];
        long sum = 0;
        for (int i = 0; i < 200_000; i++)
        {
            int idx = (i & 31) < 27 ? 0 : (i & 31) < 30 ? 1 : (i & 1) == 0 ? 2 : 3;
            sum += RunIface(ops[idx], i);
            sum += RunVirt(works[idx], i);
        }
        if (sum == 0) NeverCalled();
        Console.WriteLine(sum);
    }
}
EOF

# 1. Validation diagnostics
: > "$WORK/dummy.bolt"
expect_diag() {
  local name="$1" needle="$2"
  shift 2
  local out
  if out="$(run_cs "$@" 2>&1)"; then
    bad "$name" "expected non-zero exit, got 0"
  elif grep -qF -- "$needle" <<< "$out"; then
    ok "$name"
  else
    bad "$name" "missing '$needle' in: $out"
  fi
}

expect_diag "diag-wasm" "is not supported by csharpc yet" "$WORK/poly_rev.cs" --target wasm32-wasip1 --pgo-gen -O2 -o "$WORK/x.wasm"
expect_diag "diag-o0" "require optimization" "$WORK/poly_rev.cs" --pgo-gen -O0 -o "$WORK/x$exe_ext"
expect_diag "diag-mutex" "mutually exclusive" "$WORK/poly_rev.cs" --pgo-gen --pgo-use "$WORK/dummy.bolt" -O2 -o "$WORK/x$exe_ext"
expect_diag "diag-missing-prof" "not found" "$WORK/poly_rev.cs" --pgo-use "$WORK/no-such.profdata" -O2 -o "$WORK/x$exe_ext"
if [[ $HOST_OS == linux ]] && ! command -v llvm-bolt-20 > /dev/null 2>&1 && ! command -v llvm-bolt > /dev/null 2>&1; then
  expect_diag "diag-missing-bolt" "--bolt requires llvm-bolt" "$WORK/poly_rev.cs" --bolt "$WORK/dummy.bolt" -O2 -o "$WORK/x$exe_ext"
fi

# 2. Baseline output
if ! run_cs "$WORK/poly_rev.cs" -O2 -o "$WORK/poly.base$exe_ext" > "$WORK/build.log" 2>&1; then
  bad "poly-base-build" "$(cat "$WORK/build.log")"; echo "$pass passed, $fail failed"; exit 1
fi
"$WORK/poly.base$exe_ext" > "$WORK/poly.base.out"

# 3. SamplePGO text profile
cat > "$WORK/sample.txt" <<'EOF'
_CNA8poly_rev7Program4MainEv:500000:100
 1: 500000
EOF
if run_cs "$WORK/poly_rev.cs" -O2 --sample-profile="$(host_path "$WORK/sample.txt")" -o "$WORK/poly.sample$exe_ext" > "$WORK/build.log" 2>&1 \
   && "$WORK/poly.sample$exe_ext" > "$WORK/poly.sample.out" \
   && diff -u "$WORK/poly.base.out" "$WORK/poly.sample.out"; then
  ok "sample-profile-text"
else
  bad "sample-profile-text" "$(tail -n 20 "$WORK/build.log")"
fi

if ! PROFDATA="$(find_profdata)"; then
  echo "SKIP pgo-merge-use: llvm-profdata not found on PATH"
  echo "$pass passed, $fail failed"
  [[ $fail -eq 0 ]]
  exit $?
fi

# 4. Single-module --pgo-gen -> override -> merge -> --pgo-use + IR guard order / weights
if run_cs "$WORK/poly_rev.cs" -O2 --pgo-gen="$(host_path "$WORK/poly.profraw")" -o "$WORK/poly.gen$exe_ext" > "$WORK/build.log" 2>&1 \
   && (cd "$WORK/cwd1" && env -u LLVM_PROFILE_FILE "$WORK/poly.gen$exe_ext" > "$WORK/poly.gen1.out") \
   && diff -u "$WORK/poly.base.out" "$WORK/poly.gen1.out" \
   && [[ -s "$WORK/poly.profraw" && ! -e "$WORK/cwd1/default.profraw" ]]; then
  ok "pgo-gen-embedded-path"
else
  bad "pgo-gen-embedded-path" "$(tail -n 20 "$WORK/build.log")"
fi

rm -f "$WORK/poly.profraw"
if (cd "$WORK/cwd1" && LLVM_PROFILE_FILE="$(host_path "$WORK/poly_override.profraw")" "$WORK/poly.gen$exe_ext" > "$WORK/poly.gen2.out") \
   && diff -u "$WORK/poly.base.out" "$WORK/poly.gen2.out" \
   && [[ -s "$WORK/poly_override.profraw" && ! -e "$WORK/poly.profraw" && ! -e "$WORK/cwd1/default.profraw" ]]; then
  ok "pgo-gen-env-override"
else
  bad "pgo-gen-env-override" "LLVM_PROFILE_FILE override failed"
fi

if run_cs "$WORK/poly_rev.cs" -O2 --pgo-gen="$(host_path "$WORK/pgo_dir/")" -o "$WORK/poly.dir$exe_ext" > "$WORK/build.log" 2>&1 \
   && (cd "$WORK/cwd1" && env -u LLVM_PROFILE_FILE "$WORK/poly.dir$exe_ext" > /dev/null) \
   && compgen -G "$WORK/pgo_dir/default_*.profraw" > /dev/null \
   && [[ ! -e "$WORK/cwd1/default.profraw" ]]; then
  ok "pgo-gen-directory-mode"
else
  bad "pgo-gen-directory-mode" "$(tail -n 20 "$WORK/build.log")"
fi

if run_cs "$WORK/poly_rev.cs" -O2 --pgo-gen="$(host_path "$WORK/new_pgo_dir/")" -o "$WORK/poly.newdir$exe_ext" > "$WORK/build.log" 2>&1 \
   && (cd "$WORK/cwd1" && env -u LLVM_PROFILE_FILE "$WORK/poly.newdir$exe_ext" > /dev/null) \
   && [[ -d "$WORK/new_pgo_dir" ]] \
   && compgen -G "$WORK/new_pgo_dir/default_*.profraw" > /dev/null \
   && [[ ! -e "$WORK/cwd1/default.profraw" ]]; then
  ok "pgo-gen-new-directory-mode"
else
  bad "pgo-gen-new-directory-mode" "$(tail -n 20 "$WORK/build.log")"
fi

if "$PROFDATA" merge -o "$WORK/poly.profdata" "$WORK/poly_override.profraw" \
   && run_cs "$WORK/poly_rev.cs" -O2 --pgo-use="$(host_path "$WORK/poly.profdata")" -o "$WORK/poly.pgo$exe_ext" > "$WORK/build.log" 2>&1 \
   && "$WORK/poly.pgo$exe_ext" > "$WORK/poly.pgo.out" \
   && diff -u "$WORK/poly.base.out" "$WORK/poly.pgo.out"; then
  ok "pgo-use-single-module"
else
  bad "pgo-use-single-module" "$(tail -n 20 "$WORK/build.log")"
fi

if run_cs "$WORK/poly_rev.cs" -O2 --pgo-use="$(host_path "$WORK/poly.profdata")" --emit llvm-ir -o "$WORK/poly.pgo.ll" > "$WORK/build.log" 2>&1; then
  if python3 - "$WORK/poly.pgo.ll" <<'PY'
import re, sys
text = open(sys.argv[1]).read()
weights = {int(m.group(1)): (int(m.group(2)), int(m.group(3)))
           for m in re.finditer(r'^!(\d+) = !\{!"branch_weights", i32 (\d+), i32 (\d+)\}$', text, re.M)}
iface = re.findall(r'icmp eq ptr %mt[^,]*, @_CNA8poly_rev(5HotOp|6WarmOp|7ColdOp1|7ColdOp2)2MTE\n\s+br i1 %\d+, label %[^,]+, label %[^,]+, !prof !(\d+)', text)
virt = re.findall(r'icmp eq ptr %mt[^,]*, @_CNA8poly_rev(7HotWork|8WarmWork|9ColdWork1|9ColdWork2)2MTE\n\s+br i1 %\d+, label %[^,]+, label %[^,]+, !prof !(\d+)', text)
want_i = [("5HotOp", (168750, 31250)), ("6WarmOp", (18750, 12500)), ("7ColdOp1", (6250, 6250))]
want_v = [("7HotWork", (168750, 31250)), ("8WarmWork", (18750, 12500)), ("9ColdWork1", (6250, 6250))]
got_i = [(n, weights.get(int(w))) for n, w in iface]
got_v = [(n, weights.get(int(w))) for n, w in virt]
assert got_i == want_i, f"iface mismatch: got {got_i}, want {want_i}"
assert got_v == want_v, f"virt mismatch: got {got_v}, want {want_v}"
PY
  then
    ok "pgo-guard-order-and-weights"
  else
    bad "pgo-guard-order-and-weights" "unexpected guard order or branch_weights"
  fi
else
  bad "pgo-guard-order-and-weights" "$(tail -n 20 "$WORK/build.log")"
fi

# 5. Multi-function :ir text profile (also verifying no-blank-line function boundaries)
if "$PROFDATA" merge --text -o "$WORK/poly.text.prof" "$WORK/poly_override.profraw" \
   && run_cs "$WORK/poly_rev.cs" -O2 --pgo-use="$(host_path "$WORK/poly.text.prof")" --emit llvm-ir -o "$WORK/poly.text.ll" > "$WORK/build.log" 2>&1 \
   && python3 - "$WORK/poly.text.ll" <<'PY'
import re, sys
text = open(sys.argv[1]).read()
weights = {int(m.group(1)): (int(m.group(2)), int(m.group(3)))
           for m in re.finditer(r'^!(\d+) = !\{!"branch_weights", i32 (\d+), i32 (\d+)\}$', text, re.M)}
iface = re.findall(r'icmp eq ptr %mt[^,]*, @_CNA8poly_rev(5HotOp|6WarmOp|7ColdOp1|7ColdOp2)2MTE\n\s+br i1 %\d+, label %[^,]+, label %[^,]+, !prof !(\d+)', text)
virt = re.findall(r'icmp eq ptr %mt[^,]*, @_CNA8poly_rev(7HotWork|8WarmWork|9ColdWork1|9ColdWork2)2MTE\n\s+br i1 %\d+, label %[^,]+, label %[^,]+, !prof !(\d+)', text)
want_i = [("5HotOp", (168750, 31250)), ("6WarmOp", (18750, 12500)), ("7ColdOp1", (6250, 6250))]
want_v = [("7HotWork", (168750, 31250)), ("8WarmWork", (18750, 12500)), ("9ColdWork1", (6250, 6250))]
assert [(n, weights.get(int(w))) for n, w in iface] == want_i, iface
assert [(n, weights.get(int(w))) for n, w in virt] == want_v, virt
PY
then
  ok "pgo-use-text-ir-profile"
else
  bad "pgo-use-text-ir-profile" "$(tail -n 20 "$WORK/build.log")"
fi

# 6. Non-lld fallback on Linux (auto symbol ordering skipped cleanly when lld is absent)
if [[ $HOST_OS == linux ]] && command -v ld.bfd > /dev/null 2>&1; then
  if CSHARPC_LD=bfd run_cs "$WORK/poly_rev.cs" -O2 --pgo-use="$(host_path "$WORK/poly.profdata")" -o "$WORK/poly.bfd" > "$WORK/build.log" 2>&1 \
     && "$WORK/poly.bfd" > "$WORK/poly.bfd.out" \
     && diff -u "$WORK/poly.base.out" "$WORK/poly.bfd.out"; then
    ok "pgo-use-non-lld-fallback"
  else
    bad "pgo-use-non-lld-fallback" "$(tail -n 20 "$WORK/build.log")"
  fi
fi

# 7. Multi-partition ParallelOptimize (CSHARPC_OPT_UNITS=4, exercises Cold partitions) on tests/size/uri.cs
if run_cs "$ROOT/tests/size/uri.cs" -O2 -o "$WORK/uri.base$exe_ext" > "$WORK/build.log" 2>&1 \
   && "$WORK/uri.base$exe_ext" > "$WORK/uri.base.out" \
   && CSHARPC_OPT_UNITS=4 run_cs "$ROOT/tests/size/uri.cs" -O2 --pgo-gen="$(host_path "$WORK/uri.profraw")" -o "$WORK/uri.gen$exe_ext" > "$WORK/build.log" 2>&1 \
   && (cd "$WORK/cwd2" && env -u LLVM_PROFILE_FILE "$WORK/uri.gen$exe_ext" > "$WORK/uri.gen.out") \
   && diff -u "$WORK/uri.base.out" "$WORK/uri.gen.out" \
   && [[ -s "$WORK/uri.profraw" && ! -e "$WORK/cwd2/default.profraw" ]] \
   && "$PROFDATA" merge -o "$WORK/uri.profdata" "$WORK/uri.profraw" \
   && CSHARPC_OPT_UNITS=4 run_cs "$ROOT/tests/size/uri.cs" -O2 --pgo-use="$(host_path "$WORK/uri.profdata")" -o "$WORK/uri.pgo$exe_ext" > "$WORK/build.log" 2>&1 \
   && "$WORK/uri.pgo$exe_ext" > "$WORK/uri.pgo.out" \
   && diff -u "$WORK/uri.base.out" "$WORK/uri.pgo.out"; then
  ok "pgo-multipartition-uri"
else
  bad "pgo-multipartition-uri" "$(tail -n 20 "$WORK/build.log")"
fi

# 8. --ilc mode --pgo-gen=<path> preserves inline output path (regression: IlcCompat.SplitOption discarded inlineVal)
mkdir -p "$WORK/ilc_pgo" "$WORK/cwd3"
cat > "$WORK/ilc_pgo/IlcPgo.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
EOF
cat > "$WORK/ilc_pgo/Program.cs" <<'EOF'
Console.WriteLine("ilc-pgo-ok");
EOF
if "$DOTNET" build "$WORK/ilc_pgo/IlcPgo.csproj" -c Release -v quiet -nologo > "$WORK/ilc_build.log" 2>&1 \
   && run_cs --ilc "$(host_path "$WORK/ilc_pgo/bin/Release/net11.0/IlcPgo.dll")" -O --emit:exe --pgo-gen="$(host_path "$WORK/ilc.profraw")" -o "$(host_path "$WORK/ilc_pgo_bin$exe_ext")" > "$WORK/build.log" 2>&1 \
   && (cd "$WORK/cwd3" && env -u LLVM_PROFILE_FILE "$WORK/ilc_pgo_bin$exe_ext" > "$WORK/ilc.out") \
   && [[ "$(tr -d '\r' < "$WORK/ilc.out")" == "ilc-pgo-ok" ]] \
   && [[ -s "$WORK/ilc.profraw" && ! -e "$WORK/cwd3/default.profraw" ]]; then
  ok "pgo-ilc-gen-embedded-path"
else
  bad "pgo-ilc-gen-embedded-path" "$(tail -n 20 "$WORK/build.log")"
fi

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
