#!/usr/bin/env bash
# Drop-in tests: real .NET projects built four ways, each compared against `dotnet run` output.
#
#   1. csharpc tests/projects/HelloProject/HelloProject.csproj            (CLI, project input)
#   2. dotnet build -p:UseCsharpc=true  (targets imported directly) (MSBuild integration)
#   3. dotnet run   -p:UseCsharpc=true                              (`dotnet run` runs native code)
#   4. dotnet publish -p:PublishCsharpc=true via the Csharpc.Sdk NuGet package from a local feed
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
# Resolved path: on macOS mktemp's /var/folders/... is a symlinked path, and MSBuild's incremental clean
# deletes outputs it recorded under the other spelling (/private/var/...) of the same directory.
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$WORK"' EXIT
source "$ROOT/tests/platform.sh"
pass=0; fail=0

check() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then echo "PASS $1"; pass=$((pass + 1));
  else echo "FAIL $1"; sed 's/^/     /' "$WORK/diff" | head -20; fail=$((fail + 1)); fi
}

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.Sdk.targets"

for app in HelloProject; do
  src="$ROOT/tests/projects/$app"
  # Fresh copies of the sample tree so builds never pollute the repository.
  rm -rf "$WORK/samples"; cp -r "$ROOT/tests/projects" "$WORK/samples"; find "$WORK/samples" -name bin -o -name obj | xargs rm -rf
  proj="$WORK/samples/$app/$app.csproj"

  (cd "$WORK/samples/$app" && "$DOTNET" run -v quiet 2>/dev/null) > "$WORK/expected" || { echo "FAIL $app: dotnet run failed"; fail=$((fail+1)); continue; }

  # 1. CLI
  if "$DOTNET" "$CSHARPC_DLL" "$proj" -o "$WORK/cli/" > "$WORK/log" 2>&1; then
    "$WORK/cli/$app$EXE_SUFFIX" > "$WORK/actual" 2>&1; check "$app: csharpc <project>" "$WORK/expected" "$WORK/actual"
  else echo "FAIL $app: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

  # 2. dotnet build -p:UseCsharpc=true
  common=(-p:UseCsharpc=true "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL")
  if "$DOTNET" build "$proj" -c Release "${common[@]}" > "$WORK/log" 2>&1; then
    exe="$WORK/samples/$app/bin/Release/net11.0/$app$EXE_SUFFIX"
    if file "$exe" | grep -qE "ELF|Mach-O|PE32\+" && ! grep -aq "You must install or update .NET" "$exe"; then
      "$exe" > "$WORK/actual" 2>&1; check "$app: dotnet build -p:UseCsharpc=true" "$WORK/expected" "$WORK/actual"
    else echo "FAIL $app: build output is not the native image"; fail=$((fail+1)); fi
  else echo "FAIL $app: dotnet build"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi

  # 3. dotnet run -p:UseCsharpc=true
  (cd "$WORK/samples/$app" && "$DOTNET" run -c Release "${common[@]}" -v quiet 2>/dev/null) > "$WORK/actual"
  check "$app: dotnet run -p:UseCsharpc=true" "$WORK/expected" "$WORK/actual"

  # 4. NuGet package from a local feed + dotnet publish -p:PublishCsharpc=true
  "$DOTNET" pack "$ROOT/src/Csharpc.Sdk" -o "$WORK/feed" -v quiet > "$WORK/log" 2>&1 || { echo "FAIL pack"; tail "$WORK/log"; fail=$((fail+1)); continue; }
  feed="$WORK/feed"; [[ $HOST_OS == windows ]] && feed="$(cygpath -w "$feed")"  # NuGet reads it, not bash
  cat > "$WORK/samples/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="csharpc-local" value="$feed" />
  </packageSources>
</configuration>
EOF
  version="$(ls "$WORK/feed" | sed -n 's/^Csharpc\.Sdk\.\(.*\)\.nupkg$/\1/p')"
  (cd "$WORK/samples/$app" && "$DOTNET" add package Csharpc.Sdk --version "$version" > /dev/null 2>&1)
  if (cd "$WORK/samples/$app" && "$DOTNET" publish -c Release -p:PublishCsharpc=true -o "$WORK/publish" > "$WORK/log" 2>&1); then
    "$WORK/publish/$app$EXE_SUFFIX" > "$WORK/actual" 2>&1; check "$app: dotnet publish -p:PublishCsharpc=true (NuGet)" "$WORK/expected" "$WORK/actual"
    leftovers="$(ls "$WORK/publish" | grep -E '\.dll$' || true)"
    [[ -z "$leftovers" ]] && { echo "PASS $app: publish output is a single native executable"; pass=$((pass+1)); } \
                          || { echo "FAIL $app: managed files left in publish dir: $leftovers"; grep -i -E "csharpc|delet" "$WORK/log" | head -20 | sed "s/^/     /"; fail=$((fail+1)); }
  else echo "FAIL $app: dotnet publish"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi
