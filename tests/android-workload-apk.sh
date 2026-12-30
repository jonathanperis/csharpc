#!/usr/bin/env bash
# End-to-end .NET Android workload PublishAot=true APK boot test (#1205).
#
# Builds a minimal net11.0-android APK using csharpc behind PublishAot=true
# (Csharpc.PublishAot.targets), verifies the packaged lib/x86_64/libAndroidSmoke.so
# was compiled by csharpc and exports JNI_OnLoad against bionic libc.so, installs
# it on a booted x86_64 Android emulator via adb, launches MainActivity, and
# verifies JavaInteropRuntime.init + trimmable typemap + OnCreate + GC.Collect
# succeed without exceptions or SIGABRT.
#
# Usage:
#   tests/android-workload-apk.sh                                    # build + run android-x64 in a temp dir
#   tests/android-workload-apk.sh [--rid <rid>] --build-only <dir>   # build APK & verify .so (android-x64 | android-arm64)
#   tests/android-workload-apk.sh --run-only <dir>                   # install & boot android-x64 APK from <dir> via adb
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

PKG_ID="dev.csharpc.android.smoke"
ACTIVITY="dev.csharpc.android.smoke.MainActivity"
APK_NAME="AndroidSmoke-Signed.apk"
MODE="both"
RID="android-x64"
ARTIFACT_DIR=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid)
      RID="${2:-}"
      [[ "$RID" == "android-x64" || "$RID" == "android-arm64" ]] || { echo "usage: unsupported --rid '$RID' (android-x64 | android-arm64)" >&2; exit 2; }
      shift 2
      ;;
    --build-only)
      MODE="build"
      ARTIFACT_DIR="${2:-}"
      [[ -n "$ARTIFACT_DIR" ]] || { echo "usage: $0 [--rid <rid>] --build-only <artifact_dir>" >&2; exit 2; }
      shift 2
      ;;
    --run-only)
      MODE="run"
      ARTIFACT_DIR="${2:-}"
      [[ -n "$ARTIFACT_DIR" ]] || { echo "usage: $0 --run-only <artifact_dir>" >&2; exit 2; }
      shift 2
      ;;
    *)
      echo "usage: $0 [--rid android-x64|android-arm64] [--build-only <dir> | --run-only <dir>]" >&2
      exit 2
      ;;
  esac
done

case "$RID" in
  android-x64)   ABI="x86_64";    ELF_ARCH="X86-64" ;;
  android-arm64) ABI="arm64-v8a"; ELF_ARCH="AArch64" ;;
esac
if [[ "$MODE" == "both" && "$RID" != "android-x64" ]]; then
  echo "usage: --rid $RID requires --build-only <dir>" >&2
  exit 2
fi

WORK="$(cd "$(mktemp -d)" && pwd -P)"
OWN_ARTIFACT=0
if [[ -z "$ARTIFACT_DIR" ]]; then
  ARTIFACT_DIR="$WORK/artifacts"
  OWN_ARTIFACT=1
fi
mkdir -p "$ARTIFACT_DIR"
ARTIFACT_DIR="$(cd "$ARTIFACT_DIR" && pwd -P)"

cleanup() {
  if [[ "$MODE" != "build" ]]; then
    adb shell am force-stop "$PKG_ID" >/dev/null 2>&1 || true
    adb uninstall "$PKG_ID" >/dev/null 2>&1 || true
  fi
  rm -rf "$WORK"
  if [[ $OWN_ARTIFACT == 1 ]]; then
    rm -rf "$ARTIFACT_DIR"
  fi
}
trap cleanup EXIT

find_android_sdk() {
  local d
  for d in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" /usr/local/lib/android/sdk; do
    [[ -n "$d" && -d "$d" ]] && { echo "$d"; return 0; }
  done
  return 1
}

find_android_ndk() {
  local d
  for d in "${ANDROID_NDK_HOME:-}" "${ANDROID_NDK_ROOT:-}"; do
    [[ -n "$d" && -d "$d/toolchains/llvm/prebuilt" ]] && { echo "$d"; return 0; }
  done
  return 1
}

