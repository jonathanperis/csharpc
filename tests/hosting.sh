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
# run by the same host (tests/hosting.sh --regen re-records them; it needs the NativeAOT toolchain).
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NuGetAudit=false
source "$ROOT/tests/platform.sh"
HOSTING="$ROOT/tests/projects/hosting"
REGEN=0; [[ "${1:-}" == "--regen" ]] && REGEN=1

if [[ $HOST_OS != linux && $HOST_OS != macos && $HOST_OS != windows ]]; then echo "SKIP native hosting: unsupported OS ($HOST_OS)"; exit 0; fi
if ! command -v clang > /dev/null; then echo "SKIP native hosting: no clang to build the host"; exit 0; fi

WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT
pass=0; fail=0

SHARED_NAME="libNativeExports.so"
STATIC_NAME="libNativeExports.a"
if [[ $HOST_OS == macos ]]; then
  SHARED_NAME="libNativeExports.dylib"
elif [[ $HOST_OS == windows ]]; then
  SHARED_NAME="NativeExports.dll"
  STATIC_NAME="NativeExports.lib"
fi

host_path() { # path -> path formatted for --flag:path on Windows MSYS2
  if [[ $HOST_OS == windows ]]; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

check() { # name expected actual
  if diff -u "$2" "$3" > "$WORK/diff"; then echo "PASS $1"; pass=$((pass + 1));
  else echo "FAIL $1"; sed 's/^/     /' "$WORK/diff" | head -30; fail=$((fail + 1)); fi
}
# A host linked against the library rather than loading it prints no dlsym lines.
linked_view() { grep -v -E '^host: [a-z_A-Z]+ (exported|absent)$' "$1"; }

fresh() { # a clean copy of the hosting projects
  rm -rf "$WORK/src"; cp -r "$HOSTING" "$WORK/src"; find "$WORK/src" -name bin -o -name obj | xargs rm -rf
}

case "$HOST_OS" in
  linux) clang -O1 -DHOST_DLOPEN "$HOSTING/host.c" -o "$WORK/host-dlopen" -ldl -pthread || { echo "FAIL native hosting: building the host"; exit 1; } ;;
  macos) clang -O1 -DHOST_DLOPEN "$HOSTING/host.c" -o "$WORK/host-dlopen" -pthread || { echo "FAIL native hosting: building the host"; exit 1; } ;;
  windows) clang -O1 -DHOST_DLOPEN "$HOSTING/host.c" -o "$WORK/host-dlopen.exe" || { echo "FAIL native hosting: building the host"; exit 1; } ;;
esac
clang -O1 -c "$HOSTING/hostmain.c" -o "$WORK/hostmain.o" || { echo "FAIL native hosting: building the host's main"; exit 1; }
# The CustomNativeMain program, run with two arguments; its exit code is the host's (Main's + 10).
run_split() { # output-file program
  "$2" first second > "$1" 2>&1; local code=$?
  if [[ $HOST_OS == windows ]]; then printf 'exit code %d\r\n' "$code" >> "$1"
  else printf 'exit code %d\n' "$code" >> "$1"; fi
}
# An assembly only IL tools write: its module constructor also has `ldnull; call GC.KeepAlive` and `newobj; call M(C)`.
"$DOTNET" run "$HOSTING/ModuleInit/gen-weaved.cs" -- "$WORK/Weaved.dll" > "$WORK/log" 2>&1 \
  || { echo "FAIL native hosting: writing Weaved.dll"; sed 's/^/     /' "$WORK/log" | head; exit 1; }

