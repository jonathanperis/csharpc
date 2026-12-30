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
    run_expect_zero_raw "$WORK/actual" "$WORK/cli/$app$EXE_SUFFIX" || true; check "$app: csharpc <project>" "$WORK/expected" "$WORK/actual"
  else echo "FAIL $app: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

  # 2. dotnet build -p:UseCsharpc=true
  common=(-p:UseCsharpc=true "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL")
  if "$DOTNET" build "$proj" -c Release "${common[@]}" > "$WORK/log" 2>&1; then
    exe="$WORK/samples/$app/bin/Release/net11.0/$app$EXE_SUFFIX"
    if file "$exe" | grep -qE "ELF|Mach-O|PE32\+" && ! grep -aq "You must install or update .NET" "$exe"; then
      run_expect_zero_raw "$WORK/actual" "$exe" || true; check "$app: dotnet build -p:UseCsharpc=true" "$WORK/expected" "$WORK/actual"
    else echo "FAIL $app: build output is not the native image"; fail=$((fail+1)); fi
  else echo "FAIL $app: dotnet build"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi

  # 3. dotnet run -p:UseCsharpc=true
  exe="$WORK/samples/$app/bin/Release/net11.0/$app$EXE_SUFFIX"
  if run_expect_zero_raw "$WORK/actual" bash -c 'cd "$1" && shift && "$@"' _ "$WORK/samples/$app" "$DOTNET" run -c Release "${common[@]}" -v quiet; then
    if file "$exe" | grep -qE "ELF|Mach-O|PE32\+" && ! grep -aq "You must install or update .NET" "$exe"; then
      check "$app: dotnet run -p:UseCsharpc=true" "$WORK/expected" "$WORK/actual"
    else echo "FAIL $app: dotnet run -p:UseCsharpc=true did not produce native image"; fail=$((fail+1)); fi
  else echo "FAIL $app: dotnet run -p:UseCsharpc=true exited non-zero"; sed 's/^/     /' "$WORK/actual" | head -10; fail=$((fail+1)); fi

  # 4. NuGet package from a local feed + dotnet publish -p:PublishCsharpc=true
  mkdir -p "$WORK/feed"
  if [[ -n "${CSHARPC_SDK_FEED:-}" ]]; then
    sdk_feed="$CSHARPC_SDK_FEED"
    [[ $HOST_OS == windows ]] && command -v cygpath >/dev/null 2>&1 && sdk_feed="$(cygpath -u "$sdk_feed")"
    if ! cp "$sdk_feed"/Csharpc.Sdk.*.nupkg "$WORK/feed/" 2>/dev/null; then
      echo "FAIL pack: CSHARPC_SDK_FEED '$CSHARPC_SDK_FEED' has no Csharpc.Sdk.*.nupkg"; fail=$((fail+1)); continue
    fi
  else
    "$DOTNET" pack "$ROOT/src/Csharpc.Sdk" -o "$WORK/feed" -v quiet > "$WORK/log" 2>&1 || { echo "FAIL pack"; tail "$WORK/log"; fail=$((fail+1)); continue; }
  fi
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
    run_expect_zero_raw "$WORK/actual" "$WORK/publish/$app$EXE_SUFFIX" || true; check "$app: dotnet publish -p:PublishCsharpc=true (NuGet)" "$WORK/expected" "$WORK/actual"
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
    run_expect_zero_raw "$w/actual" "$w/cli/$app$EXE_SUFFIX" || true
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
# it registers the variance descriptor of IEnumerable<Bad>: Bad overrides Exception.HelpLink, which csharpc doesn't support yet,
# so Bad's layout fails.
cat > "$WORK/exportfail.cs" <<'CS'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

class Bad : Exception { public override string HelpLink { get => ""; set { } } }

static class Program
{
    [UnmanagedCallersOnly(EntryPoint = "exportfail_answer")]
    static int Answer() => 42;

    static void Main() => Console.WriteLine(new List<string>() is IEnumerable<Bad>);
}
CS
"$DOTNET" "$CSHARPC_DLL" "$WORK/exportfail.cs" --generateunmanagedentrypoints:exportfail -o "$WORK/exportfail$EXE_SUFFIX" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "error CSLLVM0001: not supported by csharpc yet: overriding library member 'System.Exception.HelpLink.get'" "$WORK/log"; then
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
if [[ $code == 1 ]] && grep -q "error CSLLVM0001: not supported by csharpc yet: creating instances of 'System.Reflection.Emit.DynamicMethod'" "$WORK/log" && ! grep -q "allow-unsupported" "$WORK/log"; then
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
      run_expect_zero_raw "$WORK/actual" "$native/out/DirectPInvoke$EXE_SUFFIX" || true; check "DirectPInvoke: project items (DirectPInvoke + NativeLibrary)" "$WORK/expected" "$WORK/actual"
      if [[ $HOST_OS == linux ]]; then
        if ldd "$native/out/DirectPInvoke" | grep -q nativeadd; then echo "FAIL DirectPInvoke: the executable depends on a shared nativeadd"; fail=$((fail+1));
        else echo "PASS DirectPInvoke: the native library is linked in, not loaded"; pass=$((pass+1)); fi
      fi
    else echo "FAIL DirectPInvoke: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    # The same through the command line: DirectPInvokeList item (entries as "library!entry" too) and --native-library.
    printf '%s\n' '# NativeAOT list: a library, or one entry point of it' 'nativeadd!native_add' 'nativeadd' > "$native/direct.txt"
    rm -rf "$native/app/bin" "$native/app/obj"
    if "$DOTNET" "$CSHARPC_DLL" "$native/app/DirectPInvoke.csproj" -p:DirectPInvokeListFile="$native/direct.txt" --native-library "$native/libnativeadd.a" -o "$native/out-list/" > "$WORK/log" 2>&1; then
      run_expect_zero_raw "$WORK/actual" "$native/out-list/DirectPInvoke$EXE_SUFFIX" || true; check "DirectPInvoke: DirectPInvokeList item + --native-library" "$WORK/expected" "$WORK/actual"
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
        run_expect_zero_raw "$WORK/actual" "$native/out-pkg/DirectPInvoke$EXE_SUFFIX" || true; check "DirectPInvoke: static archive from a package's runtimes/<rid>/native" "$WORK/expected" "$WORK/actual"
        [[ ! -e "$native/out-pkg/libnativeadd.a" ]] && { echo "PASS DirectPInvoke: the archive is linked, not copied next to the executable"; pass=$((pass+1)); } \
                                                    || { echo "FAIL DirectPInvoke: the package's archive was copied next to the executable"; fail=$((fail+1)); }
      else echo "FAIL DirectPInvoke: project with a static-archive package"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
      rm -f "$native/app/nuget.config"
    else echo "FAIL DirectPInvoke: packing the static-archive package"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
    # The program as IL (a csc-built assembly), with ILC-style options.
    rm -rf "$native/app/bin" "$native/app/obj"
    if (cd "$native/app" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1) \
       && "$DOTNET" "$CSHARPC_DLL" "$native/app/bin/Release/net11.0/DirectPInvoke.dll" --directpinvoke:nativeadd --native-library "$native/libnativeadd.a" -o "$native/out-il/" >> "$WORK/log" 2>&1; then
      run_expect_zero_raw "$WORK/actual" "$native/out-il/DirectPInvoke$EXE_SUFFIX" || true; check "DirectPInvoke: program as IL (--directpinvoke:nativeadd --native-library)" "$WORK/expected" "$WORK/actual"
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

