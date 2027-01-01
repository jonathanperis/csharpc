#!/usr/bin/env bash
# IL front-end tests (docs/adr/0010-il-frontend.md): programs whose libraries reach csharpc only as
# compiled assemblies. Real .NET is the oracle, as everywhere else.
#
#   tests/projects/il/<App>/<App>.csproj    console app (OutputType Exe) referencing libraries by <Reference>
#   tests/projects/il/<Lib>/<Lib>.csproj    libraries: built with `dotnet build -c Release` first; csharpc
#                                           never sees their sources, only bin/Release/net11.0/<Lib>.dll
#   tests/projects/il/<App>/expect-error    optional: the app must fail to compile with this diagnostic text
#   tests/projects/il/<App>/levels          optional: the levels to compile it at instead of -O0 -O2 (a large app's -O2
#                                           build costs more CI time than it adds: IlKestrelErrorsApp)
#   tests/projects/il/<App>/os              optional: the host OSes (linux, macos, windows) it runs on; skipped elsewhere
#                                           (a Kestrel server needs what csharpc has on Linux only: inotify, epoll)
#   tests/projects/il/<App>/heavy           optional: a compile too big for every CI shard (the Roslyn host, ~6 GB): skipped
#                                           unless CSHARPC_HEAVY_IL=1; its content, if any, lists the levels (default -O0 -O2)
#
# Each app is compiled with `csharpc <App>.csproj` at -O0 and -O2 and must print exactly what
# `dotnet run` prints (and exit with the same code). One app is also compiled from loose files with -r.
#
# Usage: tests/il.sh [name-filter]
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
source "$ROOT/tests/platform.sh"
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
FILTER="${1:-}"
pass=0; fail=0

check() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then echo "PASS $1"; pass=$((pass + 1));
  else echo "FAIL $1"; sed 's/^/     /' "$WORK/diff" | head -20; fail=$((fail + 1)); fi
}

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# A private copy of the tree, so builds never pollute the repository.
cp -r "$ROOT/tests/projects/il" "$WORK/il"
find "$WORK/il" -name bin -o -name obj | xargs rm -rf

