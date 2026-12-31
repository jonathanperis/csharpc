#!/usr/bin/env bash
# Smoke-test a packed Csharpc.Sdk.<version>.nupkg end-to-end:
#   1. Layout, license metadata, zero PDBs, pure-IL Roslyn size (< 10 MiB)
#   2. UseCsharpc=true and PublishCsharpc=true from an isolated local-only feed
#   3. NativeLib=Shared via PublishCsharpc=true
#   4. PublishAot=true + UseCsharpcPublishAot=true (set CSHARPC_SMOKE_SKIP_PUBLISHAOT=1 to skip)
#   5. Optional host LibLLVM pack (runtime.<rid>.Csharpc.LibLLVM.<ver>.nupkg): layout, explicit PackageReference, and auto-provisioning
#
# Usage:
#   tools/smoke-sdk.sh <path/to/Csharpc.Sdk.<version>.nupkg> [path/to/runtime.<rid>.Csharpc.LibLLVM.<version>.nupkg]
set -euo pipefail
NUPKG="${1:?usage: smoke-sdk.sh <path/to/Csharpc.Sdk.<version>.nupkg> [llvm-nupkg]}"
LLVM_NUPKG="${2:-${CSHARPC_SMOKE_LLVM_NUPKG:-}}"
test -f "$NUPKG" || { echo "smoke-sdk: missing package '$NUPKG'" >&2; exit 1; }
NUPKG="$(cd "$(dirname "$NUPKG")" && pwd)/$(basename "$NUPKG")"
if [[ -n "$LLVM_NUPKG" ]]; then
  test -f "$LLVM_NUPKG" || { echo "smoke-sdk: missing LibLLVM package '$LLVM_NUPKG'" >&2; exit 1; }
  LLVM_NUPKG="$(cd "$(dirname "$LLVM_NUPKG")" && pwd)/$(basename "$LLVM_NUPKG")"
fi
PKG_NAME="$(basename "$NUPKG")"
if [[ ! $PKG_NAME =~ ^Csharpc\.Sdk\.(.+)\.nupkg$ ]]; then
  echo "smoke-sdk: unexpected package filename '$PKG_NAME' (expected Csharpc.Sdk.<version>.nupkg)" >&2
  exit 2
fi
VERSION="${BASH_REMATCH[1]}"

TMP_BASE="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
mkdir -p "$TMP_BASE"
WORK="$(mktemp -d "${TMP_BASE%/}/csharpc-sdk-smoke.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

uname_s="$(uname -s)"
uname_m="$(uname -m)"
case "$uname_s/$uname_m" in
  Linux/x86_64)  RID=linux-x64; EXE_SUFFIX=""; LIB_PREFIX="lib"; LIB_EXT=".so" ;;
  Linux/aarch64) RID=linux-arm64; EXE_SUFFIX=""; LIB_PREFIX="lib"; LIB_EXT=".so" ;;
  Darwin/arm64)  RID=osx-arm64; EXE_SUFFIX=""; LIB_PREFIX="lib"; LIB_EXT=".dylib" ;;
  MINGW*|MSYS*|CYGWIN*)
    case "$(dotnet --info)" in *win-arm64*) RID=win-arm64 ;; *) RID=win-x64 ;; esac
    EXE_SUFFIX=".exe"; LIB_PREFIX=""; LIB_EXT=".dll" ;;
  *) echo "smoke-sdk: unsupported host $uname_s/$uname_m" >&2; exit 2 ;;
esac