if [[ $REGEN == 1 ]]; then
  # The oracle: NativeAOT's library, loaded by the same host.
  fresh
  rid="$("$DOTNET" --info 2>/dev/null | sed -n "s/^ *RID: *//p" | tr -d '\r' | head -1)"
  "$DOTNET" publish "$WORK/src/NativeExports/NativeExports.csproj" -c Release -r "$rid" -p:PublishAot=true -o "$WORK/aot" -v quiet > "$WORK/log" 2>&1 \
    || { echo "FAIL regen: NativeAOT publish"; tail -20 "$WORK/log"; exit 1; }
  "$WORK/host-dlopen$EXE_SUFFIX" "$WORK/aot/$SHARED_NAME" | tr -d '\r' > "$HOSTING/native-exports.expected"
  echo "recorded tests/projects/hosting/native-exports.expected (NativeAOT, exit $?)"
  "$DOTNET" publish "$WORK/src/SplitInitApp/SplitInitApp.csproj" -c Release -r "$rid" \
    -p:PublishAot=true -p:HostMainObject="$WORK/hostmain.o" -o "$WORK/aot-split" -v quiet > "$WORK/log" 2>&1 \
    || { echo "FAIL regen: NativeAOT publish (CustomNativeMain)"; tail -20 "$WORK/log"; exit 1; }
  run_split "$HOSTING/split-init.expected" "$WORK/aot-split/SplitInitApp$EXE_SUFFIX"
  echo "recorded tests/projects/hosting/split-init.expected (NativeAOT)"
  "$DOTNET" publish "$WORK/src/ModuleInit/App/App.csproj" -c Release -r "$rid" \
    -p:PublishAot=true -p:WeavedPath="$WORK/Weaved.dll" -o "$WORK/aot-init" -v quiet > "$WORK/log" 2>&1 \
    || { echo "FAIL regen: NativeAOT publish (ModuleInit)"; tail -20 "$WORK/log"; exit 1; }
  "$WORK/aot-init/App$EXE_SUFFIX" | tr -d '\r' > "$HOSTING/module-init.expected"
  echo "recorded tests/projects/hosting/module-init.expected (NativeAOT, exit $?)"
  exit 0
fi

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "compiler build failed"; exit 1; }
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
TARGETS="$ROOT/src/Csharpc.Sdk/build/Csharpc.Sdk.targets"

# Derive Windows expectations: CRLF line endings, and NativeAOT parses GetCommandLineW() in NativeLib.
if [[ $HOST_OS == windows ]]; then
  EXPECTED="$WORK/native-exports.expected"
  sed 's/^host: args 0$/host: args 2/' "$HOSTING/native-exports.expected" | platform_expected > "$EXPECTED"
  sed 's/^host: args 0$/host: args 1/' "$HOSTING/native-exports.expected" | linked_view /dev/stdin | platform_expected > "$WORK/expected-linked"
  SPLIT_EXPECTED="$WORK/split-init.expected"
  platform_expected < "$HOSTING/split-init.expected" > "$SPLIT_EXPECTED"
  MODULE_EXPECTED="$WORK/module-init.expected"
  platform_expected < "$HOSTING/module-init.expected" > "$MODULE_EXPECTED"
else
  EXPECTED="$HOSTING/native-exports.expected"
  linked_view "$EXPECTED" > "$WORK/expected-linked"
  SPLIT_EXPECTED="$HOSTING/split-init.expected"
  MODULE_EXPECTED="$HOSTING/module-init.expected"
fi

# CustomNativeMain (--splitinit): the project, and the program as IL with ILC's options.
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/SplitInitApp/SplitInitApp.csproj" -p:HostMainObject="$(host_path "$WORK/hostmain.o")" -o "$WORK/split/" > "$WORK/log" 2>&1; then
  run_split "$WORK/actual" "$WORK/split/SplitInitApp$EXE_SUFFIX"; check "CustomNativeMain: the host's main calls __managed__Main and an export" "$SPLIT_EXPECTED" "$WORK/actual"
else echo "FAIL CustomNativeMain: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
fresh
if (cd "$WORK/src/SplitInitApp" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1) \
   && "$DOTNET" "$CSHARPC_DLL" --splitinit --generateunmanagedentrypoints:SplitInitApp --native-library "$WORK/hostmain.o" -O0 \
        "$WORK/src/SplitInitApp/bin/Release/net11.0/SplitInitApp.dll" -o "$WORK/split-il/SplitInitApp$EXE_SUFFIX" >> "$WORK/log" 2>&1; then
  run_split "$WORK/actual" "$WORK/split-il/SplitInitApp$EXE_SUFFIX"; check "--splitinit from IL (-O0)" "$SPLIT_EXPECTED" "$WORK/actual"