JOBS="${CSHARPC_JOBS:-1}"
[[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || { echo "bad CSHARPC_JOBS '$JOBS'" >&2; exit 2; }
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$WORK"' EXIT

# 1. Libraries: everything that is not an executable.
libs=()
for proj in "$WORK"/il/*/*.csproj; do
  grep -q '<OutputType>Exe' "$proj" && continue
  libs+=("$proj")
done
running=0; lib_wait_err=0; lib_missing=0
for ((i = 0; i < ${#libs[@]}; i++)); do
  proj="${libs[i]}"
  if (( JOBS <= 1 )); then
    if ! "$DOTNET" build "$proj" -c Release -v quiet -nologo > "$WORK/lib-$i.log" 2>&1; then
      echo "FAIL $(basename "$proj" .csproj): dotnet build of the library failed"; sed 's/^/     /' "$WORK/lib-$i.log" | grep -E "error" | head; fail=$((fail+1))
    fi
  else
    while (( running >= JOBS )); do
      wrc=0; wait -n 2>/dev/null || wrc=$?
      running=$((running - 1))
      (( wrc != 0 )) && lib_wait_err=1
    done
    (
      if "$DOTNET" build "$proj" -c Release -v quiet -nologo > "$WORK/lib-$i.log" 2>&1; then
        echo 1 > "$WORK/lib-$i.ok"
      else
        echo 1 > "$WORK/lib-$i.fail"
      fi
    ) &
    running=$((running + 1))
  fi
done
while (( running > 0 )); do
  wrc=0; wait -n 2>/dev/null || wrc=$?
  running=$((running - 1))
  (( wrc != 0 )) && lib_wait_err=1
done
if (( JOBS > 1 )); then
  for ((i = 0; i < ${#libs[@]}; i++)); do
    if [[ -f "$WORK/lib-$i.fail" ]]; then
      echo "FAIL $(basename "${libs[i]}" .csproj): dotnet build of the library failed"; sed 's/^/     /' "$WORK/lib-$i.log" | grep -E "error" | head; fail=$((fail+1))
    elif [[ ! -f "$WORK/lib-$i.ok" ]]; then
      echo "FAIL $(basename "${libs[i]}" .csproj): library build worker died before writing result"; fail=$((fail+1)); lib_missing=1
    fi
  done
  if (( lib_wait_err != 0 && lib_missing == 0 )); then
    echo "FAIL library builds: a worker exited abnormally"; fail=$((fail+1))
  fi
fi

# 2. Apps.
apps=()
for proj in "$WORK"/il/*/*.csproj; do
  grep -q '<OutputType>Exe' "$proj" || continue
  app="$(basename "$proj" .csproj)"
  [[ -n "$FILTER" && "$app" != *"$FILTER"* ]] && continue
  apps+=("$proj")
done

run_il_app() { # idx proj
  local idx="$1" proj="$2" app dir levels opt expected_code code w="$WORK/app-$1" p=0 f=0
  app="$(basename "$proj" .csproj)"
  dir="$(dirname "$proj")"
  mkdir -p "$w"
  if [[ -s "$dir/os" ]] && ! grep -qw "$HOST_OS" "$dir/os"; then
    echo "SKIP $app (runs on $(tr '\n' ' ' < "$dir/os")only)"
    printf '0 0\n' > "$WORK/app-$idx.meta"; rm -rf "$w"; return
  fi
  levels="${CSHARPC_IL_LEVELS:--O0 -O2}"
  if [[ -s "$dir/levels" ]]; then
    file_levels="$(cat "$dir/levels")"
    if [[ -n "${CSHARPC_IL_LEVELS:-}" ]]; then
      # Honor explicit single-level overrides like IlKestrelErrorsApp's `-O0`.
      if [[ "$file_levels" == "-O0" || "$file_levels" == "-O2" ]]; then
        levels="$file_levels"
      else
        levels="$CSHARPC_IL_LEVELS"
      fi
    else
      levels="$file_levels"
    fi
  fi
  if [[ -f "$dir/heavy" ]]; then
    if [[ -z "${CSHARPC_HEAVY_IL:-}" ]]; then
      echo "SKIP $app (heavy: CSHARPC_HEAVY_IL=1 runs it; .github/workflows/bootstrap.yml)"
      printf '0 0\n' > "$WORK/app-$idx.meta"; rm -rf "$w"; return
    fi
    [[ -s "$dir/heavy" ]] && levels="$(cat "$dir/heavy")"
    levels="${CSHARPC_HEAVY_LEVELS:-$levels}"
  fi

  if [[ -f "$dir/expect-error" ]]; then
    if "$DOTNET" "$CSHARPC_DLL" "$proj" -o "$w/out/" > "$w/log" 2>&1; then
      echo "FAIL $app: compiled, but a diagnostic was expected"; f=$((f+1))
    elif grep -qF -f "$dir/expect-error" "$w/log"; then
      echo "PASS $app: expected diagnostic"; p=$((p+1))
    else
      echo "FAIL $app: wrong diagnostic"; sed 's/^/     /' "$w/log" | head; echo "     expected: $(cat "$dir/expect-error")"; f=$((f+1))
    fi
    printf '%d %d\n' "$p" "$f" > "$WORK/app-$idx.meta"; rm -rf "$w"; return
  fi

  (cd "$dir" && "$DOTNET" run -v quiet 2>/dev/null) > "$w/expected"; expected_code=$?
  rm -rf "$dir/bin" "$dir/obj" # csharpc must not see the managed build
  for opt in $levels; do
    if "$DOTNET" "$CSHARPC_DLL" "$proj" "$opt" -o "$w/out$opt/" > "$w/log" 2>&1; then
      # Run where `dotnet run` runs (apps may read their sibling libraries by relative path).
      (cd "$dir" && "$w/out$opt/$app") > "$w/actual" 2>&1; code=$?
      if diff -u "$w/expected" "$w/actual" > "$w/diff"; then echo "PASS $app $opt"; p=$((p+1))
      else echo "FAIL $app $opt"; sed 's/^/     /' "$w/diff" | head -20; f=$((f+1)); fi
      [[ $code == "$expected_code" ]] || { echo "FAIL $app $opt: exit code $code, .NET exits $expected_code"; f=$((f+1)); }
    else
      echo "FAIL $app $opt: csharpc <project>"; sed 's/^/     /' "$w/log" | head -20; f=$((f+1))
    fi
  done
  printf '%d %d\n' "$p" "$f" > "$WORK/app-$idx.meta"
  rm -rf "$w"
}

# Start IlKestrelErrorsApp (the slowest IL app) early when parallel so it overlaps with the others.
app_order=()
for ((i = 0; i < ${#apps[@]}; i++)); do [[ "$(basename "${apps[i]}" .csproj)" == "IlKestrelErrorsApp" ]] && app_order+=("$i"); done
for ((i = 0; i < ${#apps[@]}; i++)); do [[ "$(basename "${apps[i]}" .csproj)" != "IlKestrelErrorsApp" ]] && app_order+=("$i"); done
running=0; next=0; n_apps=${#apps[@]}; app_wait_err=0; app_synth_missing=0
flush_apps() {
  local p f
  while (( next < n_apps )) && [[ -f "$WORK/app-$next.done" ]]; do
    cat "$WORK/app-$next.out"
    if read -r p f < "$WORK/app-$next.meta" && [[ "$p" =~ ^[0-9]+$ && "$f" =~ ^[0-9]+$ ]]; then
      pass=$((pass + p)); fail=$((fail + f))
    else
      echo "FAIL $(basename "${apps[next]}" .csproj): missing or malformed worker metadata"
      fail=$((fail + 1))
    fi
    next=$((next + 1))
  done
}
reap_apps() {
  if (( running > 0 )); then
    local wrc=0
    wait -n 2>/dev/null || wrc=$?
    running=$((running - 1))
    (( wrc != 0 )) && app_wait_err=1
  fi
  flush_apps
}
for idx in "${app_order[@]}"; do
  if (( JOBS <= 1 )); then
    run_il_app "$idx" "${apps[idx]}" > "$WORK/app-$idx.out"
    : > "$WORK/app-$idx.done"
    flush_apps
  else
    while (( running >= JOBS )); do reap_apps; done
    (
      run_il_app "$idx" "${apps[idx]}" > "$WORK/app-$idx.out"
      : > "$WORK/app-$idx.done"
    ) &
    running=$((running + 1))
    flush_apps
  fi
done
while (( running > 0 )); do reap_apps; done
for ((j = next; j < n_apps; j++)); do
  if [[ ! -f "$WORK/app-$j.done" ]]; then
    echo "FAIL $(basename "${apps[j]}" .csproj): worker died before writing result" > "$WORK/app-$j.out"
    printf '0 1\n' > "$WORK/app-$j.meta"
    : > "$WORK/app-$j.done"
    app_synth_missing=1
  fi
done
flush_apps
if (( app_wait_err != 0 && app_synth_missing == 0 )); then
  echo "FAIL il apps: a worker exited abnormally"
  fail=$((fail + 1))
fi

# 3. Loose files + -r (the command-line form of an assembly reference).
if [[ -z "$FILTER" || "IlApp" == *"$FILTER"* ]]; then
  lib="$WORK/il/IlShapes/bin/Release/net11.0/IlShapes.dll"
  (cd "$WORK/il/IlApp" && "$DOTNET" run -v quiet 2>/dev/null) > "$WORK/expected"
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/il/IlApp/Program.cs" -r "$lib" -o "$WORK/loose" > "$WORK/log" 2>&1; then
    run_expect_zero_raw "$WORK/actual" "$WORK/loose" || true; check "IlApp: csharpc Program.cs -r IlShapes.dll" "$WORK/expected" "$WORK/actual"
  else echo "FAIL IlApp: csharpc -r"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# 3b. The program as IL (ADR 0010, "The program as IL"): csharpc compiles the app's own assembly as csc built
#     it, with the libraries `dotnet build` copied next to it (IlShapes.dll) found there.
if [[ -z "$FILTER" || "IlApp" == *"$FILTER"* ]]; then
  if "$DOTNET" build "$WORK/il/IlApp/IlApp.csproj" -c Release -o "$WORK/ilmain" -v quiet -nologo > "$WORK/log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" "$WORK/ilmain/IlApp.dll" -O0 -o "$WORK/ilmain-exe/" > "$WORK/log" 2>&1; then
    (cd "$WORK/il/IlApp" && "$DOTNET" run -v quiet 2>/dev/null) > "$WORK/expected"
    run_expect_zero_raw "$WORK/actual" "$WORK/ilmain-exe/IlApp" || true; check "IlApp: csharpc IlApp.dll (the program as IL)" "$WORK/expected" "$WORK/actual"
  else echo "FAIL IlApp: csharpc IlApp.dll"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# 3b2. A self-contained build as IL: the framework's implementation assemblies sit next to the app and are
#      not references (deps.json's runtime pack); csharpc binds and compiles its own framework instead.
if [[ -z "$FILTER" || "IlSelfContainedApp" == *"$FILTER"* ]]; then
  case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) rid=osx-arm64 ;; Darwin-*) rid=osx-x64 ;; MINGW*|MSYS*|CYGWIN*) rid=$WINDOWS_RID ;;
    Linux-aarch64|Linux-arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;;
  esac
  sc="$WORK/il-selfcontained/IlSelfContainedApp"
  mkdir -p "$WORK/il-selfcontained" && cp -r "$ROOT/tests/projects/il-selfcontained/IlSelfContainedApp" "$sc"
  (cd "$sc" && "$DOTNET" run -v quiet -p:IlRid="$rid" 2>/dev/null) > "$WORK/expected"
  rm -rf "$sc/bin" "$sc/obj"
  if "$DOTNET" build "$sc/IlSelfContainedApp.csproj" -c Release -p:IlRid="$rid" -o "$WORK/scmain" -v quiet -nologo > "$WORK/log" 2>&1 \
     && [[ -f "$WORK/scmain/System.Private.CoreLib.dll" ]] \
     && "$DOTNET" "$CSHARPC_DLL" "$WORK/scmain/IlSelfContainedApp.dll" -O0 -o "$WORK/scmain-exe/" > "$WORK/log" 2>&1; then
    run_expect_zero_raw "$WORK/actual" "$WORK/scmain-exe/IlSelfContainedApp" || true; check "IlSelfContainedApp: csharpc IlSelfContainedApp.dll (a self-contained build)" "$WORK/expected" "$WORK/actual"
  else echo "FAIL IlSelfContainedApp: csharpc IlSelfContainedApp.dll"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# 3c. A web app as IL: its runtimeconfig.json lists Microsoft.AspNetCore.App, which csharpc references as the
#     host would load it (no --framework).
if [[ -z "$FILTER" || "IlAspNetCoreApp" == *"$FILTER"* ]]; then
  (cd "$WORK/il/IlAspNetCoreApp" && "$DOTNET" run -v quiet 2>/dev/null) > "$WORK/expected"
  if "$DOTNET" build "$WORK/il/IlAspNetCoreApp/IlAspNetCoreApp.csproj" -c Release -o "$WORK/webmain" -v quiet -nologo > "$WORK/log" 2>&1 \
     && grep -q '"Microsoft.AspNetCore.App"' "$WORK/webmain/IlAspNetCoreApp.runtimeconfig.json" \
     && "$DOTNET" "$CSHARPC_DLL" "$WORK/webmain/IlAspNetCoreApp.dll" -O0 -o "$WORK/webmain-exe/" > "$WORK/log" 2>&1; then
    (cd "$WORK/il/IlAspNetCoreApp" && run_expect_zero_raw "$WORK/actual" "$WORK/webmain-exe/IlAspNetCoreApp") || true
    check "IlAspNetCoreApp: csharpc IlAspNetCoreApp.dll (frameworks from runtimeconfig.json)" "$WORK/expected" "$WORK/actual"
  else echo "FAIL IlAspNetCoreApp: csharpc IlAspNetCoreApp.dll"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# 3d. RID-specific package assets: RidPkg (built here into a local feed) ships a portable lib/ assembly, a different
#     assembly under runtimes/<rid>/lib and a native library under runtimes/<rid>/native. The host picks the
#     runtime-specific ones; csharpc must too, from the project (NuGet restore for the target's RID) and from the
#     program as IL (deps.json runtimeTargets), and put the native library next to the executable.
if [[ -z "$FILTER" || "RidApp" == *"$FILTER"* ]]; then
  case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) rid=osx-arm64; native_name=libridnative.dylib; native_flags="-dynamiclib" ;;
    Darwin-*) rid=osx-x64; native_name=libridnative.dylib; native_flags="-dynamiclib" ;;
    MINGW*|MSYS*|CYGWIN*) rid=$WINDOWS_RID; native_name=ridnative.dll; native_flags="-shared" ;;
    Linux-aarch64|Linux-arm64) rid=linux-arm64; native_name=libridnative.so; native_flags="-shared -fPIC" ;;
    *) rid=linux-x64; native_name=libridnative.so; native_flags="-shared -fPIC" ;;
  esac
  rd="$WORK/il-rid"; mkdir -p "$rd" && cp -r "$ROOT/tests/projects/il-rid/." "$rd/"
  feed="$rd/feed"
  # (the package is built once; every step below is plain dotnet and clang)
  if "$DOTNET" build "$rd/RidPkgPortable/RidPkg.csproj" -c Release -o "$rd/out-portable" -v quiet -nologo > "$WORK/log" 2>&1 \
     && "$DOTNET" build "$rd/RidPkgSpecific/RidPkg.csproj" -c Release -o "$rd/out-specific" -v quiet -nologo >> "$WORK/log" 2>&1 \
     && clang $native_flags -o "$rd/$native_name" "$rd/native/ridnative.c" >> "$WORK/log" 2>&1 \
     && "$DOTNET" pack "$rd/RidPackage/RidPkg.Pack.csproj" -c Release -o "$feed" -v quiet -nologo -p:PortableDll="$rd/out-portable/RidPkg.dll" \
          -p:SpecificDll="$rd/out-specific/RidPkg.dll" -p:PackRid="$rid" -p:NativeLibrary="$rd/$native_name" >> "$WORK/log" 2>&1; then
    feed_path="$(cd "$feed" && (pwd -W 2>/dev/null || pwd))"
    pkg_dir="$rd/packages"; mkdir -p "$pkg_dir"
    pkg_path="$(cd "$pkg_dir" && (pwd -W 2>/dev/null || pwd))"
    printf '<configuration><config><add key="globalPackagesFolder" value="%s"/></config><packageSources><clear/><add key="local" value="%s"/></packageSources></configuration>\n' "$pkg_path" "$feed_path" > "$rd/RidApp/nuget.config"
    if ! (cd "$rd/RidApp" && "$DOTNET" run -v quiet > "$WORK/expected" 2> "$WORK/log"); then
      echo "FAIL RidApp: dotnet run failed"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail+1))
    else
      rm -rf "$rd/RidApp/bin" "$rd/RidApp/obj"
      for opt in -O0 -O2; do
        if "$DOTNET" "$CSHARPC_DLL" "$rd/RidApp/RidApp.csproj" "$opt" -o "$WORK/rid$opt/RidApp" > "$WORK/log" 2>&1; then
          run_expect_zero_raw "$WORK/actual" "$WORK/rid$opt/RidApp" || true; check "RidApp $opt: runtimes/<rid> assets from the project" "$WORK/expected" "$WORK/actual"
        else echo "FAIL RidApp $opt: csharpc RidApp.csproj"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail+1)); fi
      done
      rm -rf "$rd/RidApp/bin" "$rd/RidApp/obj"
      if "$DOTNET" build "$rd/RidApp/RidApp.csproj" -c Release -o "$WORK/ridmain" -v quiet -nologo > "$WORK/log" 2>&1 \
         && "$DOTNET" "$CSHARPC_DLL" "$WORK/ridmain/RidApp.dll" -O0 -o "$WORK/ridmain-exe/RidApp" > "$WORK/log" 2>&1; then
        run_expect_zero_raw "$WORK/actual" "$WORK/ridmain-exe/RidApp" || true; check "RidApp: runtimes/<rid> assets of the program as IL (deps.json)" "$WORK/expected" "$WORK/actual"
      else echo "FAIL RidApp: csharpc RidApp.dll"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail+1)); fi
    fi
  else echo "FAIL RidApp: building the RidPkg test package"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail+1)); fi