# NativeAOT MSBuild properties (#913, docs/08-drop-in.md): OptimizationPreference, IlcInstructionSet, StackTraceSupport,
# StripSymbols, IlcFrameworkNativePath, AutoreleasePoolSupport, and IlcExportUnmanagedEntrypoints (with explicit CLI winning).
naot="$WORK/naot"; rm -rf "$naot"; cp -r "$ROOT/tests/projects/nativeaot" "$naot"; find "$naot" -name bin -o -name obj | xargs rm -rf
file_size() { wc -c < "$1" | tr -d '[:space:]'; }
has_debug_symtab() {
  if ! command -v nm > /dev/null; then return 0; fi
  local pat=' [Tt] '; [[ $HOST_OS == macos ]] && pat=' t '
  nm "$1" 2>/dev/null | awk -v p="$pat" '$0 ~ p {found=1} END {exit !found}'
}
check_contains() { # name file pattern
  if grep -qF -- "$3" "$2"; then echo "PASS $1"; pass=$((pass+1));
  else echo "FAIL $1 (missing: $3)"; sed 's/^/     /' "$2" | head -20; fail=$((fail+1)); fi
}

if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -o "$naot/props-def/" > "$WORK/log" 2>&1; then
  run_expect_zero "$naot/out-def" "$naot/props-def/PropsApp$EXE_SUFFIX" || true
  check_contains "NativeAOT props defaults: StackTraceSupport=false disables stack traces" "$naot/out-def" "has_trace=False"
  check_contains "NativeAOT props defaults: StackTraceSupport=false disables ToString frames" "$naot/out-def" "tostr_has_at=False"
  check_contains "NativeAOT props defaults: StackTraceSupport=false sets stack trace switch" "$naot/out-def" "stack_switch=True:False"
  check_contains "NativeAOT props defaults: AutoreleasePoolSupport=true sets switch" "$naot/out-def" "arp_switch=True:True"
  if grep -q "CSLLVM0006" "$WORK/log"; then echo "FAIL NativeAOT props defaults: StackTraceSupport=false still emitted CSLLVM0006"; fail=$((fail+1));
  else echo "PASS NativeAOT props defaults: StackTraceSupport=false suppresses CSLLVM0006"; pass=$((pass+1)); fi
  if ! command -v nm > /dev/null; then echo "SKIP StripSymbols nm check: no nm";
  elif has_debug_symtab "$naot/props-def/PropsApp$EXE_SUFFIX"; then echo "PASS StripSymbols=false: symbol table preserved"; pass=$((pass+1));
  else echo "FAIL StripSymbols=false: symbol table was stripped"; fail=$((fail+1)); fi
else echo "FAIL NativeAOT PropsApp default compile"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:StripSymbols=true -o "$naot/size-bin/" > "$WORK/log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:StackTraceSupport=true -p:StripSymbols=true -o "$naot/trace-bin/" >> "$WORK/log" 2>&1; then
  sz_props=$(file_size "$naot/props-def/PropsApp$EXE_SUFFIX")
  sz_size=$(file_size "$naot/size-bin/PropsApp$EXE_SUFFIX")
  sz_trace=$(file_size "$naot/trace-bin/PropsApp$EXE_SUFFIX")
  if [[ $sz_size -lt $sz_props ]] && (! command -v nm > /dev/null || ! has_debug_symtab "$naot/size-bin/PropsApp$EXE_SUFFIX"); then
    echo "PASS StripSymbols=true: smaller binary ($sz_size < $sz_props) and symbol table stripped"; pass=$((pass+1));
  else echo "FAIL StripSymbols=true: size=$sz_size vs unstripped=$sz_props"; fail=$((fail+1)); fi
  if [[ $sz_size -lt $sz_trace ]]; then echo "PASS StackTraceSupport=false: smaller than StackTraceSupport=true ($sz_size < $sz_trace)"; pass=$((pass+1));
  else echo "FAIL StackTraceSupport=false: size=$sz_size vs trace=$sz_trace"; fail=$((fail+1)); fi
  run_expect_zero "$naot/out-trace" "$naot/trace-bin/PropsApp$EXE_SUFFIX" || true
  check_contains "StackTraceSupport=true: captures stack trace" "$naot/out-trace" "trace_has_method=True"
  check_contains "StackTraceSupport=true: formats ToString frames" "$naot/out-trace" "tostr_has_at=True"