win_path() {
  if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

is_native_binary() {
  local path="$1"
  if command -v file >/dev/null 2>&1; then
    file "$path" | grep -qE "ELF|Mach-O|PE32\+" && ! grep -aq "You must install or update .NET" "$path"
  else
    ! grep -aq "You must install or update .NET" "$path"
  fi
}

# ---- 1. Package layout & hygiene ----
echo "smoke-sdk: [1/4] checking package layout and hygiene ($PKG_NAME)"
if command -v python3 >/dev/null 2>&1; then
  python3 - "$NUPKG" <<'PY'
import sys, zipfile

path = sys.argv[1]
required = [
    "README.md",
    "Csharpc.Sdk.nuspec",
    "build/Csharpc.Common.targets",
    "build/Csharpc.Sdk.props",
    "build/Csharpc.Sdk.targets",
    "build/Csharpc.Sdk.Version.props",
    "build/Csharpc.PublishAot.targets",
    "build/Csharpc.PublishAot.Overrides.targets",
    "build/Csharpc.PublishAot.Implementation.targets",
    "build/Csharpc.NativeAot.targets",
    "tools/csharpc/csharpc.dll",
    "tools/csharpc/CsharpcUpstream.dll",
    "tools/csharpc/upstream32/CsharpcUpstream.dll",
    "licenses/LICENSE",
    "licenses/THIRD-PARTY-NOTICES.md",
]
with zipfile.ZipFile(path, "r") as zf:
    names = set(zf.namelist())
    missing = [r for r in required if r not in names]
    if missing:
        sys.exit(f"smoke-sdk: missing required entries: {missing}")
    pdbs = sorted(n for n in names if n.lower().endswith(".pdb"))
    if pdbs:
        sys.exit(f"smoke-sdk: unexpected PDB files in package: {pdbs}")
    roslyn_info = zf.getinfo("tools/csharpc/Microsoft.CodeAnalysis.CSharp.dll")
    limit = 10 * 1024 * 1024
    if roslyn_info.file_size >= limit:
        sys.exit(
            f"smoke-sdk: Microsoft.CodeAnalysis.CSharp.dll is {roslyn_info.file_size} bytes "
            f"(>= {limit}); ReadyToRun machine code may have leaked into the package"
        )
    nuspec = zf.read("Csharpc.Sdk.nuspec").decode("utf-8")
    want_license = '<license type="expression">MIT</license>'
    if want_license not in nuspec:
        sys.exit(f"smoke-sdk: Csharpc.Sdk.nuspec missing {want_license}")
    print(f"smoke-sdk: [1/4] layout OK (Roslyn={roslyn_info.file_size} bytes, {len(names)} entries)")
PY
else
  unzip -Z1 "$NUPKG" > "$WORK/entries.txt"
  for req in \
    "README.md" \
    "Csharpc.Sdk.nuspec" \
    "build/Csharpc.Common.targets" \
    "build/Csharpc.Sdk.props" \
    "build/Csharpc.Sdk.targets" \
    "build/Csharpc.Sdk.Version.props" \
    "build/Csharpc.PublishAot.targets" \
    "build/Csharpc.PublishAot.Overrides.targets" \
    "build/Csharpc.PublishAot.Implementation.targets" \
    "build/Csharpc.NativeAot.targets" \
    "tools/csharpc/csharpc.dll" \
    "tools/csharpc/CsharpcUpstream.dll" \
    "tools/csharpc/upstream32/CsharpcUpstream.dll" \
    "licenses/LICENSE" \
    "licenses/THIRD-PARTY-NOTICES.md"; do
    grep -qxF "$req" "$WORK/entries.txt" || { echo "smoke-sdk: missing required entry '$req'" >&2; exit 1; }
  done
  if grep -iq '\.pdb$' "$WORK/entries.txt"; then
    echo "smoke-sdk: unexpected PDB files in package:" >&2
    grep -i '\.pdb$' "$WORK/entries.txt" >&2
    exit 1
  fi
  roslyn_bytes="$(unzip -l "$NUPKG" "tools/csharpc/Microsoft.CodeAnalysis.CSharp.dll" | awk '$4 == "tools/csharpc/Microsoft.CodeAnalysis.CSharp.dll" { print $1 }')"
  test -n "$roslyn_bytes" && (( roslyn_bytes < 10485760 )) || {
    echo "smoke-sdk: Microsoft.CodeAnalysis.CSharp.dll size '$roslyn_bytes' >= 10 MiB" >&2
    exit 1
  }
  unzip -p "$NUPKG" "Csharpc.Sdk.nuspec" | grep -qF '<license type="expression">MIT</license>' || {
    echo "smoke-sdk: Csharpc.Sdk.nuspec missing MIT license expression" >&2
    exit 1
  }
  echo "smoke-sdk: [1/4] layout OK (Roslyn=${roslyn_bytes} bytes)"
fi

mkdir -p "$WORK/feed" "$WORK/pkgs-local" "$WORK/pkgs-aot"
cp "$NUPKG" "$WORK/feed/"
if [[ -n "$LLVM_NUPKG" ]]; then
  echo "smoke-sdk: checking LibLLVM pack layout ($(basename "$LLVM_NUPKG"))"
  python3 - "$LLVM_NUPKG" "$RID" <<'PY'
import sys, zipfile
path, rid = sys.argv[1], sys.argv[2]
pkg_id = f"runtime.{rid}.Csharpc.LibLLVM"
with zipfile.ZipFile(path, "r") as zf:
    names = set(zf.namelist())
    for req in (f"{pkg_id}.nuspec", f"buildTransitive/{pkg_id}.props", "licenses/LLVM-LICENSE.TXT", "README.md"):
        if req not in names:
            sys.exit(f"smoke-sdk: LibLLVM pack missing '{req}'")
    native_prefix = f"runtimes/{rid}/native/"
    natives = [n for n in names if n.startswith(native_prefix)]
    if not natives:
        sys.exit(f"smoke-sdk: LibLLVM pack missing files under '{native_prefix}'")
    if any(n.lower().endswith(".pdb") for n in names):
        sys.exit("smoke-sdk: unexpected PDB file in LibLLVM pack")
    props = zf.read(f"buildTransitive/{pkg_id}.props").decode("utf-8")
    if "IsOSPlatform" not in props or "ProcessArchitecture" not in props or "RuntimeIdentifier" in props:
        sys.exit(f"smoke-sdk: LibLLVM props must guard strictly by host OS/arch (not RuntimeIdentifier): {props}")
    nuspec = zf.read(f"{pkg_id}.nuspec").decode("utf-8")
    if "Apache-2.0 WITH LLVM-exception" not in nuspec:
        sys.exit("smoke-sdk: LibLLVM nuspec missing Apache-2.0 WITH LLVM-exception license")
    print(f"smoke-sdk: LibLLVM pack layout OK ({natives})")
PY
  cp "$LLVM_NUPKG" "$WORK/feed/"
fi
feed_win="$(win_path "$WORK/feed")"
pkgs_local_win="$(win_path "$WORK/pkgs-local")"
pkgs_aot_win="$(win_path "$WORK/pkgs-aot")"

cat > "$WORK/nuget-local.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="csharpc-local" value="$feed_win" />
  </packageSources>
</configuration>
XML

# ---- 2. UseCsharpc=true + PublishCsharpc=true (local feed only) ----
echo "smoke-sdk: [2/4] testing UseCsharpc=true and PublishCsharpc=true (isolated feed)"
mkdir -p "$WORK/app"
cp "$WORK/nuget-local.config" "$WORK/app/nuget.config"
cat > "$WORK/app/SdkApp.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="$VERSION" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML

cat > "$WORK/app/Program.cs" <<'CS'
using System.Linq;
using System.Text;

float[] vals = [-3.5f, 1.75f, 4.2f, -0.25f];
var sb = new StringBuilder();
sb.Append("abs=").Append(MathF.Abs(vals[0]));
sb.Append(" floor=").Append(MathF.Floor(vals[1]));
sb.Append(" max=").Append(MathF.Max(vals[1], vals[2]));
sb.Append(" min=").Append(MathF.Min(vals[0], vals[3]));
sb.Append(" count=").Append(vals.Count(v => v > 0));
Console.WriteLine(sb.ToString());
CS

dotnet restore "$WORK/app/SdkApp.csproj" --configfile "$(win_path "$WORK/nuget-local.config")" -p:RestorePackagesPath="$pkgs_local_win" -v:m

# SDK version prerequisite checks (#993)
if dotnet msbuild "$WORK/app/SdkApp.csproj" -t:_CsharpcValidate -p:UseCsharpc=true -p:NETCoreSdkVersion=10.0.100 -p:RestorePackagesPath="$pkgs_local_win" > "$WORK/sdkver.log" 2>&1; then
  echo "smoke-sdk: expected _CsharpcValidate to reject NETCoreSdkVersion=10.0.100" >&2; exit 1
fi
grep -F "Csharpc.Sdk requires .NET 11 GA SDK" "$WORK/sdkver.log" >/dev/null || { echo "smoke-sdk: missing .NET 11 GA SDK error for 10.0.100:" >&2; cat "$WORK/sdkver.log" >&2; exit 1; }
if dotnet msbuild "$WORK/app/SdkApp.csproj" -t:_CsharpcValidate -p:UseCsharpc=true -p:NETCoreSdkVersion=11.0.100-rc.2.26504.105 -p:RestorePackagesPath="$pkgs_local_win" > "$WORK/sdkver.log" 2>&1; then
  echo "smoke-sdk: expected _CsharpcValidate to reject NETCoreSdkVersion=11.0.100-rc.2.26504.105" >&2; exit 1
fi
grep -F "Csharpc.Sdk requires .NET 11 GA SDK" "$WORK/sdkver.log" >/dev/null || { echo "smoke-sdk: missing .NET 11 GA SDK error for 11.0.100-rc:" >&2; cat "$WORK/sdkver.log" >&2; exit 1; }
dotnet msbuild "$WORK/app/SdkApp.csproj" -t:_CsharpcValidate -p:UseCsharpc=true -p:NETCoreSdkVersion=11.0.100-rc.2.26504.105 -p:CsharpcSkipSdkVersionCheck=true -p:RestorePackagesPath="$pkgs_local_win" > "$WORK/sdkver.log" 2>&1 || {
  echo "smoke-sdk: expected CsharpcSkipSdkVersionCheck=true to bypass SDK version check:" >&2; cat "$WORK/sdkver.log" >&2; exit 1
}

(cd "$WORK/app" && dotnet run -c Release --no-restore -p:RestorePackagesPath="$pkgs_local_win") > "$WORK/app.expected"

dotnet build "$WORK/app/SdkApp.csproj" -c Release --no-restore -p:RestorePackagesPath="$pkgs_local_win" -p:UseCsharpc=true -v:m
app_bin="$WORK/app/bin/Release/net11.0/SdkApp${EXE_SUFFIX}"
test -f "$app_bin" || { echo "smoke-sdk: missing built binary $app_bin" >&2; exit 1; }
is_native_binary "$app_bin" || { echo "smoke-sdk: built output is not a native binary: $app_bin" >&2; exit 1; }
"$app_bin" > "$WORK/app-build.actual"
diff -u "$WORK/app.expected" "$WORK/app-build.actual"

dotnet publish "$WORK/app/SdkApp.csproj" -c Release --no-restore -p:RestorePackagesPath="$pkgs_local_win" -p:PublishCsharpc=true -o "$(win_path "$WORK/pub")" -v:m
pub_bin="$WORK/pub/SdkApp${EXE_SUFFIX}"
test -f "$pub_bin" || { echo "smoke-sdk: missing published binary $pub_bin" >&2; exit 1; }
is_native_binary "$pub_bin" || { echo "smoke-sdk: published output is not a native binary: $pub_bin" >&2; exit 1; }
shopt -s nullglob
leftover_dlls=("$WORK/pub"/*.dll)
shopt -u nullglob
if (( ${#leftover_dlls[@]} > 0 )); then
  echo "smoke-sdk: managed .dll leftovers in publish dir: ${leftover_dlls[*]}" >&2
  exit 1
fi
"$pub_bin" > "$WORK/app-pub.actual"
diff -u "$WORK/app.expected" "$WORK/app-pub.actual"
echo "smoke-sdk: [2/4] UseCsharpc + PublishCsharpc OK"

# ---- 3. NativeLib=Shared via PublishCsharpc=true ----
echo "smoke-sdk: [3/4] testing NativeLib=Shared via PublishCsharpc=true"
mkdir -p "$WORK/lib"
cp "$WORK/nuget-local.config" "$WORK/lib/nuget.config"
cat > "$WORK/lib/SdkLib.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NativeLib>Shared</NativeLib>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="$VERSION" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML

cat > "$WORK/lib/Exports.cs" <<'CS'
using System.Runtime.InteropServices;

public static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "sdk_add")]
    public static int Add(int a, int b) => a + b;
}
CS

dotnet restore "$WORK/lib/SdkLib.csproj" --configfile "$(win_path "$WORK/nuget-local.config")" -p:RestorePackagesPath="$pkgs_local_win" -v:m
dotnet publish "$WORK/lib/SdkLib.csproj" -c Release --no-restore -p:RestorePackagesPath="$pkgs_local_win" -p:PublishCsharpc=true -p:NativeLib=Shared -o "$(win_path "$WORK/libpub")" -v:m
lib_out="$WORK/libpub/${LIB_PREFIX}SdkLib${LIB_EXT}"
test -f "$lib_out" || { echo "smoke-sdk: missing shared library $lib_out" >&2; ls -la "$WORK/libpub" >&2; exit 1; }
shopt -s nullglob
for f in "$WORK/libpub"/*.dll; do
  if [[ "$f" != "$lib_out" ]]; then
    echo "smoke-sdk: managed .dll leftover in lib publish dir: $f" >&2
    exit 1
  fi
done
shopt -u nullglob
if [[ $uname_s == Linux ]]; then
  readelf -W --dyn-syms "$lib_out" > "$WORK/dynsyms.txt"
  grep -Eq '[[:space:]]sdk_add($|@@)' "$WORK/dynsyms.txt" || {
    echo "smoke-sdk: missing exported symbol sdk_add in $lib_out" >&2
    cat "$WORK/dynsyms.txt" >&2
    exit 1
  }
fi
echo "smoke-sdk: [3/4] NativeLib=Shared OK"

# ---- 4. PublishAot=true + UseCsharpcPublishAot=true ----
if [[ "${CSHARPC_SMOKE_SKIP_PUBLISHAOT:-0}" == 1 ]]; then
  echo "smoke-sdk: [4/4] SKIP PublishAot=true + UseCsharpcPublishAot=true (CSHARPC_SMOKE_SKIP_PUBLISHAOT=1)"
  echo "smoke-sdk: all executed checks OK"
  exit 0
fi

echo "smoke-sdk: [4/4] testing PublishAot=true + UseCsharpcPublishAot=true"
cache_dir="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
extra_cache_xml=""
extra_cache_map=""
if [[ -d "$cache_dir" ]]; then
  extra_cache_xml="<add key=\"local-cache\" value=\"$(win_path "$cache_dir")\" />"
  extra_cache_map='<packageSource key="local-cache"><package pattern="*" /></packageSource>'
fi
cat > "$WORK/nuget-aot.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="csharpc-local" value="$feed_win" />
    $extra_cache_xml
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="csharpc-local">
      <package pattern="Csharpc.Sdk" />
      <package pattern="runtime.linux-x64.Csharpc.LibLLVM" />
      <package pattern="runtime.linux-arm64.Csharpc.LibLLVM" />
      <package pattern="runtime.osx-arm64.Csharpc.LibLLVM" />
      <package pattern="runtime.win-x64.Csharpc.LibLLVM" />
      <package pattern="runtime.win-arm64.Csharpc.LibLLVM" />
    </packageSource>
    $extra_cache_map
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
XML

mkdir -p "$WORK/aot"
cp "$WORK/nuget-aot.config" "$WORK/aot/nuget.config"
cat > "$WORK/aot/SdkAotApp.csproj" <<XML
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
    <PackageReference Include="Csharpc.Sdk" Version="$VERSION" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML

cat > "$WORK/aot/Program.cs" <<'CS'
using System.Text.Json;
using System.Text.Json.Serialization;

var item = new Item("sdk", [1, 2, 3]);
Console.WriteLine(JsonSerializer.Serialize(item, AppJsonContext.Default.Item));

record Item(string Name, int[] Values);

[JsonSerializable(typeof(Item))]
partial class AppJsonContext : JsonSerializerContext;
CS

dotnet restore "$WORK/aot/SdkAotApp.csproj" --configfile "$(win_path "$WORK/nuget-aot.config")" -r "$RID" -p:RestorePackagesPath="$pkgs_aot_win" -v:m
if dotnet publish "$WORK/aot/SdkAotApp.csproj" -c Release -r "$RID" --no-restore -p:RestorePackagesPath="$pkgs_aot_win" \
  -p:IlcToolsPath="$(win_path "$WORK/nonexistent-ilc")" \
  -p:NETCoreSdkVersion=11.0.100-rc.2.26504.105 \
  -o "$(win_path "$WORK/aotpub-bad")" -v:m > "$WORK/aotsdkver.log" 2>&1; then
  echo "smoke-sdk: expected PublishAot IlcCompile to reject NETCoreSdkVersion=11.0.100-rc.2.26504.105" >&2; exit 1
fi
grep -F "Csharpc.Sdk requires .NET 11 GA SDK" "$WORK/aotsdkver.log" >/dev/null || { echo "smoke-sdk: missing .NET 11 GA SDK error in PublishAot IlcCompile:" >&2; cat "$WORK/aotsdkver.log" >&2; exit 1; }
(cd "$WORK/aot" && dotnet run -c Release -r "$RID" --no-restore -p:RestorePackagesPath="$pkgs_aot_win") > "$WORK/aot.expected"
dotnet publish "$WORK/aot/SdkAotApp.csproj" -c Release -r "$RID" --no-restore -p:RestorePackagesPath="$pkgs_aot_win" \
  -p:IlcToolsPath="$(win_path "$WORK/nonexistent-ilc")" \
  -o "$(win_path "$WORK/aotpub")" -v:m
aot_bin="$WORK/aotpub/SdkAotApp${EXE_SUFFIX}"
test -f "$aot_bin" || { echo "smoke-sdk: missing published AOT binary $aot_bin" >&2; exit 1; }
is_native_binary "$aot_bin" || { echo "smoke-sdk: published AOT output is not a native binary: $aot_bin" >&2; exit 1; }
shopt -s nullglob
aot_dlls=("$WORK/aotpub"/*.dll)
shopt -u nullglob
if (( ${#aot_dlls[@]} > 0 )); then
  echo "smoke-sdk: managed .dll leftovers in AOT publish dir: ${aot_dlls[*]}" >&2
  exit 1
fi
"$aot_bin" > "$WORK/aot.actual"
diff -u "$WORK/aot.expected" "$WORK/aot.actual"
echo "smoke-sdk: [4/4] PublishAot=true + UseCsharpcPublishAot=true OK"

if [[ -n "$LLVM_NUPKG" ]]; then
  echo "smoke-sdk: [5/5] testing bundled + auto-provisioned runtime.${RID}.Csharpc.LibLLVM"
  # 5a: explicit PackageReference overrides system libLLVM via buildTransitive props.
  mkdir -p "$WORK/llvm-explicit" "$WORK/pkgs-llvm-exp"
  cp "$WORK/nuget-local.config" "$WORK/llvm-explicit/nuget.config"
  cat > "$WORK/llvm-explicit/Explicit.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="$VERSION" PrivateAssets="all" />
    <PackageReference Include="runtime.${RID}.Csharpc.LibLLVM" Version="$VERSION" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML
  printf 'Console.WriteLine("llvm-explicit-ok");\n' > "$WORK/llvm-explicit/Program.cs"
  dotnet restore "$WORK/llvm-explicit/Explicit.csproj" --configfile "$(win_path "$WORK/nuget-local.config")" -p:RestorePackagesPath="$(win_path "$WORK/pkgs-llvm-exp")" -v:m
  env -u CSHARPC_LIBLLVM dotnet publish "$WORK/llvm-explicit/Explicit.csproj" -c Release --no-restore \
    -p:RestorePackagesPath="$(win_path "$WORK/pkgs-llvm-exp")" -p:PublishCsharpc=true -o "$(win_path "$WORK/llvm-exp-pub")" -v:n > "$WORK/llvm-exp.log" 2>&1
  grep -F "(bundled-package)" "$WORK/llvm-exp.log" >/dev/null || { echo "smoke-sdk: expected bundled-package libLLVM resolution:" >&2; cat "$WORK/llvm-exp.log" >&2; exit 1; }
  test "$("$WORK/llvm-exp-pub/Explicit${EXE_SUFFIX}" | tr -d '\r')" = "llvm-explicit-ok"

  # 5b: zero-config auto-provision from isolated feed with clean HOME cache (even if host has libllvm20).
  mkdir -p "$WORK/llvm-auto" "$WORK/pkgs-llvm-auto" "$WORK/clean-home"
  cp "$WORK/nuget-local.config" "$WORK/llvm-auto/nuget.config"
  cat > "$WORK/llvm-auto/Auto.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="$VERSION" PrivateAssets="all" />
  </ItemGroup>
</Project>
XML
  printf 'Console.WriteLine("llvm-auto-ok");\n' > "$WORK/llvm-auto/Program.cs"
  dotnet restore "$WORK/llvm-auto/Auto.csproj" --configfile "$(win_path "$WORK/nuget-local.config")" -p:RestorePackagesPath="$(win_path "$WORK/pkgs-llvm-auto")" -v:m
  env -u CSHARPC_LIBLLVM HOME="$WORK/clean-home" dotnet publish "$WORK/llvm-auto/Auto.csproj" -c Release --no-restore \
    -p:RestorePackagesPath="$(win_path "$WORK/pkgs-llvm-auto")" -p:PublishCsharpc=true -p:CsharpcForceAutoProvisionLibLLVM=true -o "$(win_path "$WORK/llvm-auto-pub")" -v:n > "$WORK/llvm-auto.log" 2>&1
  grep -F "(auto-provisioned)" "$WORK/llvm-auto.log" >/dev/null || { echo "smoke-sdk: expected auto-provisioned libLLVM resolution:" >&2; cat "$WORK/llvm-auto.log" >&2; exit 1; }
  test "$("$WORK/llvm-auto-pub/Auto${EXE_SUFFIX}" | tr -d '\r')" = "llvm-auto-ok"
  echo "smoke-sdk: [5/5] bundled + auto-provisioned runtime.${RID}.Csharpc.LibLLVM OK"
fi
echo "smoke-sdk: all checks OK"