find_java_sdk() {
  local d
  for d in "${JAVA_HOME_21_X64:-}" "${JAVA_HOME:-}" "${JAVA_HOME_17_X64:-}"; do
    [[ -n "$d" && -x "$d/bin/javac" ]] && { echo "$d"; return 0; }
  done
  return 1
}

build_apk() {
  local sdk ndk java_sdk
  sdk="$(find_android_sdk || true)"
  [[ -n "$sdk" ]] || { echo "Android SDK not found (set ANDROID_HOME or ANDROID_SDK_ROOT)" >&2; exit 1; }
  ndk="$(find_android_ndk || true)"
  local -a ndk_args=()
  if [[ -n "$ndk" ]]; then
    ndk_args=(-p:AndroidNdkDirectory="$ndk")
  fi
  java_sdk="$(find_java_sdk || true)"
  [[ -n "$java_sdk" ]] || { echo "JDK not found (set JAVA_HOME to a JDK with bin/javac)" >&2; exit 1; }

  echo "Using ANDROID_SDK=$sdk"
  if [[ -n "$ndk" ]]; then
    echo "Using ANDROID_NDK=$ndk"
  else
    echo "Using .NET Android workload default NDK selection"
  fi
  echo "Using JAVA_SDK=$java_sdk"

  if [[ "${CSHARPC_NO_BUILD:-0}" != 1 || ! -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]]; then
    "$DOTNET" build "$ROOT/src/Csharpc" -c Release -m:1 --disable-build-servers -v quiet -nologo >/dev/null
  fi

  local proj_dir="$WORK/AndroidSmoke"
  mkdir -p "$proj_dir"
  cat > "$proj_dir/AndroidSmoke.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0-android</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ApplicationId>$PKG_ID</ApplicationId>
    <ApplicationVersion>1</ApplicationVersion>
    <ApplicationDisplayVersion>1.0</ApplicationDisplayVersion>
    <SupportedOSPlatformVersion>28</SupportedOSPlatformVersion>
    <PublishAot>true</PublishAot>
    <AndroidPackageFormat>apk</AndroidPackageFormat>
    <AndroidEnableProfiler>false</AndroidEnableProfiler>
    <EnableTrimAnalyzer>false</EnableTrimAnalyzer>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
  </PropertyGroup>
</Project>
XML

  cat > "$proj_dir/MainActivity.cs" <<'CS'
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Android.App;
using Android.OS;
using Android.Util;
using Android.Widget;

[assembly: UsesPermission(Android.Manifest.Permission.Internet)]

namespace AndroidSmoke;

[Activity(Name = "dev.csharpc.android.smoke.MainActivity", Label = "AndroidSmoke", MainLauncher = true, Exported = true)]
public class MainActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        try
        {
            string tlsProto = Task.Run(RunCryptoAndTlsChecks).GetAwaiter().GetResult();
            Log.Info("CsharpcAndroidSmoke", $"CRYPTO_TLS_OK sha256=ok hmac=ok aes=ok rsa_x509=ok tls={tlsProto} roundtrip=ok");
        }
        catch (Exception ex)
        {
            Log.Error("CsharpcAndroidSmoke", $"CRYPTO_TLS_FAIL: {ex}");
            throw;
        }
        var tv = new TextView(this) { Text = "CSHARPC_ANDROID_APK_OK" };
        SetContentView(tv);
        GC.Collect();
        Log.Info("CsharpcAndroidSmoke", $"BOOT_OK android={OperatingSystem.IsAndroid()} rid={RuntimeInformation.RuntimeIdentifier} text={tv.Text}");
    }

    static async Task<string> RunCryptoAndTlsChecks()
    {
        byte[] rnd = RandomNumberGenerator.GetBytes(32);
        bool anyNonZero = false;
        foreach (byte b in rnd) if (b != 0) { anyNonZero = true; break; }
        if (!anyNonZero) throw new InvalidOperationException("rng returned all zeroes");

        byte[] sha = SHA256.HashData("abc"u8);
        string shaHex = Convert.ToHexString(sha);
        if (shaHex != "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")
            throw new InvalidOperationException($"sha256 mismatch: {shaHex}");

        byte[] mac = HMACSHA256.HashData("key"u8, "The quick brown fox jumps over the lazy dog"u8);
        string macHex = Convert.ToHexString(mac);
        if (macHex != "F7BC83F430538424B13298E6AA6FB143EF4D59A14946175997479DBC2D1A3CD8")
            throw new InvalidOperationException($"hmac mismatch: {macHex}");

        byte[] plain = Encoding.UTF8.GetBytes("android-aes-cbc-payload");
        using (var aes = Aes.Create())
        {
            aes.GenerateKey();
            aes.GenerateIV();
            byte[] ct = aes.EncryptCbc(plain, aes.IV);
            byte[] pt = aes.DecryptCbc(ct, aes.IV);
            if (!pt.AsSpan().SequenceEqual(plain))
                throw new InvalidOperationException("aes roundtrip mismatch");
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        if (!cert.HasPrivateKey) throw new InvalidOperationException("self-signed cert missing private key");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var serverTcp = await listener.AcceptTcpClientAsync();
                using var serverSsl = new SslStream(serverTcp.GetStream(), leaveInnerStreamOpen: false);
                await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                });
                byte[] buf = new byte[64];
                int n = await serverSsl.ReadAsync(buf);
                await serverSsl.WriteAsync(buf.AsMemory(0, n));
                await serverSsl.FlushAsync();
            });

            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port);
            using var clientSsl = new SslStream(clientTcp.GetStream(), leaveInnerStreamOpen: false);
            await clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            });
            if (!clientSsl.IsAuthenticated || !clientSsl.IsEncrypted)
                throw new InvalidOperationException($"ssl state auth={clientSsl.IsAuthenticated} enc={clientSsl.IsEncrypted}");
            if (clientSsl.SslProtocol != SslProtocols.Tls12 && clientSsl.SslProtocol != SslProtocols.Tls13)
                throw new InvalidOperationException($"unexpected tls protocol: {clientSsl.SslProtocol}");

            byte[] msg = Encoding.UTF8.GetBytes("android-conscrypt-tls-ok");
            await clientSsl.WriteAsync(msg);
            await clientSsl.FlushAsync();
            byte[] echo = new byte[msg.Length];
            await clientSsl.ReadExactlyAsync(echo);
            if (!echo.AsSpan().SequenceEqual(msg))
                throw new InvalidOperationException("tls echo mismatch");
            await serverTask;
            return clientSsl.SslProtocol.ToString();
        }
        finally
        {
            listener.Stop();
        }
    }
}
CS

  local targets="$ROOT/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets"
  echo "Installing any missing Android SDK dependencies..."
  env -u CSHARPC_CC "$DOTNET" build "$proj_dir/AndroidSmoke.csproj" \
    -t:InstallAndroidDependencies \
    -f net11.0-android \
    -p:AcceptAndroidSDKLicenses=true \
    -p:AndroidSdkDirectory="$sdk" \
    "${ndk_args[@]}" \
    -p:JavaSdkDirectory="$java_sdk" \
    -nologo

  echo "Publishing AndroidSmoke APK ($RID) with csharpc PublishAot..."
  local publish_log="$ARTIFACT_DIR/publish.log"
  env -u CSHARPC_CC "$DOTNET" publish "$proj_dir/AndroidSmoke.csproj" \
    -c Release \
    -r "$RID" \
    -p:PublishAot=true \
    -p:AndroidPackageFormat=apk \
    -p:AcceptAndroidSDKLicenses=true \
    -p:AndroidSdkDirectory="$sdk" \
    "${ndk_args[@]}" \
    -p:JavaSdkDirectory="$java_sdk" \
    -p:CustomAfterMicrosoftCommonTargets="$targets" \
    -nologo 2>&1 | tee "$publish_log"

  if ! grep -Fq "Generating native code (csharpc)" "$publish_log"; then
    echo "FAIL: publish did not invoke csharpc (missing 'Generating native code (csharpc)' in publish.log)" >&2
    exit 1
  fi
  echo "PASS: publish invoked csharpc ($RID)"

  local signed_apk=""
  for dir in "$proj_dir/bin/Release/net11.0-android/$RID/publish" "$proj_dir/bin/Release/net11.0-android/$RID"; do
    if [[ -d "$dir" ]]; then
      signed_apk="$(find "$dir" -maxdepth 1 -type f -name '*-Signed.apk' | head -n 1 || true)"
      [[ -n "$signed_apk" ]] && break
    fi
  done
  [[ -n "$signed_apk" && -f "$signed_apk" ]] || { echo "FAIL: signed APK not found under $proj_dir/bin/Release/net11.0-android/$RID" >&2; exit 1; }
  cp "$signed_apk" "$ARTIFACT_DIR/$APK_NAME"
  echo "PASS: packaged $APK_NAME ($(stat -c%s "$ARTIFACT_DIR/$APK_NAME") bytes)"

  local apk_entries
  apk_entries="$(unzip -Z1 "$ARTIFACT_DIR/$APK_NAME")"
  if ! grep -Fxq "lib/$ABI/libAndroidSmoke.so" <<< "$apk_entries"; then
    echo "FAIL: APK missing lib/$ABI/libAndroidSmoke.so" >&2
    printf '%s\n' "$apk_entries" >&2
    exit 1
  fi

  local so_dir="$WORK/so"
  mkdir -p "$so_dir"
  unzip -qo "$ARTIFACT_DIR/$APK_NAME" "lib/$ABI/libAndroidSmoke.so" -d "$so_dir"
  local so="$so_dir/lib/$ABI/libAndroidSmoke.so"
  local hdr dynsyms dyn
  hdr="$(readelf -h "$so")"
  grep -q 'ELF64' <<< "$hdr" || { echo "FAIL: libAndroidSmoke.so is not ELF64" >&2; echo "$hdr" >&2; exit 1; }
  grep -q "$ELF_ARCH" <<< "$hdr" || { echo "FAIL: libAndroidSmoke.so is not $ELF_ARCH" >&2; echo "$hdr" >&2; exit 1; }
  grep -q 'DYN' <<< "$hdr" || { echo "FAIL: libAndroidSmoke.so is not ET_DYN" >&2; echo "$hdr" >&2; exit 1; }

  dynsyms="$(readelf --dyn-syms -W "$so")"
  if ! grep -Eq '[[:space:]]FUNC[[:space:]]+GLOBAL[[:space:]]+DEFAULT[[:space:]]+[0-9]+[[:space:]]+JNI_OnLoad(@@[^[:space:]]+)?$' <<< "$dynsyms"; then
    echo "FAIL: libAndroidSmoke.so does not export JNI_OnLoad" >&2
    grep -E 'JNI_OnLoad|Java_' <<< "$dynsyms" >&2 || head -n 40 <<< "$dynsyms" >&2
    exit 1
  fi

  dyn="$(readelf -d "$so")"
  if ! grep -q 'Shared library: \[libc\.so\]' <<< "$dyn"; then
    echo "FAIL: libAndroidSmoke.so missing DT_NEEDED libc.so" >&2
    echo "$dyn" >&2
    exit 1
  fi
  if grep -q 'libc\.so\.6' <<< "$dyn"; then
    echo "FAIL: libAndroidSmoke.so unexpectedly depends on glibc libc.so.6" >&2
    echo "$dyn" >&2
    exit 1
  fi
  if grep -q 'libcrypto\.so\.3' <<< "$dyn"; then
    echo "FAIL: libAndroidSmoke.so unexpectedly depends on libcrypto.so.3" >&2
    echo "$dyn" >&2
    exit 1
  fi
  if grep -q 'libssl\.so\.3' <<< "$dyn"; then
    echo "FAIL: libAndroidSmoke.so unexpectedly depends on libssl.so.3" >&2
    echo "$dyn" >&2
    exit 1
  fi
  if [[ "$ELF_ARCH" == "AArch64" ]]; then
    local phdrs align load_count=0
    phdrs="$(readelf -W -l "$so")"
    while read -r align; do
      load_count=$((load_count + 1))
      if (( align < 16384 )); then
        echo "FAIL: AArch64 LOAD segment alignment $align < 16 KiB" >&2
        echo "$phdrs" >&2
        exit 1
      fi
    done < <(awk '/^[[:space:]]*LOAD /{ print $NF }' <<< "$phdrs")
    (( load_count > 0 )) || { echo "FAIL: no LOAD segments found in $so" >&2; exit 1; }
  fi
  echo "PASS: lib/$ABI/libAndroidSmoke.so verified (ELF64 $ELF_ARCH DYN, JNI_OnLoad exported, bionic libc.so, zero libcrypto.so.3/libssl.so.3)"
}