else echo "FAIL NativeAOT PropsApp size/trace comparisons"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# OptimizationPreference IR attributes and explicit CLI flags overriding .csproj defaults (-O2, --strip, --stack-traces, --cpu, --features).
"$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" --emit llvm-ir -o "$naot/size.ll" > "$WORK/log" 2>&1
"$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:OptimizationPreference=Speed --emit llvm-ir -o "$naot/speed.ll" >> "$WORK/log" 2>&1
"$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -O2 --emit llvm-ir -o "$naot/o2.ll" >> "$WORK/log" 2>&1
optsize_sz=$(grep -c "optsize" "$naot/size.ll" || true)
optsize_speed=$(grep -c "optsize" "$naot/speed.ll" || true)
optsize_o2=$(grep -c "optsize" "$naot/o2.ll" || true)
plain_optsize_sz=$(grep -E '^attributes #[0-9]+ = .*optsize' "$naot/size.ll" | grep -vc 'minsize' || true)
plain_optsize_speed=$(grep -E '^attributes #[0-9]+ = .*optsize' "$naot/speed.ll" | grep -vc 'minsize' || true)
plain_optsize_o2=$(grep -E '^attributes #[0-9]+ = .*optsize' "$naot/o2.ll" | grep -vc 'minsize' || true)
if [[ $optsize_sz -gt $optsize_speed && $plain_optsize_sz -gt 0 && $plain_optsize_speed == 0 ]]; then
  echo "PASS OptimizationPreference=Size IR sets optsize ($optsize_sz > $optsize_speed, plain=$plain_optsize_sz vs 0)"; pass=$((pass+1));
else echo "FAIL OptimizationPreference=Size vs Speed IR ($optsize_sz vs $optsize_speed, plain=$plain_optsize_sz vs $plain_optsize_speed)"; fail=$((fail+1)); fi
if [[ $optsize_sz -gt $optsize_o2 && $plain_optsize_o2 == 0 ]]; then
  echo "PASS CLI -O2 overrides OptimizationPreference=Size ($optsize_sz > $optsize_o2, plain=0)"; pass=$((pass+1));
else echo "FAIL CLI -O2 override IR optsize ($optsize_sz vs $optsize_o2, plain=$plain_optsize_o2)"; fail=$((fail+1)); fi

ovr_cpu=(--cpu generic); [[ $TARGET_ARCH == x86-64 ]] && ovr_cpu=(-p:IlcInstructionSet=x86-64-v3 --cpu x86-64-v2)
if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" --strip --stack-traces -O2 -p:AutoreleasePoolSupport=false "${ovr_cpu[@]}" -o "$naot/ovr-bin/" > "$WORK/log" 2>&1; then
  run_expect_zero "$naot/out-ovr" "$naot/ovr-bin/PropsApp$EXE_SUFFIX" || true
  check_contains "CLI --stack-traces overrides StackTraceSupport=false" "$naot/out-ovr" "trace_has_method=True"
  check_contains "AutoreleasePoolSupport=false overrides default switch" "$naot/out-ovr" "arp_switch=True:False"
  if [[ $TARGET_ARCH == x86-64 ]]; then
    check_contains "CLI --cpu x86-64-v2 overrides IlcInstructionSet=x86-64-v3" "$naot/out-ovr" "fma_est=0"
  fi
  if command -v nm > /dev/null && ! has_debug_symtab "$naot/ovr-bin/PropsApp$EXE_SUFFIX"; then
    echo "PASS CLI --strip overrides StripSymbols=false"; pass=$((pass+1));
  elif ! command -v nm > /dev/null; then :; else echo "FAIL CLI --strip did not strip"; fail=$((fail+1)); fi
else echo "FAIL CLI override compile"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

feat_ovr=(-p:IlcInstructionSet="base%2C-optimistic" --features +neon)
[[ $TARGET_ARCH == x86-64 ]] && feat_ovr=(-p:IlcInstructionSet="avx2%2C-optimistic" --features -fma)
if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" "${feat_ovr[@]}" -o "$naot/feat-ovr/" > "$WORK/log" 2>&1; then
  run_expect_zero "$naot/out-feat-ovr" "$naot/feat-ovr/PropsApp$EXE_SUFFIX" || true
  if [[ $TARGET_ARCH == x86-64 ]]; then
    check_contains "CLI --features overrides IlcInstructionSet FMA" "$naot/out-feat-ovr" "fma_est=0"
    check_contains "CLI --features preserves optimistic Aes over IlcInstructionSet=-optimistic" "$naot/out-feat-ovr" "aes=True"
  else
    check_contains "CLI --features overrides IlcInstructionSet" "$naot/out-feat-ovr" "work=386698"
  fi
else echo "FAIL CLI --features override"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# IL input with runtimeconfig StackTraceSupport switch disables stack trace metadata cleanly (no CSLLVM0006).
if (cd "$naot/PropsApp" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1); then
  cat > "$naot/PropsApp/bin/Release/net11.0/PropsApp.runtimeconfig.json" <<'JSON'
{
  "runtimeOptions": {
    "tfm": "net11.0",
    "configProperties": {
      "System.Diagnostics.StackTrace.IsSupported": false,
      "System.Threading.Thread.EnableAutoreleasePool": true
    }
  }
}
JSON
  if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/bin/Release/net11.0/PropsApp.dll" -o "$naot/il-props/" > "$WORK/log" 2>&1; then
    if grep -q "CSLLVM0006" "$WORK/log"; then echo "FAIL IL StackTraceSupport=false emitted CSLLVM0006"; fail=$((fail+1));
    else echo "PASS IL StackTraceSupport=false suppresses CSLLVM0006"; pass=$((pass+1)); fi
    run_expect_zero "$naot/out-il" "$naot/il-props/PropsApp$EXE_SUFFIX" || true
    check_contains "IL runtimeconfig disables stack traces" "$naot/out-il" "has_trace=False"
    check_contains "IL runtimeconfig enables AutoreleasePool switch" "$naot/out-il" "arp_switch=True:True"
  else echo "FAIL IL StackTraceSupport=false compile"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# IlcInstructionSet: valid combinations, cross-target codegen, and explicit diagnostics on invalid tokens.
