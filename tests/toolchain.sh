#!/usr/bin/env bash
# Toolchain discovery: the C compiler that builds the runtime must match the libLLVM that reads its bitcode.
#
#   1. With no --cc / CSHARPC_CC, csharpc uses the clang of the LLVM install it loaded libLLVM from, not
#      whatever `clang` is first on PATH (Apple clang, or a clang from a newer LLVM, writes bitcode an
#      older libLLVM can't read).
#   2. When the runtime's bitcode can't be read, the error says why and what to set.
#
# Linux and macOS (Homebrew llvm@20 / apt's llvm-20, or llvm-18); skipped elsewhere or when no such install exists.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
pass=0; fail=0

lib=""
for candidate in /usr/lib/llvm-20/lib/libLLVM.so "$(brew --prefix llvm@20 2>/dev/null)/lib/libLLVM.dylib" \
                 /usr/lib/llvm-18/lib/libLLVM.so "$(brew --prefix llvm@18 2>/dev/null)/lib/libLLVM.dylib"; do
  [[ -f "$candidate" && -x "$(dirname "$candidate")/../bin/clang" ]] && { lib="$candidate"; break; }
done
if [[ -z "$lib" || "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then echo "SKIP toolchain: no LLVM 18/20 install with a clang next to libLLVM"; exit 0; fi
if [[ "$lib" == *20* ]]; then llvm_major=20; else llvm_major=18; fi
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
  echo "clang version ${llvm_major}.1.0 (fake-tag-\${FAKE_VER:-1})"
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

# 4. A clang newer than libLLVM (e.g. NDK clang 21 with libLLVM 20) automatically falls back to runtime objects without --no-runtime-lto (#968).
cat > "$WORK/newerclang" <<SH
#!/bin/sh
if [ "\$1" = "--version" ]; then
  echo "Android (fake) clang version $((llvm_major + 1)).0.1"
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

# 5. ilc object emission with a newer clang (and --no-runtime-lto) combines runtime objects via ld -r (#1177).
if [[ "$(uname -s)" == Darwin ]]; then
  obj_link_flags=(-isysroot "${SDKROOT:-$(xcrun --sdk macosx --show-sdk-path)}" -lm -pthread)
else
  obj_link_flags=(-lm -pthread -ldl)
fi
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
if env XDG_CACHE_HOME="$WORK/cache4" CSHARPC_CC="$WORK/newerclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ilcapp/bin/Release/net11.0/IlcHello.dll" -o:"$WORK/hello4.o" > "$WORK/log" 2>&1 \
   && file "$WORK/hello4.o" | grep -qiE "ELF.*relocatable|Mach-O.*object" \
   && "$real_clang" "$WORK/hello4.o" -o "$WORK/hello4_linked" "${obj_link_flags[@]}" >> "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello4_linked")" == "hi" ]]; then
  echo "PASS ilc object emission with newer clang combines runtime objects via ld -r"
  pass=$((pass+1))
else
  echo "FAIL ilc object emission with newer clang"
  sed 's/^/     /' "$WORK/log" | head -30
  fail=$((fail+1))
fi
if env XDG_CACHE_HOME="$WORK/cache4" CSHARPC_CC="$WORK/newerclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" --ilc --no-runtime-lto "$WORK/ilcapp/bin/Release/net11.0/IlcHello.dll" -o:"$WORK/hello4_nolto.o" > "$WORK/log" 2>&1 \
   && file "$WORK/hello4_nolto.o" | grep -qiE "ELF.*relocatable|Mach-O.*object" \
   && "$real_clang" "$WORK/hello4_nolto.o" -o "$WORK/hello4_nolto_linked" "${obj_link_flags[@]}" >> "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello4_nolto_linked")" == "hi" ]]; then
  echo "PASS ilc object emission with --no-runtime-lto combines runtime objects via ld -r"
  pass=$((pass+1))
else
  echo "FAIL ilc object emission with --no-runtime-lto"
  sed 's/^/     /' "$WORK/log" | head -30
  fail=$((fail+1))
fi
if env XDG_CACHE_HOME="$WORK/cache4_ubsan" CSHARPC_SANITIZE=undefined CSHARPC_CC="$WORK/newerclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ilcapp/bin/Release/net11.0/IlcHello.dll" -o:"$WORK/hello4_ubsan.o" > "$WORK/log" 2>&1 \
   && file "$WORK/hello4_ubsan.o" | grep -qiE "ELF.*relocatable|Mach-O.*object" \
   && grep -qE "native link also requires:.*-fsanitize=undefined" "$WORK/log"; then
  echo "PASS ilc object emission with CSHARPC_SANITIZE=undefined reports -fsanitize=undefined link requirement"
  pass=$((pass+1))