else echo "FAIL --splitinit from IL"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# Module initializers of every assembly, in NativeAOT's order: the projects folded into the program, then the program as IL
# (its references compiled from IL too).
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/ModuleInit/App/App.csproj" -p:WeavedPath="$(host_path "$WORK/Weaved.dll")" -o "$WORK/init/" > "$WORK/log" 2>&1; then
  run_expect_zero_raw "$WORK/actual" "$WORK/init/App$EXE_SUFFIX" || true; check "module initializers of every assembly: csharpc <project>" "$MODULE_EXPECTED" "$WORK/actual"
else echo "FAIL module initializers: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
fresh
if (cd "$WORK/src/ModuleInit/App" && "$DOTNET" build -c Release -v quiet -p:WeavedPath="$(host_path "$WORK/Weaved.dll")" > "$WORK/log" 2>&1) \
   && "$DOTNET" "$CSHARPC_DLL" "$WORK/src/ModuleInit/App/bin/Release/net11.0/App.dll" -o "$WORK/init-il/" >> "$WORK/log" 2>&1; then
  run_expect_zero_raw "$WORK/actual" "$WORK/init-il/App$EXE_SUFFIX" || true; check "module initializers of every assembly: the program as IL" "$MODULE_EXPECTED" "$WORK/actual"
else echo "FAIL module initializers: the program as IL"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

run_dlopen() { # name library
  if [[ ! -f "$2" ]]; then echo "FAIL $1: no $(basename "$2")"; fail=$((fail + 1)); return; fi
  "$WORK/host-dlopen$EXE_SUFFIX" "$2" > "$WORK/actual" 2>&1; local code=$?
  if [[ $code != 0 ]]; then
    if [[ $HOST_OS == windows ]]; then printf 'exit code %d\r\n' "$code" >> "$WORK/actual"
    else echo "exit code $code" >> "$WORK/actual"; fi
  fi
  check "$1" "$EXPECTED" "$WORK/actual"
}

# 1. The project (OutputType=Library: NativeLib=Shared, as NativeAOT defaults it), at -O2 (runtime LTO) and -O0.
for opt in -O2 -O0; do
  fresh
  if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" $opt -o "$WORK/shared$opt/" > "$WORK/log" 2>&1; then
    run_dlopen "NativeLib=Shared $opt: exports called by a C host" "$WORK/shared$opt/$SHARED_NAME"
    # Only the exports are in the dynamic symbol / export table (the runtime's symbols stay inside, also without runtime LTO).
    platform_exported_syms "$WORK/shared$opt/$SHARED_NAME" > "$WORK/dynsyms"
    printf '%s\n' lib_add lib_args lib_cdecl lib_churn lib_greet lib_point lib_triple > "$WORK/dynsyms.expected"
    check "NativeLib=Shared $opt: the exported symbols are the exports" "$WORK/dynsyms.expected" "$WORK/dynsyms"
  else echo "FAIL NativeLib=Shared $opt: csharpc <project>"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
done

# 2. The host linked against the shared library (including the import library on Windows).
if [[ $HOST_OS == windows ]]; then
  if [[ -f "$WORK/shared-O2/NativeExports.lib" ]] \
     && clang -O1 "$HOSTING/host.c" -o "$WORK/host-linked.exe" -L"$WORK/shared-O2" -lNativeExports > "$WORK/log" 2>&1; then
    PATH="$WORK/shared-O2:$PATH" run_expect_zero_raw "$WORK/actual" "$WORK/host-linked.exe" || true; check "NativeLib=Shared: a host linked against the library" "$WORK/expected-linked" "$WORK/actual"
  else echo "FAIL NativeLib=Shared: linking the host against the library"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail + 1)); fi
else
  if clang -O1 "$HOSTING/host.c" -o "$WORK/host-linked" -L"$WORK/shared-O2" -lNativeExports -Wl,-rpath,"$WORK/shared-O2" -pthread > "$WORK/log" 2>&1; then
    run_expect_zero_raw "$WORK/actual" "$WORK/host-linked" || true; check "NativeLib=Shared: a host linked against the library" "$WORK/expected-linked" "$WORK/actual"
  else echo "FAIL NativeLib=Shared: linking the host against the library"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail + 1)); fi