done

# Project-level semantics (tests/projects/cli/<Name>/<Name>.csproj; other projects there are only
# referenced): `csharpc <project>` against `dotnet run`, both in their default (Debug) configuration.
JOBS="${CSHARPC_JOBS:-1}"
[[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || { echo "bad CSHARPC_JOBS '$JOBS'" >&2; exit 2; }
cli_apps=()
for proj_src in "$ROOT"/tests/projects/cli/*/*.csproj; do
  app="$(basename "$proj_src" .csproj)"
  [[ "$(basename "$(dirname "$proj_src")")" == "$app" ]] && grep -q '<OutputType>Exe' "$proj_src" || continue
  cli_apps+=("$app")
done
run_cli_app() { # idx app
  local idx="$1" app="$2" w="$WORK/cli-job-$1" proj p=0 f=0
  mkdir -p "$w"
  cp -r "$ROOT/tests/projects/cli" "$w/cli-samples"
  find "$w/cli-samples" -name bin -o -name obj | xargs rm -rf
  proj="$w/cli-samples/$app/$app.csproj"
  if ! (cd "$w/cli-samples/$app" && "$DOTNET" run -v quiet 2>/dev/null) > "$w/expected"; then
    echo "FAIL $app: dotnet run failed"
    printf '0 1\n' > "$WORK/cli-job-$idx.meta"
    rm -rf "$w"
    return
  fi
  find "$w/cli-samples" -name bin -o -name obj | xargs rm -rf
  if "$DOTNET" "$CSHARPC_DLL" "$proj" -o "$w/cli/" > "$w/log" 2>&1; then
    "$w/cli/$app$EXE_SUFFIX" > "$w/actual" 2>&1
    if diff -u "$w/expected" "$w/actual" > "$w/diff"; then echo "PASS $app: csharpc <project>"; p=1
    else echo "FAIL $app: csharpc <project>"; sed 's/^/     /' "$w/diff" | head -20; f=1; fi
  else echo "FAIL $app: csharpc <project>"; sed 's/^/     /' "$w/log" | head; f=1; fi
  printf '%d %d\n' "$p" "$f" > "$WORK/cli-job-$idx.meta"
  rm -rf "$w"
}
# Launch the slowest project (GeneratorsPerProjectApp) early when parallel so it overlaps with the others.
cli_order=()
for ((i = 0; i < ${#cli_apps[@]}; i++)); do [[ "${cli_apps[i]}" == "GeneratorsPerProjectApp" ]] && cli_order+=("$i"); done
for ((i = 0; i < ${#cli_apps[@]}; i++)); do [[ "${cli_apps[i]}" != "GeneratorsPerProjectApp" ]] && cli_order+=("$i"); done
running=0; next=0; n_cli=${#cli_apps[@]}
flush_cli() {
  local p f
  while (( next < n_cli )) && [[ -f "$WORK/cli-job-$next.done" ]]; do
    cat "$WORK/cli-job-$next.out"
    read -r p f < "$WORK/cli-job-$next.meta"
    pass=$((pass + p)); fail=$((fail + f))
    next=$((next + 1))
  done
}
for idx in "${cli_order[@]}"; do
  if (( JOBS <= 1 )); then
    run_cli_app "$idx" "${cli_apps[idx]}" > "$WORK/cli-job-$idx.out"
    : > "$WORK/cli-job-$idx.done"
    flush_cli
  else
    while (( running >= JOBS )); do wait -n 2>/dev/null; running=$((running - 1)); flush_cli; done
    (
      run_cli_app "$idx" "${cli_apps[idx]}" > "$WORK/cli-job-$idx.out"
      : > "$WORK/cli-job-$idx.done"
    ) &
    running=$((running + 1))
    flush_cli
  fi
done
while (( running > 0 )); do wait -n 2>/dev/null; running=$((running - 1)); flush_cli; done
flush_cli

# Projects csharpc must refuse with a diagnostic and exit code 1 (tests/projects/cli-errors/<Name>/expect-error
# holds the text; App/App.csproj is compiled): a failing referenced project is a diagnostic, never a crash.
for dir in "$ROOT"/tests/projects/cli-errors/*/; do
  name="$(basename "$dir")"
  [[ -f "$dir/expect-error" ]] || continue
  rm -rf "$WORK/cli-errors"; cp -r "$ROOT/tests/projects/cli-errors" "$WORK/cli-errors"
  "$DOTNET" "$CSHARPC_DLL" "$WORK/cli-errors/$name/App/App.csproj" -o "$WORK/cli-errors-out/" > "$WORK/log" 2>&1; code=$?
  if [[ $code != 1 ]]; then echo "FAIL $name: exit code $code, expected 1"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1))
  elif grep -q "Unhandled exception" "$WORK/log"; then echo "FAIL $name: unhandled exception"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1))
  elif grep -qF -f "$dir/expect-error" "$WORK/log"; then echo "PASS $name: diagnostic, exit code 1"; pass=$((pass+1))
  else echo "FAIL $name: wrong diagnostic"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