else
  echo "FAIL ilc object emission with CSHARPC_SANITIZE=undefined"
  sed 's/^/     /' "$WORK/log" | head -30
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
  for cand in "libLLVM-${llvm_major}.so" "libLLVM.so.${llvm_major}.1" "libLLVM-${llvm_major}.so.1"; do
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
if env XDG_CACHE_HOME="$WORK/cache8_apple" CSHARPC_CC="$WORK/appleclang" CSHARPC_LIBLLVM="$lib" "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/ilcapp/bin/Release/net11.0/IlcHello.dll" -o:"$WORK/hello8.o" > "$WORK/log" 2>&1 \
   && file "$WORK/hello8.o" | grep -qiE "ELF.*relocatable|Mach-O.*object" \
   && "$real_clang" "$WORK/hello8.o" -o "$WORK/hello8_linked" "${obj_link_flags[@]}" >> "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello8_linked")" == "hi" ]]; then
  echo "PASS ilc object emission with Apple clang combines runtime objects via ld -r"
  pass=$((pass+1))
else
  echo "FAIL ilc object emission with Apple clang"
  sed 's/^/     /' "$WORK/log" | head -30
  fail=$((fail+1))
fi

# 9. Nonexistent --sysroot / CSHARPC_SYSROOT fails with a clear directory-not-found diagnostic (#980).
missing_sysroot="$WORK/does-not-exist-sysroot"
sr_missing_ok=1
for form in "--sysroot $missing_sysroot" "--sysroot=$missing_sysroot" "--sysroot:$missing_sysroot"; do
  # shellcheck disable=SC2086
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" $form -o "$WORK/hello9" > "$WORK/log" 2>&1; then
    echo "FAIL nonexistent $form compiled anyway"
    sr_missing_ok=0
  elif ! grep -q "sysroot directory not found" "$WORK/log" || grep -q "Unhandled exception" "$WORK/log"; then
    echo "FAIL nonexistent $form unhelpful error"
    sed 's/^/     /' "$WORK/log" | head
    sr_missing_ok=0
  fi
done
if env CSHARPC_SYSROOT="$missing_sysroot" "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -o "$WORK/hello9e" > "$WORK/log" 2>&1; then
  echo "FAIL nonexistent CSHARPC_SYSROOT compiled anyway"
  sr_missing_ok=0
elif ! grep -q "sysroot directory not found" "$WORK/log" || grep -q "Unhandled exception" "$WORK/log"; then
  echo "FAIL nonexistent CSHARPC_SYSROOT unhelpful error"
  sed 's/^/     /' "$WORK/log" | head
  sr_missing_ok=0
fi
: > "$WORK/dummy.dll"
if "$DOTNET" "$CSHARPC_DLL" --ilc "$WORK/dummy.dll" --sysroot="$missing_sysroot" -o "$WORK/hello9i" > "$WORK/log" 2>&1; then
  echo "FAIL --ilc nonexistent --sysroot compiled anyway"
  sr_missing_ok=0
elif ! grep -q "sysroot directory not found" "$WORK/log" || grep -q "Unhandled exception" "$WORK/log"; then
  echo "FAIL --ilc nonexistent --sysroot unhelpful error"
  sed 's/^/     /' "$WORK/log" | head
  sr_missing_ok=0
fi
if [[ "$sr_missing_ok" -eq 1 ]]; then
  echo "PASS nonexistent --sysroot / CSHARPC_SYSROOT fails with clear diagnostic"
  pass=$((pass+1))
else
  fail=$((fail+1))
fi

# 10. --sysroot and CSHARPC_SYSROOT forward to both runtime compilation and linking and key the runtime cache (#980).
mkdir -p "$WORK/sysroot-a" "$WORK/sysroot-b"
sysroot_a="$(cd "$WORK/sysroot-a" && pwd -P)"
sysroot_b="$(cd "$WORK/sysroot-b" && pwd -P)"
if [[ "$(uname -s)" == Darwin ]]; then
  real_mac_sdk="$(xcrun --sdk macosx --show-sdk-path)"
  sr_expect_a="-isysroot $sysroot_a"
  sr_expect_b="-isysroot $sysroot_b"
  cat > "$WORK/srclang" <<SH
#!/bin/sh
echo "CALL \$*" >> "\$SYSROOT_LOG"
n=\$#
i=0
while [ \$i -lt \$n ]; do
  i=\$((i+1))
  arg="\$1"; shift
  if [ "\$arg" = "-isysroot" ] && [ \$i -lt \$n ]; then
    i=\$((i+1)); val="\$1"; shift
    if [ "\$val" = "$sysroot_a" ] || [ "\$val" = "$sysroot_b" ]; then
      set -- "\$@" "-isysroot" "$real_mac_sdk"
      continue
    fi
    set -- "\$@" "-isysroot" "\$val"
    continue
  fi
  set -- "\$@" "\$arg"
done
exec "$real_clang" "\$@"
SH
else
  sr_expect_a="--sysroot=$sysroot_a"
  sr_expect_b="--sysroot=$sysroot_b"
  cat > "$WORK/srclang" <<SH