if [[ $TARGET_ARCH == x86-64 ]]; then
  if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:IlcInstructionSet=x86-64-v3 -o "$naot/isa-v3/" > "$WORK/log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:IlcInstructionSet="x86-64-v3%2C-avx2" -o "$naot/isa-v3noavx2/" >> "$WORK/log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:IlcInstructionSet=avx -o "$naot/isa-avx/" >> "$WORK/log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:IlcInstructionSet=x86-64-v4 -o "$naot/isa-v4/" >> "$WORK/log" 2>&1 \
     && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:IlcInstructionSet="base%2C-optimistic%2C-sse42%2C-popcnt" -o "$naot/isa-base/" >> "$WORK/log" 2>&1; then
    run_expect_zero "$naot/out-v3" "$naot/isa-v3/PropsApp$EXE_SUFFIX" || true
    run_expect_zero "$naot/out-v3noavx2" "$naot/isa-v3noavx2/PropsApp$EXE_SUFFIX" || true
    run_expect_zero "$naot/out-avx" "$naot/isa-avx/PropsApp$EXE_SUFFIX" || true
    run_expect_zero "$naot/out-base" "$naot/isa-base/PropsApp$EXE_SUFFIX" || true
    check_contains "IlcInstructionSet=x86-64-v3 enables FMA" "$naot/out-v3" "fma_est=1.4210855E-14"
    check_contains "IlcInstructionSet=x86-64-v3 enables wide SIMD and AVX2" "$naot/out-v3" "v256=True v512=False vecB=32 avx=True avx2=True avx512f=False avx512bw=False avx512vl=False bmi1=True bmi2=True lzcnt=True"
    check_contains "IlcInstructionSet=x86-64-v3,-avx2 preserves FMA" "$naot/out-v3noavx2" "fma_est=1.4210855E-14"
    check_contains "IlcInstructionSet=x86-64-v3,-avx2 disables Vector256 and Avx2" "$naot/out-v3noavx2" "v256=False v512=False vecB=16 avx=True avx2=False avx512f=False"
    check_contains "IlcInstructionSet=avx keeps MultiplyAddEstimate unfused" "$naot/out-avx" "fma_est=0"
    check_contains "IlcInstructionSet=avx enables Avx only" "$naot/out-avx" "v256=False v512=False vecB=16 avx=True avx2=False"
    if grep -qw avx512f /proc/cpuinfo 2>/dev/null; then
      run_expect_zero "$naot/out-v4" "$naot/isa-v4/PropsApp$EXE_SUFFIX" || true
      check_contains "IlcInstructionSet=x86-64-v4 enables AVX-512 and Vector512 with 32B Vector<T>" "$naot/out-v4" "v256=True v512=True vecB=32 avx=True avx2=True avx512f=True avx512bw=True avx512vl=True bmi1=True bmi2=True lzcnt=True"
    elif [[ -s "$naot/isa-v4/PropsApp$EXE_SUFFIX" ]] \
         && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -p:IlcInstructionSet=x86-64-v4 --emit llvm-ir -o "$naot/isa-v4.ll" > "$WORK/log" 2>&1 \
         && grep -qF -- '@llvm.x86.avx512.' "$naot/isa-v4.ll"; then
      echo "PASS IlcInstructionSet=x86-64-v4 compiles and emits AVX-512 intrinsics (host lacks AVX-512)"; pass=$((pass+1));
    else
      echo "FAIL IlcInstructionSet=x86-64-v4 compile/IR check"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1));
    fi
    check_contains "IlcInstructionSet=base,-optimistic disables optimistic Aes" "$naot/out-base" "aes=False"
    check_contains "IlcInstructionSet=base,-optimistic,-sse42,-popcnt disables Sse42" "$naot/out-base" "sse42=False"
    check_contains "IlcInstructionSet=base,-optimistic,-sse42,-popcnt disables Popcnt" "$naot/out-base" "popcnt=False"
    check_contains "IlcInstructionSet=base keeps wide SIMD off" "$naot/out-base" "v256=False v512=False vecB=16 avx=False avx2=False avx512f=False"
  else echo "FAIL IlcInstructionSet x86-64 variants"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi
isa_x64_target="x86_64-pc-linux-gnu"
[[ $HOST_OS == windows ]] && isa_x64_target="x86_64-w64-windows-gnu"
isa_valid_cases=(
  "$isa_x64_target:avx%2Cfma%2Cbmi%2Cbmi2%2Clzcnt%2Cpopcnt%2Csse41%2Csse42%2Caes%2Cpclmul"
  "$isa_x64_target:avx512"
)
isa_bad_cases=("$isa_x64_target:bogus_isa" "$isa_x64_target:sve")
if [[ $HOST_OS == windows ]]; then
  isa_valid_cases+=("aarch64-w64-windows-gnu:neon%2Ccrypto%2Clse")
  isa_bad_cases+=("aarch64-w64-windows-gnu:avx2")
else
  isa_valid_cases+=("aarch64-unknown-linux-gnu:neon%2Ccrypto%2Clse%2Csve")
  isa_bad_cases+=("aarch64-unknown-linux-gnu:avx2")
fi
for isa_case in "${isa_valid_cases[@]}"; do
  t="${isa_case%%:*}"; s="${isa_case#*:}"
  if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -O0 --target "$t" -p:IlcInstructionSet="$s" --emit asm -o "$naot/isa-$t.s" > "$WORK/log" 2>&1; then
    echo "PASS IlcInstructionSet valid cross/list target ($t: ${s//%2C/,})"; pass=$((pass+1));
  else echo "FAIL IlcInstructionSet valid target ($t: ${s//%2C/,})"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
done
for bad_case in "${isa_bad_cases[@]}"; do
  t="${bad_case%%:*}"; s="${bad_case#*:}"
  "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -O0 --target "$t" -p:IlcInstructionSet="$s" --emit llvm-ir -o "$naot/bad-$s.ll" > "$WORK/log" 2>&1; code=$?
  if [[ $code == 1 ]] && grep -q "IlcInstructionSet: unknown or unsupported instruction set '$s'" "$WORK/log"; then
    echo "PASS IlcInstructionSet rejects '$s' on $t with diagnostic"; pass=$((pass+1));
  else echo "FAIL IlcInstructionSet invalid '$s' on $t (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
done
"$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" -O0 -p:IlcInstructionSet=-base --emit llvm-ir -o "$naot/bad-base.ll" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "IlcInstructionSet: instruction set '-base' cannot be disabled" "$WORK/log"; then
  echo "PASS IlcInstructionSet rejects '-base' with diagnostic"; pass=$((pass+1));