done

# A target whose Environment.NewLine differs from the build host's (Windows from Linux or macOS, or the other way): the framework IL the
# program uses is the host's, newline included, so csharpc refuses with a diagnostic instead of printing the host's newline (#430).
cross_target=x86_64-pc-windows-gnu; [[ $HOST_OS == windows ]] && cross_target=x86_64-unknown-linux-gnu
echo 'System.Console.WriteLine("hi");' > "$WORK/cross.cs"
"$DOTNET" "$CSHARPC_DLL" "$WORK/cross.cs" --target "$cross_target" -o "$WORK/cross-out" > "$WORK/log" 2>&1; code=$?
if [[ $code != 1 ]]; then echo "FAIL cross-target newline: exit code $code, expected 1"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1))
elif grep -q "Unhandled exception" "$WORK/log"; then echo "FAIL cross-target newline: unhandled exception"; fail=$((fail+1))
elif grep -q "Environment.NewLine" "$WORK/log"; then echo "PASS cross-target newline: diagnostic for $cross_target, exit code 1"; pass=$((pass+1))
else echo "FAIL cross-target newline: wrong diagnostic"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# --generateunmanagedentrypoints and --exportsfile with nothing to export (NativeAOT's targets pass System.Private.CoreLib,HIDDEN and an
# ExportsFile for every PublishAot project, #294): an ordinary program on every target; the exports file is written, as ILC writes it.
echo 'System.Console.WriteLine("no exports");' > "$WORK/noexports.cs"
if "$DOTNET" "$CSHARPC_DLL" "$WORK/noexports.cs" --generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN --generateunmanagedentrypoints:noexports \
     --exportsfile:"$WORK/noexports.exports" -o "$WORK/noexports$EXE_SUFFIX" > "$WORK/log" 2>&1 && [[ -f "$WORK/noexports.exports" ]]; then
  printf 'no exports\n' > "$WORK/noexports.expected"
  "$WORK/noexports$EXE_SUFFIX" 2>&1 | tr -d '\r' > "$WORK/actual"; check "--generateunmanagedentrypoints without exports: an ordinary program" "$WORK/noexports.expected" "$WORK/actual"
else echo "FAIL --generateunmanagedentrypoints without exports"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# An export in a program whose main fails to compile: the error is reported, exit code 1. Every export calls the runtime init that
# main's emission creates, and calling the missing one crashed LLVM (SIGSEGV) before any diagnostic was printed. Here main fails while
# it registers the variance descriptor of IEnumerable<Bad>: Bad overrides Exception.StackTrace, which csharpc doesn't support yet,
# so Bad's layout fails.
cat > "$WORK/exportfail.cs" <<'CS'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

class Bad : Exception { public override string StackTrace => ""; }

static class Program
{
    [UnmanagedCallersOnly(EntryPoint = "exportfail_answer")]
    static int Answer() => 42;

    static void Main() => Console.WriteLine(new List<string>() is IEnumerable<Bad>);
}
CS
"$DOTNET" "$CSHARPC_DLL" "$WORK/exportfail.cs" --generateunmanagedentrypoints:exportfail -o "$WORK/exportfail$EXE_SUFFIX" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "error CSLLVM0001: not supported by csharpc yet: overriding library member 'System.Exception.StackTrace.get'" "$WORK/log"; then
  echo "PASS export with a failing main: the diagnostic, exit code 1"; pass=$((pass+1))
