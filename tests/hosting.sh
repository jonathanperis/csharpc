#!/usr/bin/env bash
# Native hosting (#294, docs/04-runtime.md "Native hosting"): csharpc output entered by a C host instead of its own main.
#
#   tests/projects/hosting/NativeExports   a library (NativeLib=Shared) whose [UnmanagedCallersOnly(EntryPoint)] methods the
#                                          host calls (tests/projects/hosting/host.c): before anything initialized the
#                                          runtime, from the host's main thread and from a thread of its own
#   tests/projects/hosting/SplitInitApp    CustomNativeMain (--splitinit): the host's main (hostmain.c) calls the program's
#                                          export, then __managed__Main, then the export again
#   tests/projects/hosting/ModuleInit      module initializers of every assembly (project references, an IL-only
#                                          assembly written by gen-weaved.cs), run at startup in NativeAOT's order
#
# Each output is compared with tests/projects/hosting/<name>.expected, recorded from a NativeAOT publish of the same project
# run by the same host (tests/hosting.sh --regen re-records them; it needs the NativeAOT toolchain). Linux only for now.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
source "$ROOT/tests/platform.sh"
HOSTING="$ROOT/tests/projects/hosting"
REGEN=0; [[ "${1:-}" == "--regen" ]] && REGEN=1

# NativeLib: Linux only so far (a diagnostic elsewhere); CustomNativeMain also on macOS.
if [[ $HOST_OS != linux && $HOST_OS != macos ]]; then echo "SKIP native hosting: Linux and macOS only so far"; exit 0; fi
if ! command -v clang > /dev/null; then echo "SKIP native hosting: no clang to build the host"; exit 0; fi

WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
pass=0; fail=0

check() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then echo "PASS $1"; pass=$((pass + 1));
  else echo "FAIL $1"; sed 's/^/     /' "$WORK/diff" | head -30; fail=$((fail + 1)); fi
}
# A host linked against the library rather than loading it prints no dlsym lines.
linked_view() { grep -v -E '^host: [a-z_A-Z]+ (exported|absent)$' "$1"; }

fresh() { # a clean copy of the hosting projects
  rm -rf "$WORK/src"; cp -r "$HOSTING" "$WORK/src"; find "$WORK/src" -name bin -o -name obj | xargs rm -rf
}

if [[ $HOST_OS == linux ]]; then
  clang -O1 -DHOST_DLOPEN "$HOSTING/host.c" -o "$WORK/host-dlopen" -ldl -pthread || { echo "FAIL native hosting: building the host"; exit 1; }
fi
clang -O1 -c "$HOSTING/hostmain.c" -o "$WORK/hostmain.o" || { echo "FAIL native hosting: building the host's main"; exit 1; }
# The CustomNativeMain program, run with two arguments; its exit code is the host's (Main's + 10).
run_split() { # output-file program
  "$2" first second > "$1" 2>&1; echo "exit code $?" >> "$1"
}
# An assembly only IL tools write: its module constructor also has `ldnull; call GC.KeepAlive` and `newobj; call M(C)`.
"$DOTNET" run "$HOSTING/ModuleInit/gen-weaved.cs" -- "$WORK/Weaved.dll" > "$WORK/log" 2>&1 \
  || { echo "FAIL native hosting: writing Weaved.dll"; sed 's/^/     /' "$WORK/log" | head; exit 1; }

if [[ $REGEN == 1 ]]; then
  # The oracle: NativeAOT's library, loaded by the same host.
  fresh
  "$DOTNET" publish "$WORK/src/NativeExports/NativeExports.csproj" -c Release -r "$("$DOTNET" --info 2>/dev/null | sed -n "s/^ *RID: *//p" | head -1)" -p:PublishAot=true -o "$WORK/aot" -v quiet > "$WORK/log" 2>&1 \
    || { echo "FAIL regen: NativeAOT publish"; tail -20 "$WORK/log"; exit 1; }
  "$WORK/host-dlopen" "$WORK/aot/libNativeExports.so" > "$HOSTING/native-exports.expected"
  echo "recorded tests/projects/hosting/native-exports.expected (NativeAOT, exit $?)"
  "$DOTNET" publish "$WORK/src/SplitInitApp/SplitInitApp.csproj" -c Release -r "$("$DOTNET" --info 2>/dev/null | sed -n "s/^ *RID: *//p" | head -1)" \
    -p:PublishAot=true -p:HostMainObject="$WORK/hostmain.o" -o "$WORK/aot-split" -v quiet > "$WORK/log" 2>&1 \
    || { echo "FAIL regen: NativeAOT publish (CustomNativeMain)"; tail -20 "$WORK/log"; exit 1; }
  run_split "$HOSTING/split-init.expected" "$WORK/aot-split/SplitInitApp"
  echo "recorded tests/projects/hosting/split-init.expected (NativeAOT)"
  "$DOTNET" publish "$WORK/src/ModuleInit/App/App.csproj" -c Release -r "$("$DOTNET" --info 2>/dev/null | sed -n "s/^ *RID: *//p" | head -1)" \
    -p:PublishAot=true -p:WeavedPath="$WORK/Weaved.dll" -o "$WORK/aot-init" -v quiet > "$WORK/log" 2>&1 \
    || { echo "FAIL regen: NativeAOT publish (ModuleInit)"; tail -20 "$WORK/log"; exit 1; }
  "$WORK/aot-init/App" > "$HOSTING/module-init.expected"
  echo "recorded tests/projects/hosting/module-init.expected (NativeAOT, exit $?)"
  exit 0