fi

# 4. --framework-il (docs/adr/0013-framework-il.md): framework assemblies the program uses are compiled
#    from the shared framework's IL by default (IlMetadataApp, IlExtensionsApp above); the option turns
#    that off or forces assemblies in, and refuses what csharpc can't take as IL, all with diagnostics.
if [[ -z "$FILTER" || "framework-il" == *"$FILTER"* ]]; then
  expect_failure() { # name expected-text csharpc-args...
    local name="$1" text="$2"; shift 2
    local rc=0
    "$DOTNET" "$CSHARPC_DLL" "$@" -O0 -o "$WORK/fwil" > "$WORK/log" 2>&1 || rc=$?
    if [[ $rc -eq 0 ]]; then
      echo "FAIL $name: compiled, but a diagnostic was expected"; fail=$((fail+1))
    elif [[ $rc -ne 1 ]]; then
      echo "FAIL $name: expected exit 1, got $rc"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1))
    elif grep -qF -- "$text" "$WORK/log"; then echo "PASS $name"; pass=$((pass+1))
    else echo "FAIL $name: wrong diagnostic"; sed 's/^/     /' "$WORK/log" | head; echo "     expected: $text"; fail=$((fail+1)); fi
  }
  metadata="$WORK/il/IlMetadataApp/Program.cs"
  expect_failure "--framework-il none" "'System.Reflection.PortableExecutable.PEReader" "$metadata" --framework-il none
  # (System.Runtime.Numerics, BigInteger and Complex, comes from the framework's IL since #423; System.Private.Uri since #442)
  if "$DOTNET" "$CSHARPC_DLL" "$metadata" --framework-il System.Runtime.Numerics -O0 -o "$WORK/fwil" > "$WORK/log" 2>&1; then echo "PASS --framework-il System.Runtime.Numerics (from IL)"; pass=$((pass+1))
  else echo "FAIL --framework-il System.Runtime.Numerics: no longer compiles from IL"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  # (native shims on Unix, its csharpc intrinsics on Windows, where it calls kernel32 directly)
  expect_failure "--framework-il System.Console" "--framework-il: 'System.Console' can't be compiled from IL" "$metadata" --framework-il System.Console
  expect_failure "--framework-il NoSuchAssembly" "--framework-il: 'NoSuchAssembly' is not an assembly of the shared framework" "$metadata" --framework-il NoSuchAssembly
  # --il-first (docs/adr/0023-framework-il-first.md): the opt-in drop of an assembly's shadows; the runtime's own code and facades stay hand-implemented.
  expect_failure "--il-first NoSuchAssembly" "--il-first: 'NoSuchAssembly' is not an assembly of the shared framework" "$metadata" --il-first NoSuchAssembly
  expect_failure "--il-first System.Private.CoreLib" "--il-first: System.Private.CoreLib is the runtime's own code" "$metadata" --il-first System.Private.CoreLib
  expect_failure "--il-first System.Runtime" "--il-first: 'System.Runtime' is a facade of the runtime's CoreLib" "$metadata" --il-first System.Runtime
fi

# 5. NativeAOT ilc CLI compatibility & PublishAot targets (Milestone M8).
if [[ -z "$FILTER" ]]; then
  echo
  echo "--- ilc-compat.sh ---"
  if CSHARPC_NO_BUILD=1 "$ROOT/tests/ilc-compat.sh"; then pass=$((pass+1)); else fail=$((fail+1)); fi
  if [[ "${CSHARPC_SKIP_PUBLISH_AOT:-0}" != 1 ]]; then
    echo
    echo "--- publish-aot.sh ---"
    if CSHARPC_NO_BUILD=1 "$ROOT/tests/publish-aot.sh"; then pass=$((pass+1)); else fail=$((fail+1)); fi
  fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
