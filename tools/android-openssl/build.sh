#!/usr/bin/env bash
# Builds a reproducible static OpenSSL 3 pack (libssl.a, libcrypto.a) for standalone Android builds
# (--target x86_64-linux-android / aarch64-linux-android with --openssl-path <dir>).
#
# Output layout: <out>/<rid>/{libssl.a,libcrypto.a,STAMP}
set -euo pipefail

OPENSSL_VERSION="3.5.10"
OPENSSL_SHA256="809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03"
OPENSSL_URL="https://github.com/openssl/openssl/releases/download/openssl-${OPENSSL_VERSION}/openssl-${OPENSSL_VERSION}.tar.gz"

RID="android-x64"
API="28"
OUT_DIR="${XDG_CACHE_HOME:-$HOME/.cache}/csharpc/android-openssl/${OPENSSL_VERSION}"
JOBS="$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 2)"
FORCE=0

usage() {
  cat >&2 <<'EOF'
Usage: tools/android-openssl/build.sh [options]
  --rid android-x64|android-arm64  Target Android RID (default: android-x64)
  --api <N>                        Android API level (default: 28)
  --out <dir>                      Output root directory (default: ~/.cache/csharpc/android-openssl/3.5.10)
  --jobs <N>                       Parallel make jobs (default: CPU count)
  --force                          Rebuild even when STAMP matches
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid) RID="${2:-}"; shift 2 ;;
    --api) API="${2:-}"; shift 2 ;;
    --out) OUT_DIR="${2:-}"; shift 2 ;;
    --jobs) JOBS="${2:-}"; shift 2 ;;
    --force) FORCE=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "error: unknown option '$1'" >&2; usage; exit 2 ;;
  esac
done

case "$RID" in
  android-x64)   TARGET="android-x86_64"; CLANG_PREFIX="x86_64-linux-android" ;;
  android-arm64) TARGET="android-arm64";  CLANG_PREFIX="aarch64-linux-android" ;;
  *) echo "error: unsupported --rid '$RID' (expected android-x64 or android-arm64)" >&2; exit 2 ;;
esac

if ! [[ "$API" =~ ^[0-9]+$ ]] || (( API < 21 )); then
  echo "error: invalid --api '$API' (expected integer >= 21)" >&2
  exit 2
fi
if ! [[ "$JOBS" =~ ^[0-9]+$ ]] || (( JOBS < 1 )); then
  echo "error: invalid --jobs '$JOBS' (expected integer >= 1)" >&2
  exit 2
fi

find_android_ndk() {
  local base sub
  for base in "${ANDROID_NDK_HOME:-}" "${ANDROID_NDK_ROOT:-}" "${ANDROID_NDK_LATEST_HOME:-}"; do
    if [[ -n "$base" && -d "$base/toolchains/llvm/prebuilt" ]]; then
      echo "$base"
      return 0
    fi
  done
  for base in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" /usr/local/lib/android/sdk; do
    if [[ -n "$base" && -d "$base/ndk" ]]; then
      sub="$(find "$base/ndk" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort -V | tail -n 1 || true)"
      if [[ -n "$sub" && -d "$sub/toolchains/llvm/prebuilt" ]]; then
        echo "$sub"
        return 0
      fi
    fi
  done
  return 1
}

NDK_ROOT="$(find_android_ndk || true)"
if [[ -z "$NDK_ROOT" ]]; then
  echo "error: Android NDK not found (set ANDROID_NDK_HOME, ANDROID_NDK_ROOT, or ANDROID_HOME/ndk)" >&2
  exit 1
fi

NDK_BIN="$(find "$NDK_ROOT/toolchains/llvm/prebuilt" -mindepth 2 -maxdepth 2 -type d -name bin 2>/dev/null | head -n 1 || true)"
if [[ -z "$NDK_BIN" || ! -x "$NDK_BIN/${CLANG_PREFIX}${API}-clang" ]]; then
  echo "error: NDK clang '${CLANG_PREFIX}${API}-clang' not found under '$NDK_ROOT'" >&2
  exit 1
fi