else echo "FAIL IlcInstructionSet -base (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# UseCsharpc=true and PublishCsharpc=true (Csharpc.Sdk.targets property forwarding including comma escaping in .csproj).
cp -r "$naot/PropsApp" "$naot/PropsMsbuild"
msbuild_isa="neon,crypto"; [[ $TARGET_ARCH == x86-64 ]] && msbuild_isa="avx,fma"
perl -0777 -i -pe "s#</PropertyGroup>#  <IlcInstructionSet>$msbuild_isa</IlcInstructionSet>\n  </PropertyGroup>#" "$naot/PropsMsbuild/PropsApp.csproj"
if "$DOTNET" build "$naot/PropsMsbuild/PropsApp.csproj" -c Release -p:UseCsharpc=true \
     "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL" > "$WORK/log" 2>&1; then
  run_expect_zero "$naot/out-use" "$naot/PropsMsbuild/bin/Release/net11.0/PropsApp$EXE_SUFFIX" || true
  check_contains "UseCsharpc=true: forwards StackTraceSupport=false" "$naot/out-use" "has_trace=False"
  check_contains "UseCsharpc=true: forwards AutoreleasePoolSupport=true" "$naot/out-use" "arp_switch=True:True"
  [[ $TARGET_ARCH == x86-64 ]] && check_contains "UseCsharpc=true: forwards comma-separated IlcInstructionSet" "$naot/out-use" "fma_est=1.4210855E-14"
else echo "FAIL UseCsharpc=true with NativeAOT props"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi

find "$naot/PropsMsbuild" -name bin -o -name obj | xargs rm -rf
if (cd "$naot/PropsMsbuild" && "$DOTNET" publish -c Release -p:PublishCsharpc=true \
      "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL" -o "$naot/props-pub" > "$WORK/log" 2>&1); then
  run_expect_zero "$naot/out-pub" "$naot/props-pub/PropsApp$EXE_SUFFIX" || true
  check_contains "PublishCsharpc=true: forwards StackTraceSupport=false" "$naot/out-pub" "has_trace=False"
  check_contains "PublishCsharpc=true: forwards AutoreleasePoolSupport=true" "$naot/out-pub" "arp_switch=True:True"
  [[ $TARGET_ARCH == x86-64 ]] && check_contains "PublishCsharpc=true: forwards comma-separated IlcInstructionSet" "$naot/out-pub" "fma_est=1.4210855E-14"
  if ! command -v nm > /dev/null || has_debug_symtab "$naot/props-pub/PropsApp$EXE_SUFFIX"; then
    echo "PASS PublishCsharpc=true: forwards StripSymbols=false"; pass=$((pass+1));
  else echo "FAIL PublishCsharpc=true: symbols were stripped"; fail=$((fail+1)); fi
else echo "FAIL PublishCsharpc=true with NativeAOT props"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi

# IlcExportUnmanagedEntrypoints (NativeLib=Shared defaults true; false suppresses; CLI and Exe forwarding).
if [[ $HOST_OS == linux || $HOST_OS == macos || $HOST_OS == windows ]]; then
  props_lib="libExportsPropsLib.so"
  [[ $HOST_OS == macos ]] && props_lib="libExportsPropsLib.dylib"
  [[ $HOST_OS == windows ]] && props_lib="ExportsPropsLib.dll"
  if "$DOTNET" "$CSHARPC_DLL" "$naot/ExportsPropsLib/ExportsPropsLib.csproj" -o "$naot/lib-def/" > "$WORK/log" 2>&1 \
     && platform_exported_syms "$naot/lib-def/$props_lib" | grep -qx 'props_lib_add'; then
    echo "PASS IlcExportUnmanagedEntrypoints: NativeLib=Shared exports by default"; pass=$((pass+1));
  else echo "FAIL IlcExportUnmanagedEntrypoints default on NativeLib=Shared"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  if "$DOTNET" "$CSHARPC_DLL" "$naot/ExportsPropsLib/ExportsPropsLib.csproj" -p:IlcExportUnmanagedEntrypoints=false -o "$naot/lib-no/" > "$WORK/log" 2>&1 \
     && ! platform_exported_syms "$naot/lib-no/$props_lib" | grep -qx 'props_lib_add'; then
    echo "PASS IlcExportUnmanagedEntrypoints=false hides NativeLib=Shared exports"; pass=$((pass+1));
  else echo "FAIL IlcExportUnmanagedEntrypoints=false"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  if "$DOTNET" "$CSHARPC_DLL" "$naot/ExportsPropsLib/ExportsPropsLib.csproj" -p:IlcExportUnmanagedEntrypoints=false --export-unmanaged-entrypoints -o "$naot/lib-cli/" > "$WORK/log" 2>&1 \
     && platform_exported_syms "$naot/lib-cli/$props_lib" | grep -qx 'props_lib_add'; then
    echo "PASS CLI --export-unmanaged-entrypoints overrides IlcExportUnmanagedEntrypoints=false"; pass=$((pass+1));
  else echo "FAIL CLI --export-unmanaged-entrypoints override"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  if (cd "$naot/ExportsPropsLib" && "$DOTNET" publish -c Release -p:PublishCsharpc=true -p:IlcExportUnmanagedEntrypoints=false \
        "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL" -o "$naot/lib-pub" > "$WORK/log" 2>&1) \
     && [[ -f "$naot/lib-pub/$props_lib" ]] && ! platform_exported_syms "$naot/lib-pub/$props_lib" | grep -qx 'props_lib_add'; then
    echo "PASS PublishCsharpc=true forwards IlcExportUnmanagedEntrypoints=false"; pass=$((pass+1));
  else echo "FAIL PublishCsharpc=true IlcExportUnmanagedEntrypoints=false"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi
  if "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" --generateunmanagedentrypoints:PropsApp -o "$naot/exe-noexp/" > "$WORK/log" 2>&1 \
     && ! platform_exported_syms "$naot/exe-noexp/PropsApp$EXE_SUFFIX" | grep -qx 'props_custom_entry' \
     && "$DOTNET" "$CSHARPC_DLL" "$naot/PropsApp/PropsApp.csproj" --generateunmanagedentrypoints:PropsApp -p:IlcExportUnmanagedEntrypoints=true -o "$naot/exe-exp/" >> "$WORK/log" 2>&1 \
     && platform_exported_syms "$naot/exe-exp/PropsApp$EXE_SUFFIX" | grep -qx 'props_custom_entry'; then
    echo "PASS IlcExportUnmanagedEntrypoints=true exports Exe entry point"; pass=$((pass+1));
  else echo "FAIL IlcExportUnmanagedEntrypoints=true on Exe"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# IlcFrameworkNativePath: links native shims from the project property (and PublishCsharpc forwarding), with CLI override.