dump_logcat() {
  local raw="$1"
  echo "--- Filtered logcat ---"
  grep -E 'JavaInteropRuntime|AndroidRuntime|CsharpcAndroidSmoke|libc|DEBUG|monodroid' "$raw" || true
  echo "--- Logcat tail (80 lines) ---"
  tail -n 80 "$raw" || true
}

run_apk() {
  local apk="$ARTIFACT_DIR/$APK_NAME"
  [[ -f "$apk" ]] || { echo "FAIL: APK not found at $apk" >&2; exit 1; }

  local fail_re='JavaInteropRuntime:.*error:|CRYPTO_TLS_FAIL|Fatal signal|FATAL EXCEPTION|System\.BadImageFormatException'
  local ok_re='CsharpcAndroidSmoke.*BOOT_OK android=True rid=android-x64 text=CSHARPC_ANDROID_APK_OK'
  local tls_ok_re='CsharpcAndroidSmoke.*CRYPTO_TLS_OK sha256=ok hmac=ok aes=ok rsa_x509=ok tls=(Tls12|Tls13) roundtrip=ok'

  adb wait-for-device
  adb uninstall "$PKG_ID" >/dev/null 2>&1 || true
  adb logcat -c
  adb install -r "$apk"
  echo "Launching $PKG_ID/$ACTIVITY..."
  adb shell am start -W -n "$PKG_ID/$ACTIVITY"

  local raw="$WORK/logcat.txt"
  local booted=0 i
  for ((i = 1; i <= 45; i++)); do
    adb logcat -d | tr -d '\r' > "$raw"
    if grep -Eq "$fail_re" "$raw"; then
      echo "FAIL: Android workload APK crashed or reported a runtime error during startup (t=${i}s)" >&2
      dump_logcat "$raw" >&2
      exit 1
    fi
    if grep -Eq "$ok_re" "$raw" && grep -Eq "$tls_ok_re" "$raw"; then
      booted=1
      echo "PASS: APK booted and logged CRYPTO_TLS_OK + BOOT_OK (t=${i}s)"
      break
    fi
    sleep 1
  done

  if [[ $booted != 1 ]]; then
    adb logcat -d | tr -d '\r' > "$raw"
    echo "FAIL: timed out waiting for BOOT_OK after 45s" >&2
    dump_logcat "$raw" >&2
    exit 1
  fi

  sleep 2
  adb logcat -d | tr -d '\r' > "$raw"
  if grep -Eq "$fail_re" "$raw"; then
    echo "FAIL: Android workload APK reported a late error after BOOT_OK" >&2
    dump_logcat "$raw" >&2
    exit 1
  fi

  local pid
  pid="$(adb shell pidof "$PKG_ID" 2>/dev/null | tr -d '\r' | xargs || true)"
  if [[ -z "$pid" ]]; then
    echo "FAIL: Android workload APK process exited after BOOT_OK" >&2
    dump_logcat "$raw" >&2
    exit 1
  fi
  echo "PASS: $PKG_ID stayed alive (pid=$pid) with zero JavaInteropRuntime errors or fatal signals"
  grep -E 'CsharpcAndroidSmoke' "$raw" || true
}

case "$MODE" in
  build) build_apk ;;
  run) run_apk ;;
  both) build_apk; run_apk ;;
esac