fi

# 3. NativeLib=Static: an archive the host links (with the system libraries).
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" -p:NativeLib=Static -o "$WORK/static/" > "$WORK/log" 2>&1 \
   && [[ -f "$WORK/static/$STATIC_NAME" ]]; then
  if [[ $HOST_OS == windows ]]; then
    link_ok=0
    clang -O1 "$HOSTING/host.c" -o "$WORK/host-static.exe" "$WORK/static/$STATIC_NAME" \
      -fuse-ld=lld -rtlib=compiler-rt -unwindlib=libunwind -static -lole32 -lws2_32 -lntdll -lbcrypt -lssp > "$WORK/log" 2>&1 && link_ok=1
  else
    link_ok=0
    clang -O1 "$HOSTING/host.c" -o "$WORK/host-static" "$WORK/static/$STATIC_NAME" -lm -ldl -pthread > "$WORK/log" 2>&1 && link_ok=1
  fi
  if [[ $link_ok == 1 ]]; then
    run_expect_zero_raw "$WORK/actual" "$WORK/host-static$EXE_SUFFIX" || true; check "NativeLib=Static: a host linked with the archive" "$WORK/expected-linked" "$WORK/actual"
  else echo "FAIL NativeLib=Static: linking the host"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
else echo "FAIL NativeLib=Static"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# 4. The library given as IL (what the SDK hands ILC): csharpc --nativelib NativeExports.dll, its referenced assembly from IL too.
fresh
if (cd "$WORK/src/NativeExports" && "$DOTNET" build -c Release -v quiet > "$WORK/log" 2>&1) \
   && "$DOTNET" "$CSHARPC_DLL" --nativelib "$WORK/src/NativeExports/bin/Release/net11.0/NativeExports.dll" -o "$WORK/il/$SHARED_NAME" >> "$WORK/log" 2>&1; then
  run_dlopen "NativeLib from IL: csharpc --nativelib NativeExports.dll" "$WORK/il/$SHARED_NAME"
else echo "FAIL NativeLib from IL"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# 5. dotnet publish -p:PublishCsharpc=true: the native library in the publish directory, named as NativeAOT names it.
fresh
if "$DOTNET" publish "$WORK/src/NativeExports/NativeExports.csproj" -c Release -p:PublishCsharpc=true "-p:CustomAfterMicrosoftCommonTargets=$(host_path "$TARGETS")" \
     "-p:CsharpcCompilerPath=$(host_path "$CSHARPC_DLL")" -o "$WORK/publish" > "$WORK/log" 2>&1; then
  run_dlopen "NativeLib: dotnet publish -p:PublishCsharpc=true" "$WORK/publish/$SHARED_NAME"
else echo "FAIL NativeLib: dotnet publish -p:PublishCsharpc=true"; grep -E "error" "$WORK/log" | head | sed 's/^/     /'; fail=$((fail + 1)); fi

# 6. --exportsfile and --generateunmanagedentrypoints (ILC's options): the referenced assembly's entry point too, hidden or not;
#    the exports file lists what is exported dynamically, as ILC writes it.
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" --generateunmanagedentrypoints:NativeExportsDep --export-unmanaged-entrypoints \
     --exportsfile:"$(host_path "$WORK/gen/lib.exports")" -o "$WORK/gen/" > "$WORK/log" 2>&1; then
  printf '%s\n' dep_value lib_add lib_args lib_cdecl lib_churn lib_greet lib_point lib_triple | sort > "$WORK/exports.expected.body"
  case "$HOST_OS" in
    linux) sed -n '3,$p' "$WORK/gen/lib.exports" | grep -E '^ +[A-Za-z_][A-Za-z_0-9]*;$' | tr -d ' ;' | sort > "$WORK/exports.body" ;;
    macos) grep -E '^_[A-Za-z_][A-Za-z_0-9]*$' "$WORK/gen/lib.exports" | sed 's/^_//' | sort > "$WORK/exports.body" ;;
    windows) tr -d '\r' < "$WORK/gen/lib.exports" | grep -E '^ +[A-Za-z_][A-Za-z_0-9]*$' | tr -d ' ' | sort > "$WORK/exports.body" ;;
  esac
  check "--exportsfile lists the exports (with --generateunmanagedentrypoints:NativeExportsDep)" "$WORK/exports.expected.body" "$WORK/exports.body"
  platform_exported_syms "$WORK/gen/$SHARED_NAME" | grep -qx 'dep_value' && { echo "PASS --generateunmanagedentrypoints: dep_value exported"; pass=$((pass+1)); } \
    || { echo "FAIL --generateunmanagedentrypoints: dep_value not exported"; fail=$((fail+1)); }