fi

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.Sdk.targets"
EXPECTED="$HOSTING/native-exports.expected"
SPLIT_EXPECTED="$HOSTING/split-init.expected"

# CustomNativeMain (--splitinit): the project, and the program as IL with ILC's options.
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/SplitInitApp/SplitInitApp.csproj" -p:HostMainObject="$WORK/hostmain.o" -o "$WORK/split/" > "$WORK/log" 2>&1; then
  run_split "$WORK/actual" "$WORK/split/SplitInitApp"; check "CustomNativeMain: the host's main calls __managed__Main and an export" "$SPLIT_EXPECTED" "$WORK/actual"
else echo "FAIL CustomNativeMain: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
fresh
if (cd "$WORK/src/SplitInitApp" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1) \
   && "$DOTNET" "$CSHARPC_DLL" --splitinit --generateunmanagedentrypoints:SplitInitApp --native-library "$WORK/hostmain.o" -O0 \
        "$WORK/src/SplitInitApp/bin/Release/net11.0/SplitInitApp.dll" -o "$WORK/split-il/SplitInitApp" >> "$WORK/log" 2>&1; then
  run_split "$WORK/actual" "$WORK/split-il/SplitInitApp"; check "--splitinit from IL (-O0)" "$SPLIT_EXPECTED" "$WORK/actual"
else echo "FAIL --splitinit from IL"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# Module initializers of every assembly, in NativeAOT's order: the projects folded into the program, then the program as IL
# (its references compiled from IL too).
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/ModuleInit/App/App.csproj" -p:WeavedPath="$WORK/Weaved.dll" -o "$WORK/init/" > "$WORK/log" 2>&1; then
  "$WORK/init/App" > "$WORK/actual" 2>&1; check "module initializers of every assembly: csharpc <project>" "$HOSTING/module-init.expected" "$WORK/actual"
else echo "FAIL module initializers: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
fresh
if (cd "$WORK/src/ModuleInit/App" && "$DOTNET" build -c Release -v quiet -p:WeavedPath="$WORK/Weaved.dll" > "$WORK/log" 2>&1) \
   && "$DOTNET" "$CSHARPC_DLL" "$WORK/src/ModuleInit/App/bin/Release/net11.0/App.dll" -o "$WORK/init-il/" >> "$WORK/log" 2>&1; then
  "$WORK/init-il/App" > "$WORK/actual" 2>&1; check "module initializers of every assembly: the program as IL" "$HOSTING/module-init.expected" "$WORK/actual"
else echo "FAIL module initializers: the program as IL"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

if [[ $HOST_OS != linux ]]; then
  echo; echo "$pass passed, $fail failed (NativeLib: Linux only)"
  [[ $fail == 0 ]]; exit
fi
linked_view "$EXPECTED" > "$WORK/expected-linked"

run_dlopen() { # name library
  if [[ ! -f "$2" ]]; then echo "FAIL $1: no $(basename "$2")"; fail=$((fail + 1)); return; fi
  "$WORK/host-dlopen" "$2" > "$WORK/actual" 2>&1; local code=$?
  [[ $code == 0 ]] || echo "exit code $code" >> "$WORK/actual"
  check "$1" "$EXPECTED" "$WORK/actual"
}

# 1. The project (OutputType=Library: NativeLib=Shared, as NativeAOT defaults it), at -O2 (runtime LTO) and -O0.
for opt in -O2 -O0; do
  fresh
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" $opt -o "$WORK/shared$opt/" > "$WORK/log" 2>&1; then
    run_dlopen "NativeLib=Shared $opt: exports called by a C host (dlopen)" "$WORK/shared$opt/libNativeExports.so"
    # Only the exports are in the dynamic symbol table (the runtime's symbols stay inside, also without runtime LTO).
    nm -D --defined-only "$WORK/shared$opt/libNativeExports.so" | awk '{sub(/@.*/, "", $3); print $3}' | sort > "$WORK/dynsyms"
    printf '%s\n' lib_add lib_args lib_cdecl lib_churn lib_greet lib_point lib_triple > "$WORK/dynsyms.expected"
    check "NativeLib=Shared $opt: the dynamic symbols are the exports" "$WORK/dynsyms.expected" "$WORK/dynsyms"
  else echo "FAIL NativeLib=Shared $opt: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
done

# 2. The host linked against the shared library.
if clang -O1 "$HOSTING/host.c" -o "$WORK/host-linked" -L"$WORK/shared-O2" -lNativeExports -Wl,-rpath,"$WORK/shared-O2" -pthread > "$WORK/log" 2>&1; then
  "$WORK/host-linked" > "$WORK/actual" 2>&1; check "NativeLib=Shared: a host linked against the library" "$WORK/expected-linked" "$WORK/actual"