else echo "FAIL export with a failing main: exit code $code, expected 1 with the diagnostic"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# CSRT_TRACE_THROWS=1 (docs/13-debugging.md, #295): every throw is printed to stderr with its ToString() and return addresses,
# including one the program catches; stdout and the exit code don't change.
cat > "$WORK/throws.cs" <<'CS'
try { throw new System.InvalidOperationException("traced boom"); }
catch (System.InvalidOperationException e) { System.Console.WriteLine("caught " + e.Message); }
CS
if "$DOTNET" "$CSHARPC_DLL" "$WORK/throws.cs" -o "$WORK/throws$EXE_SUFFIX" > "$WORK/log" 2>&1; then
  "$WORK/throws$EXE_SUFFIX" > "$WORK/throws.plain" 2> "$WORK/throws.plain.err"; plain_code=$?
  CSRT_TRACE_THROWS=1 "$WORK/throws$EXE_SUFFIX" > "$WORK/throws.traced" 2> "$WORK/throws.err"; traced_code=$?
  if [[ $plain_code != 0 || $traced_code != 0 ]] || ! cmp -s "$WORK/throws.plain" "$WORK/throws.traced" || [[ -s "$WORK/throws.plain.err" ]]; then
    echo "FAIL CSRT_TRACE_THROWS: changed stdout, stderr or the exit code"; fail=$((fail+1))
  elif grep -qF "csrt: throw System.InvalidOperationException: traced boom" "$WORK/throws.err" && grep -q "^    at 0x" "$WORK/throws.err"; then
    echo "PASS CSRT_TRACE_THROWS: the caught throw is printed with its return addresses"; pass=$((pass+1))
  else echo "FAIL CSRT_TRACE_THROWS: no trace"; sed 's/^/     /' "$WORK/throws.err" | head; fail=$((fail+1)); fi
else echo "FAIL CSRT_TRACE_THROWS: compile"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# --allow-unsupported (docs/13-debugging.md, #295): tests/projects/allow-unsupported/App has one method csharpc can't compile.
# Without the flag the build fails with the diagnostic; with it (the driver flag, the CsharpcAllowUnsupported MSBuild property, and
# the program as IL) it links, the diagnostic is a warning with the same code and text plus a summary, and at run time the method
# throws NotSupportedException carrying exactly that text, which the program catches and prints while the rest of it runs normally.
au_check() { # name log exe: the warning, the summary, and the run (before/caught/after) with the warning's text
  local text
  # (MSBuild appends the project to each warning it relays: " [.../App.csproj]")
  text="$(tr -d '\r' < "$2" | sed -n 's/^.*warning CSLLVM0001: \(not supported by csharpc yet: .*\)$/\1/p' | sed 's/ \[[^]]*\.csproj\]$//' | head -1)"
  if [[ -z "$text" ]]; then echo "FAIL $1: no CSLLVM0001 warning"; sed 's/^/     /' "$2" | head; fail=$((fail+1)); return; fi
  if ! grep -q "construct(s) not supported by csharpc yet were compiled as stubs (--allow-unsupported): the program may throw NotSupportedException at run time" "$2"; then
    echo "FAIL $1: no summary line"; sed 's/^/     /' "$2" | head; fail=$((fail+1)); return; fi
  printf 'before: 55\ncaught: %s\nafter: 210\n' "$text" > "$WORK/au.expected"
  # (Console.WriteLine writes Environment.NewLine, "\r\n" on Windows)
  "$3" > "$WORK/au.raw" 2>&1; local code=$?
  tr -d '\r' < "$WORK/au.raw" > "$WORK/au.actual"
  if [[ $code != 0 ]]; then echo "FAIL $1: exit code $code"; sed 's/^/     /' "$WORK/au.actual" | head; fail=$((fail+1)); return; fi
  check "$1" "$WORK/au.expected" "$WORK/au.actual"
}
rm -rf "$WORK/au"; cp -r "$ROOT/tests/projects/allow-unsupported" "$WORK/au"; find "$WORK/au" -name bin -o -name obj | xargs rm -rf
au_proj="$WORK/au/App/App.csproj"
"$DOTNET" "$CSHARPC_DLL" "$au_proj" -o "$WORK/au-off/" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "error CSLLVM0001: not supported by csharpc yet: RuntimeHelpers.RunClassConstructor" "$WORK/log" && ! grep -q "allow-unsupported" "$WORK/log"; then
  echo "PASS allow-unsupported: without the flag the construct is an error"; pass=$((pass+1))
