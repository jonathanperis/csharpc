#!/usr/bin/env bash
# Toolchain discovery: the C compiler that builds the runtime must match the libLLVM that reads its bitcode.
#
#   1. With no --cc / CSHARPC_CC, csharpc uses the clang of the LLVM install it loaded libLLVM from, not
#      whatever `clang` is first on PATH (Apple clang, or a clang from a newer LLVM, writes bitcode an
#      older libLLVM can't read).
#   2. When the runtime's bitcode can't be read, the error says why and what to set.
#
# Linux and macOS (Homebrew llvm@18 / apt's llvm-18); skipped elsewhere or when no such install exists.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
pass=0; fail=0

lib=""
for candidate in /usr/lib/llvm-18/lib/libLLVM.so "$(brew --prefix llvm@18 2>/dev/null)/lib/libLLVM.dylib"; do
  [[ -f "$candidate" && -x "$(dirname "$candidate")/../bin/clang" ]] && { lib="$candidate"; break; }
done
if [[ -z "$lib" || "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then echo "SKIP toolchain: no LLVM 18 install with a clang next to libLLVM"; exit 0; fi
real_clang="$(cd "$(dirname "$lib")/../bin" && pwd)/clang"

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
echo 'System.Console.WriteLine("hi");' > "$WORK/hello.cs"

# 1. A `clang` on PATH that is unusable: the install's own clang must be preferred.
mkdir -p "$WORK/fakebin"
printf '#!/bin/sh\necho "fake clang from PATH: must not be used" >&2\nexit 1\n' > "$WORK/fakebin/clang"
chmod +x "$WORK/fakebin/clang"
if env PATH="$WORK/fakebin:$PATH" XDG_CACHE_HOME="$WORK/cache1" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -o "$WORK/hello" > "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello")" == "hi" ]]; then echo "PASS the clang next to libLLVM is preferred over PATH's"; pass=$((pass+1))
else echo "FAIL the clang next to libLLVM is preferred over PATH's"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# 2. A compiler whose bitcode libLLVM can't read: the message names the cause and the fix.
cat > "$WORK/badclang" <<SH
#!/bin/sh
"$real_clang" "\$@" || exit \$?
prev=""
for arg in "\$@"; do
  [ "\$prev" = "-o" ] && out="\$arg"
  prev="\$arg"
done
case " \$* " in *" -emit-llvm "*) printf 'not bitcode' > "\$out" ;; esac
SH
chmod +x "$WORK/badclang"
if env XDG_CACHE_HOME="$WORK/cache2" CSHARPC_CC="$WORK/badclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -o "$WORK/hello2" > "$WORK/log" 2>&1; then
  echo "FAIL unreadable runtime bitcode: compiled anyway"; fail=$((fail+1))
elif grep -q "set CSHARPC_CC" "$WORK/log" && ! grep -q "Unhandled exception" "$WORK/log"; then echo "PASS unreadable runtime bitcode: the message says what to set"; pass=$((pass+1))
else echo "FAIL unreadable runtime bitcode: unhelpful message"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# 3. Runtime cache keys on `CC --version`: switching compiler version behind the same CC path produces a new cache entry (#968).
cat > "$WORK/verclang" <<SH
#!/bin/sh
if [ "\$1" = "--version" ]; then
  echo "clang version 18.1.0 (fake-tag-\${FAKE_VER:-1})"
  exit 0
fi
exec "$real_clang" "\$@"
SH
chmod +x "$WORK/verclang"
if env XDG_CACHE_HOME="$WORK/cache3" FAKE_VER=1 CSHARPC_CC="$WORK/verclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -O0 -o "$WORK/hello3a" > "$WORK/log" 2>&1 \
   && count1="$(ls "$WORK/cache3/csharpc"/csrt-*.o 2>/dev/null | wc -l)" \
   && env XDG_CACHE_HOME="$WORK/cache3" FAKE_VER=2 CSHARPC_CC="$WORK/verclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -O0 -o "$WORK/hello3b" > "$WORK/log" 2>&1 \
   && count2="$(ls "$WORK/cache3/csharpc"/csrt-*.o 2>/dev/null | wc -l)" \
   && [[ "$count1" -eq 1 && "$count2" -eq 2 ]]; then
  echo "PASS runtime cache keys on CC --version (avoids stale objects across clang upgrades)"
  pass=$((pass+1))
else
  echo "FAIL runtime cache did not differentiate CC --version ($count1 -> $count2)"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
fi

# 4. A clang newer than libLLVM (e.g. NDK clang 19 with libLLVM 18) automatically falls back to runtime objects without --no-runtime-lto (#968).
cat > "$WORK/newerclang" <<SH
#!/bin/sh
if [ "\$1" = "--version" ]; then
  echo "Android (fake) clang version 19.0.1"
  exit 0
fi
case " \$* " in *" -emit-llvm "*) echo "should not emit bitcode for newer clang" >&2; exit 1 ;; esac
exec "$real_clang" "\$@"
SH
chmod +x "$WORK/newerclang"
if env XDG_CACHE_HOME="$WORK/cache4" CSHARPC_CC="$WORK/newerclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -O2 -o "$WORK/hello4" > "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello4")" == "hi" ]]; then
  echo "PASS newer clang LLVM version automatically falls back from runtime LTO bitcode to objects"
  pass=$((pass+1))
else
  echo "FAIL newer clang LLVM version did not fall back cleanly to runtime objects"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
fi