else echo "FAIL NativeLib=Shared: linking the host against the library"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail + 1)); fi

# 3. NativeLib=Static: an archive the host links (with the system libraries).
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" -p:NativeLib=Static -o "$WORK/static/" > "$WORK/log" 2>&1 \
   && [[ -f "$WORK/static/libNativeExports.a" ]] \
   && clang -O1 "$HOSTING/host.c" -o "$WORK/host-static" "$WORK/static/libNativeExports.a" -lm -ldl -pthread > "$WORK/log" 2>&1; then
  "$WORK/host-static" > "$WORK/actual" 2>&1; check "NativeLib=Static: a host linked with the archive" "$WORK/expected-linked" "$WORK/actual"
else echo "FAIL NativeLib=Static"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# 4. The library given as IL (what the SDK hands ILC): csharpc --nativelib NativeExports.dll, its referenced assembly from IL too.
fresh
if (cd "$WORK/src/NativeExports" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1) \
   && "$DOTNET" "$CSHARPC_DLL" --nativelib "$WORK/src/NativeExports/bin/Release/net11.0/NativeExports.dll" -o "$WORK/il/libNativeExports.so" >> "$WORK/log" 2>&1; then
  run_dlopen "NativeLib from IL: csharpc --nativelib NativeExports.dll" "$WORK/il/libNativeExports.so"
else echo "FAIL NativeLib from IL"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# 5. dotnet publish -p:PublishCsharpc=true: the native library in the publish directory, named as NativeAOT names it.
fresh
if "$DOTNET" publish "$WORK/src/NativeExports/NativeExports.csproj" -c Release -p:PublishCsharpc=true "-p:CustomAfterMicrosoftCommonTargets=$TARGETS" \
     "-p:CsharpcCompilerPath=$CSHARPC_DLL" -o "$WORK/publish" > "$WORK/log" 2>&1; then
  run_dlopen "NativeLib: dotnet publish -p:PublishCsharpc=true" "$WORK/publish/libNativeExports.so"
else echo "FAIL NativeLib: dotnet publish -p:PublishCsharpc=true"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail + 1)); fi

# 6. --exportsfile and --generateunmanagedentrypoints (ILC's options): the referenced assembly's entry point too, hidden or not;
#    the exports file lists what is exported dynamically, as ILC writes it.
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" --generateunmanagedentrypoints:NativeExportsDep --export-unmanaged-entrypoints \
     --exportsfile:"$WORK/gen/lib.exports" -o "$WORK/gen/" > "$WORK/log" 2>&1; then
  for name in lib_add lib_point lib_triple lib_args lib_churn lib_greet lib_cdecl dep_value; do printf '        %s;\n' "$name"; done | sort >> "$WORK/exports.expected.body"
  sed -n '3,$p' "$WORK/gen/lib.exports" | grep -E '^ +[A-Za-z_][A-Za-z_0-9]*;$' | sort > "$WORK/exports.body"
  check "--exportsfile lists the exports (with --generateunmanagedentrypoints:NativeExportsDep)" "$WORK/exports.expected.body" "$WORK/exports.body"
  nm -D --defined-only "$WORK/gen/libNativeExports.so" | grep -qE ' dep_value(@|$)' && { echo "PASS --generateunmanagedentrypoints: dep_value exported"; pass=$((pass+1)); } \
    || { echo "FAIL --generateunmanagedentrypoints: dep_value not exported"; fail=$((fail+1)); }
else echo "FAIL --generateunmanagedentrypoints"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" --generateunmanagedentrypoints:NativeExportsDep,HIDDEN -o "$WORK/hidden/" > "$WORK/log" 2>&1; then
  if nm -D --defined-only "$WORK/hidden/libNativeExports.so" | grep -qE ' dep_value(@|$)'; then echo "FAIL ,HIDDEN: dep_value is exported"; fail=$((fail+1));
  else echo "PASS ,HIDDEN: dep_value is not in the dynamic symbol table"; pass=$((pass+1)); fi
else echo "FAIL ,HIDDEN"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# 7. Diagnostics: two methods exporting one symbol; NativeLib where csharpc can't build one yet.
mkdir -p "$WORK/diag"
cat > "$WORK/diag/dup.cs" <<'CS'
using System.Runtime.InteropServices;
public static class A { [UnmanagedCallersOnly(EntryPoint = "same")] public static int F() => 1; }
public static class B { [UnmanagedCallersOnly(EntryPoint = "same")] public static int G() => 2; }
CS
"$DOTNET" "$CSHARPC_DLL" --nativelib "$WORK/diag/dup.cs" -o "$WORK/diag/libdup.so" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "error CSLLVM0011: two \[UnmanagedCallersOnly\] methods export the symbol 'same'" "$WORK/log"; then
  echo "PASS diagnostic: two exports with one name"; pass=$((pass+1))
else echo "FAIL diagnostic: two exports with one name (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