#!/bin/sh
echo "CALL \$*" >> "\$SYSROOT_LOG"
n=\$#
i=0
while [ \$i -lt \$n ]; do
  i=\$((i+1))
  arg="\$1"; shift
  if [ "\$arg" = "--sysroot=$sysroot_a" ] || [ "\$arg" = "--sysroot=$sysroot_b" ]; then
    continue
  fi
  set -- "\$@" "\$arg"
done
exec "$real_clang" "\$@"
SH
fi
chmod +x "$WORK/srclang"
: > "$WORK/sysroot-a.log"
: > "$WORK/sysroot-b.log"
if env XDG_CACHE_HOME="$WORK/cache10" CSHARPC_CC="$WORK/srclang" CSHARPC_LIBLLVM="$lib" SYSROOT_LOG="$WORK/sysroot-a.log" \
     "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --sysroot "$sysroot_a" -O0 -o "$WORK/hello10a" > "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello10a")" == "hi" ]] \
   && grep " -c " "$WORK/sysroot-a.log" | grep -F -- "$sr_expect_a" >/dev/null \
   && grep -v " -c " "$WORK/sysroot-a.log" | grep -F -- "$sr_expect_a" >/dev/null \
   && count_sr1="$(ls "$WORK/cache10/csharpc"/csrt-*.o 2>/dev/null | wc -l)" \
   && env XDG_CACHE_HOME="$WORK/cache10" CSHARPC_CC="$WORK/srclang" CSHARPC_LIBLLVM="$lib" CSHARPC_SYSROOT="$sysroot_b" SYSROOT_LOG="$WORK/sysroot-b.log" \
     "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" -O0 -o "$WORK/hello10b" > "$WORK/log" 2>&1 \
   && [[ "$("$WORK/hello10b")" == "hi" ]] \
   && grep " -c " "$WORK/sysroot-b.log" | grep -F -- "$sr_expect_b" >/dev/null \
   && grep -v " -c " "$WORK/sysroot-b.log" | grep -F -- "$sr_expect_b" >/dev/null \
   && count_sr2="$(ls "$WORK/cache10/csharpc"/csrt-*.o 2>/dev/null | wc -l)" \
   && [[ "$count_sr1" -eq 1 && "$count_sr2" -eq 2 ]]; then
  echo "PASS --sysroot and CSHARPC_SYSROOT forward to compile and link and key runtime cache"
  pass=$((pass+1))
else
  echo "FAIL --sysroot / CSHARPC_SYSROOT forwarding or cache keying (count1=${count_sr1:-?} count2=${count_sr2:-?})"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
fi

# 11. Cross-targeting Linux without --sysroot prints a clear sysroot hint; passing --sysroot suppresses it (#980).
host_arch="$(uname -m)"
if [[ "$host_arch" == aarch64 || "$host_arch" == arm64 ]]; then
  cross_triple="x86_64-unknown-linux-gnu"
else
  cross_triple="aarch64-unknown-linux-gnu"
fi
cat > "$WORK/crossclang" <<SH
#!/bin/sh
if [ "\$1" = "--version" ]; then
  echo "clang version ${llvm_major}.1.0 (fake-cross)"
  exit 0
fi
for arg in "\$@"; do
  if [ "\$arg" = "-c" ]; then
    echo "fatal error: 'bits/libc-header-start.h' file not found" >&2
    exit 1
  fi
done
exec "$real_clang" "\$@"
SH
chmod +x "$WORK/crossclang"
if env XDG_CACHE_HOME="$WORK/cache11" CSHARPC_CC="$WORK/crossclang" CSHARPC_LIBLLVM="$lib" \
     "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target "$cross_triple" -O0 -o "$WORK/hello11a" > "$WORK/log" 2>&1; then
  echo "FAIL cross-target Linux without sysroot compiled anyway"
  fail=$((fail+1))
elif ! grep -q "hint: cross-compiling for Linux target" "$WORK/log" || ! grep -q -- "--sysroot" "$WORK/log" || ! grep -q "CSHARPC_SYSROOT" "$WORK/log"; then
  echo "FAIL cross-target Linux missing --sysroot / CSHARPC_SYSROOT hint"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
elif env XDG_CACHE_HOME="$WORK/cache11" CSHARPC_CC="$WORK/crossclang" CSHARPC_LIBLLVM="$lib" \
     "$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target "$cross_triple" --sysroot "$sysroot_a" -O0 -o "$WORK/hello11b" > "$WORK/log" 2>&1; then
  echo "FAIL cross-target Linux fake clang with --sysroot compiled anyway"
  fail=$((fail+1))
elif grep -q "hint: cross-compiling for Linux target" "$WORK/log"; then
  echo "FAIL cross-target Linux hint should be suppressed when --sysroot is provided"
  sed 's/^/     /' "$WORK/log" | head
  fail=$((fail+1))
else
  echo "PASS Linux cross-target prints --sysroot / CSHARPC_SYSROOT hint only when missing"
  pass=$((pass+1))
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