if [[ $HOST_OS == windows ]] || ! command -v clang > /dev/null || ! command -v ar > /dev/null; then
  echo "SKIP IlcFrameworkNativePath: not tested on Windows or without clang/ar"
else
  fn_shims="$naot/shims"; mkdir -p "$fn_shims"
  clang -fPIC -O2 -c "$ROOT/tests/framework-native/shim.c" -o "$naot/shim.o" \
    && ar rcs "$fn_shims/libSystem.IO.Compression.Native.a" "$naot/shim.o"
  for a in libbrotlienc.a libbrotlidec.a libbrotlicommon.a libz.a libzstd.a; do
    printf 'int _csharpc_fn_stub_%s;\n' "${a//[^a-zA-Z0-9]/_}" | clang -fPIC -O2 -x c -c - -o "$naot/$a.o" && ar rcs "$fn_shims/$a" "$naot/$a.o"
  done
  if [[ $HOST_OS == macos ]]; then
    pack_dir="$(find "${NUGET_PACKAGES:-$HOME/.nuget/packages}/microsoft.netcore.app.runtime.nativeaot.osx-arm64" -path '*/runtimes/osx-arm64/native' -type d 2>/dev/null | sort | tail -1)"
    for extra in libSystem.Security.Cryptography.Native.Apple.a libSystem.Native.a libaotminipal.a; do
      [[ -n "$pack_dir" && -f "$pack_dir/$extra" ]] && cp "$pack_dir/$extra" "$fn_shims/"
    done
  fi
  (cd "$naot/FrameworkNativeApp" && "$DOTNET" run -v quiet 2>/dev/null) > "$naot/fn.expected" \
    || { echo "FAIL IlcFrameworkNativePath: dotnet run failed"; fail=$((fail+1)); }
  rm -rf "$naot/FrameworkNativeApp/bin" "$naot/FrameworkNativeApp/obj"
  if "$DOTNET" "$CSHARPC_DLL" "$naot/FrameworkNativeApp/FrameworkNativeApp.csproj" -p:TestShimDir="$fn_shims" -o "$naot/fn-cli/" > "$WORK/log" 2>&1; then
    run_expect_zero_raw "$naot/fn.actual" "$naot/fn-cli/FrameworkNativeApp$EXE_SUFFIX" || true
    check "IlcFrameworkNativePath: csharpc <project> links shims from directory" "$naot/fn.expected" "$naot/fn.actual"
  else echo "FAIL IlcFrameworkNativePath: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  if (cd "$naot/FrameworkNativeApp" && "$DOTNET" publish -c Release -p:PublishCsharpc=true "-p:TestShimDir=$fn_shims/" \
        "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" "-p:CsharpcCompilerPath=$CSHARPC_DLL" -o "$naot/fn-pub" > "$WORK/log" 2>&1); then
    run_expect_zero_raw "$naot/fn.actual" "$naot/fn-pub/FrameworkNativeApp$EXE_SUFFIX" || true
    check "IlcFrameworkNativePath: PublishCsharpc=true forwards trailing-slash path" "$naot/fn.expected" "$naot/fn.actual"
  else echo "FAIL IlcFrameworkNativePath: PublishCsharpc=true"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail+1)); fi
  "$DOTNET" "$CSHARPC_DLL" "$naot/FrameworkNativeApp/FrameworkNativeApp.csproj" -p:TestShimDir="$fn_shims" --framework-native-path "$naot/missing-shims" -o "$naot/fn-err/" > "$WORK/log" 2>&1; code=$?
  if [[ $code == 1 ]] && grep -q -- "--framework-native-path: directory '.*missing-shims' not found" "$WORK/log"; then
    echo "PASS IlcFrameworkNativePath: CLI --framework-native-path wins and validates directory"; pass=$((pass+1));
  else echo "FAIL IlcFrameworkNativePath CLI override (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
fi

# File-based #:property directives for NativeAOT properties.
cat > "$naot/file_props.cs" <<CS
#:property OptimizationPreference=Size
#:property StackTraceSupport=false
#:property StripSymbols=false
#:property AutoreleasePoolSupport=true
$([[ $TARGET_ARCH == x86-64 ]] && echo "#:property IlcInstructionSet=avx")
using System;
using System.Runtime.CompilerServices;
Console.WriteLine($"stack_switch={AppContext.TryGetSwitch("System.Diagnostics.StackTrace.IsSupported", out var s)}:{s}");
Console.WriteLine($"arp_switch={AppContext.TryGetSwitch("System.Threading.Thread.EnableAutoreleasePool", out var a)}:{a}");
try { Fail(); } catch (InvalidOperationException ex) { Console.WriteLine($"has_trace={ex.StackTrace != null}"); }
float f = 1f + (1f / (1 << 23)); float c = -(1f + (1f / (1 << 22)));
Console.WriteLine($"fma_est={float.MultiplyAddEstimate(f, f, c)}");
[MethodImpl(MethodImplOptions.NoInlining)] static void Fail() => throw new InvalidOperationException("file-prop");
CS
if "$DOTNET" "$CSHARPC_DLL" "$naot/file_props.cs" -o "$naot/file-props/" > "$WORK/log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" "$naot/file_props.cs" --emit llvm-ir -o "$naot/file-props.ll" >> "$WORK/log" 2>&1; then
  run_expect_zero "$naot/out-file" "$naot/file-props/file_props$EXE_SUFFIX" || true
  check_contains "#:property StackTraceSupport=false disables traces" "$naot/out-file" "has_trace=False"
  check_contains "#:property AutoreleasePoolSupport=true sets switch" "$naot/out-file" "arp_switch=True:True"
  [[ $TARGET_ARCH == x86-64 ]] && check_contains "#:property IlcInstructionSet=avx keeps unfused FMA" "$naot/out-file" "fma_est=0"
  plain_optsize_file=$(grep -E '^attributes #[0-9]+ = .*optsize' "$naot/file-props.ll" | grep -vc 'minsize' || true)
  if [[ $(grep -c "optsize" "$naot/file-props.ll" || true) -gt $optsize_o2 && $plain_optsize_file -gt 0 ]]; then
    echo "PASS #:property OptimizationPreference=Size sets optsize"; pass=$((pass+1));
  else echo "FAIL #:property OptimizationPreference=Size missing optsize"; fail=$((fail+1)); fi
  if ! command -v nm > /dev/null || has_debug_symtab "$naot/file-props/file_props$EXE_SUFFIX"; then
    echo "PASS #:property StripSymbols=false preserves symbols"; pass=$((pass+1));
  else echo "FAIL #:property StripSymbols=false stripped symbols"; fail=$((fail+1)); fi