CLANG_VERSION="$("$NDK_BIN/${CLANG_PREFIX}${API}-clang" --version | head -n 1)"
PACK_DIR="${OUT_DIR}/${RID}"
STAMP_FILE="${PACK_DIR}/STAMP"
EXPECTED_STAMP="openssl=${OPENSSL_VERSION}
sha256=${OPENSSL_SHA256}
rid=${RID}
api=${API}
clang=${CLANG_VERSION}"

if [[ $FORCE -eq 0 && -f "${PACK_DIR}/libssl.a" && -f "${PACK_DIR}/libcrypto.a" && -f "$STAMP_FILE" ]]; then
  if [[ "$(cat "$STAMP_FILE")" == "$EXPECTED_STAMP" ]]; then
    echo "Reusing cached OpenSSL ${OPENSSL_VERSION} (${RID}, API ${API}) at ${PACK_DIR}" >&2
    printf '%s\n' "$PACK_DIR"
    exit 0
  fi
fi

SRC_CACHE="${OUT_DIR}/src"
TARBALL="${SRC_CACHE}/openssl-${OPENSSL_VERSION}.tar.gz"
mkdir -p "$SRC_CACHE" "$OUT_DIR"

verify_sha256() {
  local file="$1" want="$2" got
  if command -v sha256sum >/dev/null 2>&1; then
    got="$(sha256sum "$file" | awk '{print $1}')"
  else
    got="$(shasum -a 256 "$file" | awk '{print $1}')"
  fi
  [[ "$got" == "$want" ]]
}

if [[ -f "$TARBALL" ]]; then
  if ! verify_sha256 "$TARBALL" "$OPENSSL_SHA256"; then
    echo "warning: cached tarball SHA-256 mismatch; removing $TARBALL" >&2
    rm -f "$TARBALL"
  fi
fi

if [[ ! -f "$TARBALL" ]]; then
  echo "Downloading OpenSSL ${OPENSSL_VERSION}..." >&2
  tmp_tar="${TARBALL}.tmp.$$"
  curl -fsSL --retry 3 --retry-delay 2 "$OPENSSL_URL" -o "$tmp_tar"
  if ! verify_sha256 "$tmp_tar" "$OPENSSL_SHA256"; then
    rm -f "$tmp_tar"
    echo "error: SHA-256 verification failed for ${OPENSSL_URL}" >&2
    exit 1
  fi
  mv "$tmp_tar" "$TARBALL"
fi

BUILD_ROOT="$(mktemp -d "${OUT_DIR}/build-${RID}.XXXXXX")"
STAGE_DIR="${OUT_DIR}/${RID}.staging.$$"
trap 'rm -rf "$BUILD_ROOT" "$STAGE_DIR"' EXIT

echo "Extracting OpenSSL ${OPENSSL_VERSION} for ${RID} (API ${API})..." >&2
tar -xzf "$TARBALL" -C "$BUILD_ROOT"
SRC_DIR="${BUILD_ROOT}/openssl-${OPENSSL_VERSION}"

export ANDROID_NDK_ROOT="$NDK_ROOT"
export PATH="${NDK_BIN}:${PATH}"

echo "Configuring OpenSSL ${TARGET} (-D__ANDROID_API__=${API}, static)..." >&2
(
  cd "$SRC_DIR"
  ./Configure "$TARGET" "-D__ANDROID_API__=${API}" no-shared no-tests no-apps no-docs no-dso -fPIC >&2
  echo "Building OpenSSL libraries (-j${JOBS})..." >&2
  make -j"$JOBS" build_libs >&2
)

mkdir -p "$STAGE_DIR"
cp "${SRC_DIR}/libssl.a" "${STAGE_DIR}/libssl.a"
cp "${SRC_DIR}/libcrypto.a" "${STAGE_DIR}/libcrypto.a"
printf '%s\n' "$EXPECTED_STAMP" > "${STAGE_DIR}/STAMP"

mkdir -p "$PACK_DIR"
mv -f "${STAGE_DIR}/libssl.a" "${PACK_DIR}/libssl.a"
mv -f "${STAGE_DIR}/libcrypto.a" "${PACK_DIR}/libcrypto.a"
mv -f "${STAGE_DIR}/STAMP" "${PACK_DIR}/STAMP"
rmdir "$STAGE_DIR" 2>/dev/null || true

echo "Built OpenSSL ${OPENSSL_VERSION} static pack at ${PACK_DIR}" >&2
printf '%s\n' "$PACK_DIR"