else echo "FAIL --generateunmanagedentrypoints"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi
fresh
if "$DOTNET" "$CSHARPC_DLL" "$WORK/src/NativeExports/NativeExports.csproj" --generateunmanagedentrypoints:NativeExportsDep,HIDDEN -o "$WORK/hidden/" > "$WORK/log" 2>&1; then
  if platform_exported_syms "$WORK/hidden/$SHARED_NAME" | grep -qx 'dep_value'; then echo "FAIL ,HIDDEN: dep_value is exported"; fail=$((fail+1));
  else echo "PASS ,HIDDEN: dep_value is not in the export table"; pass=$((pass+1)); fi
else echo "FAIL ,HIDDEN"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1)); fi

# 7. Diagnostics: two methods exporting one symbol; NativeLib where csharpc can't build one yet.
mkdir -p "$WORK/diag"
cat > "$WORK/diag/dup.cs" <<'CS'
using System.Runtime.InteropServices;
public static class A { [UnmanagedCallersOnly(EntryPoint = "same")] public static int F() => 1; }
public static class B { [UnmanagedCallersOnly(EntryPoint = "same")] public static int G() => 2; }
CS
"$DOTNET" "$CSHARPC_DLL" --nativelib "$WORK/diag/dup.cs" -o "$WORK/diag/$SHARED_NAME" > "$WORK/log" 2>&1; code=$?
if [[ $code == 1 ]] && grep -q "error CSLLVM0011: two \[UnmanagedCallersOnly\] methods export the symbol 'same'" "$WORK/log"; then
  echo "PASS diagnostic: two exports with one name"; pass=$((pass+1))
else echo "FAIL diagnostic: two exports with one name (exit $code)"; sed 's/^/     /' "$WORK/log" | head; fail=$((fail+1)); fi

# 8. Hosted CustomNativeMain argv code page (CP_ACP on Windows) and binary stdin reads (Ctrl+Z and CRLF preserved).
mkdir -p "$WORK/hosted-io"
cat > "$WORK/hosted-io/host.c" <<'C'
#ifdef _WIN32
#include <windows.h>
#endif
#include <stdio.h>
#include <string.h>

int __managed__Main(int argc, char** argv);

int main(int argc, char** argv) {
    if (argc < 2) return 2;
    if (strcmp(argv[1], "argv") == 0) {
#ifdef _WIN32
        const wchar_t* sample = L"caf\u00e9";
        char mb[16];
        BOOL used_default = FALSE;
        UINT acp = GetACP();
        DWORD flags = (acp == CP_UTF8 || acp == 54936) ? 0 : WC_NO_BEST_FIT_CHARS;
        BOOL* p_used = (acp == CP_UTF8 || acp == 54936) ? NULL : &used_default;
        int len = WideCharToMultiByte(CP_ACP, flags, sample, -1, mb, (int)sizeof mb, NULL, p_used);
        char fallback[] = "cafe";
        char* arg = (len > 0 && !used_default) ? mb : fallback;
        const wchar_t* exp = (len > 0 && !used_default) ? sample : L"cafe";
        printf("expected:");
        for (size_t i = 0; exp[i]; i++) printf("%s%04X", i ? "," : "", (unsigned)exp[i]);
        printf("\n");
        fflush(stdout);
        char* child_argv[] = { argv[0], arg, NULL };
        return __managed__Main(2, child_argv);
#else
        printf("expected:0063,0061,0066,00E9\n");
        fflush(stdout);
        char arg[] = "caf\xc3\xa9";
        char* child_argv[] = { argv[0], arg, NULL };
        return __managed__Main(2, child_argv);
#endif
    }
    return __managed__Main(argc, argv);
}
C
cat > "$WORK/hosted-io/Program.cs" <<'CS'
using System;
using System.IO;
using System.Text;