else echo "FAIL #:property NativeAOT directives"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# --rdxml directives: <Namespace> children without Dynamic on the namespace, nested generic chains
# (Outer`1+Inner`1[[A],[B]]), Required Public vs non-public exclusion, and non-matching assembly isolation.
rdxml_dir="$WORK/rdxml_test"
mkdir -p "$rdxml_dir"
cat > "$rdxml_dir/rd.xml" <<'XML'
<Directives>
  <Application>
    <Assembly Name="rdxml_app">
      <Namespace Name="RdNs">
        <Type Name="PubOnly" Dynamic="Required Public" />
        <Type Name="Outer`1+Inner`1[[System.Object, netstandard],[System.Object, netstandard]]" Dynamic="Required All" />
      </Namespace>
    </Assembly>
    <Assembly Name="NonExistentAssembly">
      <Type Name="RdNs.Unrooted" Dynamic="Required All" />
    </Assembly>
  </Application>
</Directives>
XML
cat > "$rdxml_dir/rdxml_app.cs" <<'CS'
using System;
using System.Collections.Generic;
using System.Reflection;

namespace RdNs
{
    public class TagA { }
    public class TagB { }

    public class PubOnly
    {
        public string Hello() => "pub-ok";
        private string Secret() => "secret";
    }

    public class Outer<T>
    {
        public class Inner<U>
        {
            public string Describe() => $"{typeof(T).Name}+{typeof(U).Name}";
        }
    }

    public class Unrooted
    {
        public string Ping() => "ping";
    }
}

static class Repo
{
    static readonly Dictionary<string, Type> d = new();
    static Repo()
    {
        d["PubOnly"] = typeof(RdNs.PubOnly);
        d["Inner"] = typeof(RdNs.Outer<>.Inner<>);
        d["TagA"] = typeof(RdNs.TagA);
        d["TagB"] = typeof(RdNs.TagB);
        d["Unrooted"] = typeof(RdNs.Unrooted);
    }
    public static Type PubOnly => d["PubOnly"];
    public static Type Inner => d["Inner"];
    public static Type TagA => d["TagA"];
    public static Type TagB => d["TagB"];
    public static Type Unrooted => d["Unrooted"];
}

class Program
{
    static void Main()
    {
        var pubObj = Activator.CreateInstance(Repo.PubOnly)!;
        Console.WriteLine(Repo.PubOnly.GetMethod("Hello")!.Invoke(pubObj, null));
        try
        {
            var priv = Repo.PubOnly.GetMethod("Secret", BindingFlags.NonPublic | BindingFlags.Instance);
            Console.WriteLine("secret=" + (priv != null));
        }
        catch (NotSupportedException) { Console.WriteLine("secret=not-kept"); }

        var nested = Repo.Inner.MakeGenericType(Repo.TagA, Repo.TagB);
        var nestedObj = Activator.CreateInstance(nested)!;
        Console.WriteLine(nested.GetMethod("Describe")!.Invoke(nestedObj, null));

        try
        {
            _ = Repo.Unrooted.GetMethod("Ping");
            Console.WriteLine("unrooted=kept");
        }
        catch (NotSupportedException) { Console.WriteLine("unrooted=not-kept"); }
    }
}
CS
if "$DOTNET" "$CSHARPC_DLL" "$rdxml_dir/rdxml_app.cs" --rdxml "$rdxml_dir/rd.xml" -o "$rdxml_dir/rdxml_app$EXE_SUFFIX" > "$WORK/log" 2>&1; then
  printf 'pub-ok\nsecret=not-kept\nTagA+TagB\nunrooted=not-kept\n' > "$rdxml_dir/expected"
  run_expect_zero "$rdxml_dir/actual" "$rdxml_dir/rdxml_app$EXE_SUFFIX" || true
  check "--rdxml namespace children, nested generics, Required Public, assembly isolation" "$rdxml_dir/expected" "$rdxml_dir/actual"
else echo "FAIL --rdxml directives test"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# Pure-analyzer / helper DLL with no Roslyn source generators is skipped via metadata inspection without loading (#990).
pure_dir="$WORK/pure-analyzer"
mkdir -p "$pure_dir/NoGen" "$pure_dir/App"
cat > "$pure_dir/NoGen/NoGen.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJ
echo 'public class Helper { public static int Value => 1; }' > "$pure_dir/NoGen/Helper.cs"
if "$DOTNET" build "$pure_dir/NoGen/NoGen.csproj" -c Release -v quiet -nologo > "$WORK/log" 2>&1; then
  nogen_dll="$pure_dir/NoGen/bin/Release/net11.0/NoGen.dll"
  [[ $HOST_OS == windows ]] && nogen_dll="$(cygpath -w "$nogen_dll")"
  cat > "$pure_dir/App/App.csproj" <<PROJ
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Analyzer Include="$nogen_dll" />
  </ItemGroup>