else echo "FAIL allow-unsupported: without the flag (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
if "$DOTNET" "$CSHARPC_DLL" "$au_proj" --allow-unsupported -o "$WORK/au-on/" > "$WORK/log" 2>&1; then
  au_check "allow-unsupported: --allow-unsupported" "$WORK/log" "$WORK/au-on/App$EXE_SUFFIX"
else echo "FAIL allow-unsupported: --allow-unsupported did not link"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
find "$WORK/au" -name bin -o -name obj | xargs rm -rf
if "$DOTNET" build "$au_proj" -c Release -p:UseCsharpc=true "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL" \
     -p:CsharpcAllowUnsupported=true > "$WORK/log" 2>&1; then
  au_check "allow-unsupported: dotnet build -p:CsharpcAllowUnsupported=true" "$WORK/log" "$WORK/au/App/bin/Release/net11.0/App$EXE_SUFFIX"
  # The same program as IL (the assembly that build produced): the IL front-end's stub carries its own diagnostic text.
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/au/App/bin/Release/net11.0/App.dll" --allow-unsupported -o "$WORK/au-il/" > "$WORK/log" 2>&1; then
    au_check "allow-unsupported: program as IL" "$WORK/log" "$WORK/au-il/App$EXE_SUFFIX"
  else echo "FAIL allow-unsupported: program as IL did not link"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
else echo "FAIL allow-unsupported: dotnet build -p:CsharpcAllowUnsupported=true"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi

# NativeAOT's native-linking items (docs/16-interop-io.md, "Static archives and DirectPInvoke"): DirectPInvoke makes a library's
# [DllImport]s direct calls and NativeLibrary adds a static archive to the link line. tests/projects/native/DirectPInvoke
# calls a tiny C library, built here as a shared library (`dotnet run` loads it next to the program: the reference output)
# and as a static archive (linked into the csharpc executable, which is then run where no shared copy exists).
# Windows (MSVC-style libraries, import libraries) is not covered yet.
if [[ $HOST_OS == windows ]]; then
  echo "SKIP DirectPInvoke: static archives are not tested on Windows yet"
elif ! command -v clang > /dev/null || ! command -v ar > /dev/null; then
  echo "SKIP DirectPInvoke: no clang/ar to build the native library"