# 5. ilc object emission with a newer clang refuses to silently omit the runtime.
mkdir -p "$WORK/ilcapp"
cat > "$WORK/ilcapp/IlcHello.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
echo 'System.Console.WriteLine("hi");' > "$WORK/ilcapp/Program.cs"
"$DOTNET" build "$WORK/ilcapp/IlcHello.csproj" -c Release -v quiet -nologo > "$WORK/log" 2>&1 || { echo "FAIL ilc test app build"; sed 's/^/     /' "$WORK/log" | head; exit 1; }
if env XDG_CACHE_HOME="$WORK/cache4" CSHARPC_CC="$WORK/newerclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ilcapp/bin/Release/net11.0/IlcHello.dll" -o:"$WORK/hello4.o" > "$WORK/log" 2>&1; then
  echo "FAIL ilc object emission with newer clang should fail rather than drop runtime"
  fail=$((fail+1))
elif grep -q "cannot embed runtime bitcode into an object file" "$WORK/log" && ! grep -q "Unhandled exception" "$WORK/log"; then
  echo "PASS ilc object emission with newer clang reports clear runtime bitcode diagnostic"
  pass=$((pass+1))
else
  echo "FAIL ilc object emission with newer clang diagnostic"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
fi

# 6. Threaded program links cleanly with GNU ld.bfd across parallel-codegen and parallel-opt partitions (#978).
if [[ "$(uname -s)" == Linux ]] && command -v ld.bfd >/dev/null 2>&1; then
  cat > "$WORK/t978.cs" <<'CS'
using System.Threading;
class P {
    static int n;
    static void Main() {
        var t = new Thread(() => Interlocked.Increment(ref n));
        t.Start();
        t.Join();
        System.Console.WriteLine(n);
    }
}
CS
  if env XDG_CACHE_HOME="$WORK/cache6" CSHARPC_LD=bfd CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/t978.cs" -O2 -o "$WORK/t978_cg" > "$WORK/log" 2>&1 \
     && [[ "$("$WORK/t978_cg")" == "1" ]] \
     && env XDG_CACHE_HOME="$WORK/cache6" CSHARPC_LD=bfd CSHARPC_OPT_UNITS=4 CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/t978.cs" -O2 -o "$WORK/t978_opt" > "$WORK/log" 2>&1 \
     && [[ "$("$WORK/t978_opt")" == "1" ]]; then
    echo "PASS threaded program links with GNU ld.bfd (ParallelCodegen and ParallelOptimize)"
    pass=$((pass+1))
  else
    echo "FAIL threaded program failed to link or run with GNU ld.bfd"
    sed 's/^/     /' "$WORK/log" | head
    fail=$((fail+1))
  fi
fi

# 7. Bare soname (ldconfig) resolves the real libLLVM path and still prefers its sibling clang over PATH (#977).
bare_soname=""
if [[ "$(uname -s)" == Linux ]]; then
  ld_cache="$(ldconfig -p 2>/dev/null || true)"
  for cand in libLLVM-18.so libLLVM.so.18.1 libLLVM-18.so.1; do
    if grep -qE "^[[:space:]]+${cand//./\\.}[[:space:]]" <<< "$ld_cache"; then bare_soname="$cand"; break; fi
  done
fi
if [[ -n "$bare_soname" ]]; then
  if env PATH="$WORK/fakebin:$PATH" XDG_CACHE_HOME="$WORK/cache7_soname" CSHARPC_LIBLLVM="$bare_soname" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -o "$WORK/hello7_soname" > "$WORK/log" 2>&1 \
     && [[ "$("$WORK/hello7_soname")" == "hi" ]]; then
    echo "PASS bare soname ($bare_soname) resolves sibling clang over PATH"
    pass=$((pass+1))
  else
    echo "FAIL bare soname ($bare_soname) did not prefer sibling clang over PATH"
    sed 's/^/     /' "$WORK/log" | head
    fail=$((fail+1))
  fi
fi

# 8. Apple clang automatically falls back from runtime bitcode LTO to objects, and ilc object emission reports Apple clang cleanly (#988).
cat > "$WORK/appleclang" <<SH
#!/bin/sh
if [ "\$1" = "--version" ]; then
  echo "Apple clang version 21.0.0 (clang-2100.0.0.1)"
  exit 0
fi
case " \$* " in *" -emit-llvm "*) echo "should not emit bitcode for Apple clang" >&2; exit 1 ;; esac
exec "$real_clang" "\$@"
SH
chmod +x "$WORK/appleclang"
if env XDG_CACHE_HOME="$WORK/cache8_apple" CSHARPC_CC="$WORK/appleclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -O2 -o "$WORK/hello8" > "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello8")" == "hi" ]]; then
  echo "PASS Apple clang automatically falls back from runtime LTO bitcode to objects"
  pass=$((pass+1))
else
  echo "FAIL Apple clang did not fall back cleanly to runtime objects"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
fi
if env XDG_CACHE_HOME="$WORK/cache8_apple" CSHARPC_CC="$WORK/appleclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ilcapp/bin/Release/net11.0/IlcHello.dll" -o:"$WORK/hello8.o" > "$WORK/log" 2>&1; then
  echo "FAIL ilc object emission with Apple clang should fail rather than drop runtime"
  fail=$((fail+1))
elif grep -q "cannot embed runtime bitcode into an object file when .* is Apple clang" "$WORK/log" && ! grep -q "Unhandled exception" "$WORK/log"; then
  echo "PASS ilc object emission with Apple clang reports clear runtime bitcode diagnostic"
  pass=$((pass+1))
else
  echo "FAIL ilc object emission with Apple clang diagnostic"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