</Project>
PROJ
  echo 'System.Console.WriteLine("pure-analyzer-ok");' > "$pure_dir/App/Program.cs"
  if "$DOTNET" "$CSHARPC_DLL" "$pure_dir/App/App.csproj" -o "$pure_dir/out/" > "$WORK/log" 2>&1; then
    printf 'pure-analyzer-ok\n' > "$pure_dir/expected"
    run_expect_zero "$pure_dir/actual" "$pure_dir/out/App$EXE_SUFFIX" || true
    check "pure-analyzer DLL skipped without loading" "$pure_dir/expected" "$pure_dir/actual"
  else echo "FAIL pure-analyzer DLL skipped without loading"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
else echo "FAIL pure-analyzer helper library build"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# Cold project compile must re-evaluate after implicit restore so buildTransitive-injected <Compile> items
# (such as package [ModuleInitializer] bootstrap files) are included on the first build (#1148).
bt_dir="$WORK/build-transitive"
mkdir -p "$bt_dir/pkg/buildTransitive" "$bt_dir/feed" "$bt_dir/pkgs" "$bt_dir/app"
cat > "$bt_dir/pkg/BuildTransitiveBootstrap.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <PackageId>BuildTransitiveBootstrap</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <None Include="buildTransitive\*" Pack="true" PackagePath="buildTransitive\" />
  </ItemGroup>
</Project>
PROJ
echo 'namespace BuildTransitiveBootstrap; public static class State { public static string Registered = "no"; }' > "$bt_dir/pkg/State.cs"
cat > "$bt_dir/pkg/buildTransitive/BuildTransitiveBootstrap.targets" <<'PROJ'
<Project>
  <ItemGroup>
    <Compile Include="$(MSBuildThisFileDirectory)Bootstrap.cs"
             Link="BuildTransitiveBootstrap.Bootstrap.cs"
             Visible="false" />
  </ItemGroup>
</Project>
PROJ
cat > "$bt_dir/pkg/buildTransitive/Bootstrap.cs" <<'CS'
using System.Runtime.CompilerServices;
internal static class BuildTransitiveBootstrapInit
{
    [ModuleInitializer]
    internal static void Init() => BuildTransitiveBootstrap.State.Registered = "yes";
}
CS
if "$DOTNET" pack "$bt_dir/pkg/BuildTransitiveBootstrap.csproj" -c Release -o "$bt_dir/feed" -v quiet -nologo > "$WORK/log" 2>&1; then
  bt_feed="$bt_dir/feed"; bt_pkgs="$bt_dir/pkgs"
  [[ $HOST_OS == windows ]] && { bt_feed="$(cygpath -w "$bt_feed")"; bt_pkgs="$(cygpath -w "$bt_pkgs")"; }
  cat > "$bt_dir/app/nuget.config" <<CFG
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="$bt_pkgs" />
  </config>
  <packageSources>
    <clear />
    <add key="bt-local" value="$bt_feed" />
  </packageSources>
</configuration>
CFG
  cat > "$bt_dir/app/App.csproj" <<'PROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="BuildTransitiveBootstrap" Version="1.0.0" />
  </ItemGroup>
</Project>
PROJ
  echo 'System.Console.WriteLine("registered=" + BuildTransitiveBootstrap.State.Registered);' > "$bt_dir/app/Program.cs"
  printf 'registered=yes\n' > "$bt_dir/expected"
  rm -rf "$bt_dir/app/obj" "$bt_dir/app/bin"
  if "$DOTNET" "$CSHARPC_DLL" "$bt_dir/app/App.csproj" -o "$bt_dir/cold/" > "$WORK/log" 2>&1; then
    run_expect_zero "$bt_dir/actual-cold" "$bt_dir/cold/App$EXE_SUFFIX" || true
    check "buildTransitive Compile item on cold compile (#1148)" "$bt_dir/expected" "$bt_dir/actual-cold"
  else echo "FAIL buildTransitive Compile item on cold compile (#1148)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
  if "$DOTNET" "$CSHARPC_DLL" "$bt_dir/app/App.csproj" -o "$bt_dir/warm/" > "$WORK/log" 2>&1; then
    run_expect_zero "$bt_dir/actual-warm" "$bt_dir/warm/App$EXE_SUFFIX" || true
    check "buildTransitive Compile item on warm compile (#1148)" "$bt_dir/expected" "$bt_dir/actual-warm"
  else echo "FAIL buildTransitive Compile item on warm compile (#1148)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi
else echo "FAIL buildTransitive test package pack"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# Standalone NativeAOT source-generator pre-pass (CSHARPC_DELEGATE_GENERATORS=1): delegates third-party
# generators to MSBuild `-t:Build -p:EmitCompilerGeneratedFiles=true` instead of failing with CS8034.
for gen_app in GeneratorsPerProjectApp MvvmGeneratorApp MapperlyGeneratorApp; do
  dg_dir="$WORK/dg-$gen_app"
  mkdir -p "$dg_dir"
  cp -r "$ROOT/tests/projects/cli" "$dg_dir/cli"
  find "$dg_dir/cli" -name bin -o -name obj | xargs rm -rf
  dg_proj="$dg_dir/cli/$gen_app/$gen_app.csproj"
  if ! (cd "$dg_dir/cli/$gen_app" && "$DOTNET" run -v quiet 2>/dev/null) > "$dg_dir/expected"; then
    echo "FAIL $gen_app (delegated): dotnet run failed"; fail=$((fail+1)); continue
  fi
  find "$dg_dir/cli" -name bin -o -name obj | xargs rm -rf
  if CSHARPC_DELEGATE_GENERATORS=1 "$DOTNET" "$CSHARPC_DLL" "$dg_proj" -o "$dg_dir/out/" > "$WORK/log" 2>&1; then
    run_expect_zero_raw "$dg_dir/actual" "$dg_dir/out/$gen_app$EXE_SUFFIX" || true
    check "$gen_app: CSHARPC_DELEGATE_GENERATORS=1 pre-pass" "$dg_dir/expected" "$dg_dir/actual"
  else
    echo "FAIL $gen_app: CSHARPC_DELEGATE_GENERATORS=1 pre-pass"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail+1))
  fi
done

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