else
  native="$WORK/native"; rm -rf "$native"; mkdir -p "$native"; cp -r "$ROOT/tests/projects/native/DirectPInvoke" "$native/app"
  shared=libnativeadd.so; shared_flags=(-shared -fPIC); [[ $HOST_OS == macos ]] && { shared=libnativeadd.dylib; shared_flags=(-dynamiclib); }
  if clang -c -fPIC -O1 "$native/app/nativeadd.c" -o "$native/nativeadd.o" && ar rcs "$native/libnativeadd.a" "$native/nativeadd.o" \
     && clang "${shared_flags[@]}" "$native/nativeadd.o" -o "$native/$shared"; then
    (cd "$native/app" && "$DOTNET" run -v quiet -p:NativeShared="$native/$shared" 2>/dev/null) > "$WORK/expected" || { echo "FAIL DirectPInvoke: dotnet run failed"; fail=$((fail+1)); }
    rm -rf "$native/app/bin" "$native/app/obj"
    # Project items: <DirectPInvoke Include="nativeadd" /> and <NativeLibrary Include="libnativeadd.a" />.
    if "$DOTNET" "$CSHARPC_DLL" "$native/app/DirectPInvoke.csproj" -p:NativeArchive="$native/libnativeadd.a" -o "$native/out/" > "$WORK/log" 2>&1; then
      "$native/out/DirectPInvoke$EXE_SUFFIX" > "$WORK/actual" 2>&1; check "DirectPInvoke: project items (DirectPInvoke + NativeLibrary)" "$WORK/expected" "$WORK/actual"
      if [[ $HOST_OS == linux ]]; then
        if ldd "$native/out/DirectPInvoke" | grep -q nativeadd; then echo "FAIL DirectPInvoke: the executable depends on a shared nativeadd"; fail=$((fail+1));
        else echo "PASS DirectPInvoke: the native library is linked in, not loaded"; pass=$((pass+1)); fi
      fi
    else echo "FAIL DirectPInvoke: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    # The same through the command line: DirectPInvokeList item (entries as "library!entry" too) and --native-library.
    printf '%s\n' '# NativeAOT list: a library, or one entry point of it' 'nativeadd!native_add' 'nativeadd' > "$native/direct.txt"
    rm -rf "$native/app/bin" "$native/app/obj"
    if "$DOTNET" "$CSHARPC_DLL" "$native/app/DirectPInvoke.csproj" -p:DirectPInvokeListFile="$native/direct.txt" --native-library "$native/libnativeadd.a" -o "$native/out-list/" > "$WORK/log" 2>&1; then
      "$native/out-list/DirectPInvoke$EXE_SUFFIX" > "$WORK/actual" 2>&1; check "DirectPInvoke: DirectPInvokeList item + --native-library" "$WORK/expected" "$WORK/actual"
    else echo "FAIL DirectPInvoke: DirectPInvokeList"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    # A package that ships only a static archive (runtimes/<rid>/native/libnativeadd.a): the DirectPInvoke of the project links it.
    case "$(uname -s)-$(uname -m)" in
      Darwin-arm64) rid=osx-arm64 ;; Darwin-*) rid=osx-x64 ;; Linux-aarch64|Linux-arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;;
    esac
    rm -rf "$native/app/bin" "$native/app/obj"
    cp -r "$ROOT/tests/projects/native/NativeArchivePackage" "$native/pkg"
    if "$DOTNET" pack "$native/pkg/NativeArchivePkg.csproj" -c Release -o "$native/feed" -v quiet -nologo -p:NativeArchive="$native/libnativeadd.a" -p:PackRid="$rid" > "$WORK/log" 2>&1; then
      printf '<configuration><packageSources><clear/><add key="local" value="%s"/></packageSources></configuration>\n' "$native/feed" > "$native/app/nuget.config"
      if "$DOTNET" "$CSHARPC_DLL" "$native/app/DirectPInvoke.csproj" -p:NativePackage=true -o "$native/out-pkg/" > "$WORK/log" 2>&1; then
        "$native/out-pkg/DirectPInvoke$EXE_SUFFIX" > "$WORK/actual" 2>&1; check "DirectPInvoke: static archive from a package's runtimes/<rid>/native" "$WORK/expected" "$WORK/actual"
        [[ ! -e "$native/out-pkg/libnativeadd.a" ]] && { echo "PASS DirectPInvoke: the archive is linked, not copied next to the executable"; pass=$((pass+1)); } \
                                                    || { echo "FAIL DirectPInvoke: the package's archive was copied next to the executable"; fail=$((fail+1)); }
      else echo "FAIL DirectPInvoke: project with a static-archive package"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
      rm -f "$native/app/nuget.config"
    else echo "FAIL DirectPInvoke: packing the static-archive package"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    # The program as IL (a csc-built assembly), with ILC-style options.
    rm -rf "$native/app/bin" "$native/app/obj"
    if (cd "$native/app" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1) \
       && "$DOTNET" "$CSHARPC_DLL" "$native/app/bin/Release/net11.0/DirectPInvoke.dll" --directpinvoke:nativeadd --native-library "$native/libnativeadd.a" -o "$native/out-il/" >> "$WORK/log" 2>&1; then
      "$native/out-il/DirectPInvoke$EXE_SUFFIX" > "$WORK/actual" 2>&1; check "DirectPInvoke: program as IL (--directpinvoke:nativeadd --native-library)" "$WORK/expected" "$WORK/actual"
    else echo "FAIL DirectPInvoke: program as IL"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    # Explicit failures: a missing archive is reported by name, a direct import nothing defines is a link error.
    rm -rf "$native/app/bin" "$native/app/obj"
    "$DOTNET" "$CSHARPC_DLL" "$native/app/DirectPInvoke.csproj" --directpinvoke nativeadd --native-library "$native/missing.a" -o "$native/out-err/" > "$WORK/log" 2>&1; code=$?
    if [[ $code == 1 ]] && grep -q "NativeLibrary: file '.*missing.a' not found" "$WORK/log"; then echo "PASS DirectPInvoke: a missing NativeLibrary is a diagnostic"; pass=$((pass+1));
    else echo "FAIL DirectPInvoke: missing NativeLibrary (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    "$DOTNET" "$CSHARPC_DLL" "$native/app/DirectPInvoke.csproj" --directpinvoke nativeadd -o "$native/out-err/" > "$WORK/log" 2>&1; code=$?
    if [[ $code != 0 ]] && grep -q "native_add" "$WORK/log"; then echo "PASS DirectPInvoke: an undefined direct import is a link error naming the symbol"; pass=$((pass+1));
    else echo "FAIL DirectPInvoke: undefined direct import (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  else echo "FAIL DirectPInvoke: could not build the native library"; fail=$((fail+1)); fi
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