public static class Program
{
    static string Hex(string s)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(((int)s[i]).ToString("X4"));
        }
        return sb.ToString();
    }

    static int Main(string[] args)
    {
        if (args.Length != 1) return 1;
        switch (args[0])
        {
            case "read1":
                int a = Console.Read(), b = Console.Read(), c = Console.Read(), d = Console.Read();
                Console.WriteLine($"read:{a},{b},{c},{d}");
                Console.WriteLine("rest:" + Hex(Console.In.ReadToEnd()));
                return 0;
            case "read2":
                Console.WriteLine("line:" + Hex(Console.ReadLine() ?? "<null>"));
                TextReader r = Console.In;
                Console.WriteLine("rest:" + Hex(r.ReadToEnd()));
                return 0;
            default:
                Console.WriteLine("args:" + Hex(args[0]));
                Console.WriteLine("cmdline:" + Hex(Environment.GetCommandLineArgs()[1]));
                return 0;
        }
    }
}
CS
if clang -O1 -Wall -Wextra -c "$WORK/hosted-io/host.c" -o "$WORK/hosted-io/host.o" > "$WORK/log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --splitinit --native-library "$WORK/hosted-io/host.o" \
        "$WORK/hosted-io/Program.cs" -o "$WORK/hosted-io/app$EXE_SUFFIX" >> "$WORK/log" 2>&1; then
  run_expect_zero_raw "$WORK/actual" "$WORK/hosted-io/app$EXE_SUFFIX" argv || true
  expected_hex="0063,0061,0066,00E9"
  if grep -q '^expected:0063,0061,0066,0065' "$WORK/actual"; then expected_hex="0063,0061,0066,0065"; fi
  printf 'expected:%s\nargs:%s\ncmdline:%s\n' "$expected_hex" "$expected_hex" "$expected_hex" | platform_expected > "$WORK/hosted-argv.expected"
  check "CustomNativeMain: non-ASCII argv encoding" "$WORK/hosted-argv.expected" "$WORK/actual"

  printf 'A\r\n\032B\r\n' | run_expect_zero_raw "$WORK/actual" "$WORK/hosted-io/app$EXE_SUFFIX" read1 || true
  printf 'read:65,13,10,26\nrest:0042,000D,000A\n' | platform_expected > "$WORK/hosted-read1.expected"
  check "CustomNativeMain: Console.Read and Console.In.ReadToEnd preserve CRLF and Ctrl+Z" "$WORK/hosted-read1.expected" "$WORK/actual"

  printf 'hi\032there\r\nrest\r\n' | run_expect_zero_raw "$WORK/actual" "$WORK/hosted-io/app$EXE_SUFFIX" read2 || true
  printf 'line:0068,0069,001A,0074,0068,0065,0072,0065\nrest:0072,0065,0073,0074,000D,000A\n' | platform_expected > "$WORK/hosted-read2.expected"
  check "CustomNativeMain: Console.ReadLine and stored TextReader.ReadToEnd preserve CRLF and Ctrl+Z" "$WORK/hosted-read2.expected" "$WORK/actual"
else
  echo "FAIL CustomNativeMain: hosted argv and stdin test build"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1))
fi

# ── P/Invoke ref/out/in blittable LPArray CoTaskMem ownership (regression for malloc/CoTaskMemFree mismatch & in-only leak) ──
mkdir -p "$WORK/pinvoke-cotask"
cat > "$WORK/pinvoke-cotask/native.c" <<'C'
#include <stdlib.h>
#include <stdint.h>
#ifdef _WIN32
#include <windows.h>
#include <objbase.h>
static void* cotask_alloc(size_t n) { return CoTaskMemAlloc(n); }
static void cotask_free(void* p) { CoTaskMemFree(p); }
#else
static void* cotask_alloc(size_t n) { return malloc(n); }
static void cotask_free(void* p) { free(p); }
#endif

int pinvoke_in_ref_array(int32_t** arr, int32_t len) {
    if (!arr || !*arr) return -1;
    int s = 0;
    for (int i = 0; i < len; i++) s += (*arr)[i];
    return s;
}

int pinvoke_ref_array_passthrough(int32_t** arr, int32_t* len) {
    if (!arr || !*arr || !len) return -1;
    for (int i = 0; i < *len; i++) (*arr)[i] += 10;
    return *len;
}

int pinvoke_ref_array_replace(int32_t** arr, int32_t* len) {
    if (!arr || !len) return -1;
    if (*arr) cotask_free(*arr);
    int32_t n = 3;
    int32_t* buf = (int32_t*)cotask_alloc((size_t)n * sizeof(int32_t));
    if (!buf) return -2;
    buf[0] = 7; buf[1] = 8; buf[2] = 9;
    *arr = buf;
    *len = n;
    return 1;
}

int pinvoke_out_array(int32_t** arr, int32_t* len) {
    if (!arr || !len) return -1;
    int32_t n = 2;
    int32_t* buf = (int32_t*)cotask_alloc((size_t)n * sizeof(int32_t));
    if (!buf) return -2;
    buf[0] = 42; buf[1] = 43;
    *arr = buf;
    *len = n;
    return 1;
}
C
cat > "$WORK/pinvoke-cotask/Program.cs" <<'CS'
using System;
using System.Runtime.InteropServices;

static class Native
{
    [DllImport("__Internal", EntryPoint = "pinvoke_in_ref_array")]
    public static extern int InRefArray([In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ref int[] arr, int len);

    [DllImport("__Internal", EntryPoint = "pinvoke_ref_array_passthrough")]
    public static extern int RefPassThrough([In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ref int[] arr, ref int len);

    [DllImport("__Internal", EntryPoint = "pinvoke_ref_array_replace")]
    public static extern int RefReplace([In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ref int[] arr, ref int len);

    [DllImport("__Internal", EntryPoint = "pinvoke_out_array")]
    public static extern int OutArray([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] out int[] arr, out int len);
}

class Program
{
    static void Main()
    {
        int[] a = [1, 2, 3, 4];
        int s = 0;
        for (int i = 0; i < 16; i++) s = Native.InRefArray(ref a, a.Length);
        Console.WriteLine($"in:{s}");

        int[] b = [1, 2];
        int blen = b.Length;
        int br = Native.RefPassThrough(ref b, ref blen);
        Console.WriteLine($"pass:{br}:{string.Join(",", b)}");

        int[] c = [1, 2];
        int clen = c.Length;
        int cr = Native.RefReplace(ref c, ref clen);
        Console.WriteLine($"replace:{cr}:{string.Join(",", c)}");

        int dr = Native.OutArray(out int[] d, out int dlen);
        Console.WriteLine($"out:{dr}:{dlen}:{string.Join(",", d)}");
    }
}
CS
if clang -O1 -Wall -Wextra -c "$WORK/pinvoke-cotask/native.c" -o "$WORK/pinvoke-cotask/native.o" > "$WORK/log" 2>&1 \
   && "$DOTNET" "$CSHARPC_DLL" --native-library "$WORK/pinvoke-cotask/native.o" \
        "$WORK/pinvoke-cotask/Program.cs" -o "$WORK/pinvoke-cotask/app$EXE_SUFFIX" >> "$WORK/log" 2>&1; then
  "$WORK/pinvoke-cotask/app$EXE_SUFFIX" > "$WORK/actual" 2>&1
  printf 'in:10\npass:2:11,12\nreplace:1:7,8,9\nout:1:2:42,43\n' | platform_expected > "$WORK/pinvoke-cotask.expected"
  check "P/Invoke: ref/in/out LPArray CoTaskMem ownership" "$WORK/pinvoke-cotask.expected" "$WORK/actual"
else
  echo "FAIL P/Invoke: ref/in/out LPArray CoTaskMem ownership build"; sed 's/^/     /' "$WORK/log" | head -20; fail=$((fail + 1))
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
