#!/usr/bin/env bash
# Install a csharpc release archive for this machine from GitHub Releases.
# Picks the RID, downloads the archive + SHA256SUMS, verifies, extracts to
# ~/.local/share/csharpc (override with CSHARPC_INSTALL_DIR) and puts a symlink on PATH
# (~/.local/bin/csharpc by default).
#
#   curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash
#   ./install.sh [--verify-attestation] [version]   # default: newest v* release (prereleases included)
#
# Env: CSHARPC_REQUIRE_ATTESTATION=1 (same as --verify-attestation), CSHARPC_SKIP_ATTESTATION=1
# (cannot be combined with --verify-attestation). When `gh` is installed it verifies build
# provenance automatically; an unauthenticated `gh` fails closed unless CSHARPC_SKIP_ATTESTATION=1.
# Prerequisites after install: clang (and ideally lld). libLLVM is in the archive.
set -euo pipefail

REPO="${CSHARPC_REPO:-jonathanperis/csharpc}"
VERSION=""
REQUIRE_ATTESTATION="${CSHARPC_REQUIRE_ATTESTATION:-0}"
PREFIX="${CSHARPC_INSTALL_DIR:-$HOME/.local/share/csharpc}"
BIN_DIR="${CSHARPC_BIN_DIR:-$HOME/.local/bin}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --verify-attestation)
      REQUIRE_ATTESTATION=1
      shift
      ;;
    --)
      shift
      if [[ $# -gt 1 ]]; then
        echo "install.sh: unexpected extra arguments: $*" >&2
        exit 2
      fi
      [[ $# -eq 0 ]] || { VERSION="$1"; shift; }
      ;;
    -*)
      echo "install.sh: unknown option '$1' (usage: install.sh [--verify-attestation] [version])" >&2
      exit 2
      ;;
    *)
      if [[ -n "$VERSION" ]]; then
        echo "install.sh: unexpected extra argument '$1' (version already set to '$VERSION')" >&2
        exit 2
      fi
      VERSION="$1"
      shift
      ;;
  esac
done

if [[ "$REQUIRE_ATTESTATION" == "1" ]]; then
  if [[ "${CSHARPC_SKIP_ATTESTATION:-0}" == "1" ]]; then
    echo "install.sh: --verify-attestation / CSHARPC_REQUIRE_ATTESTATION=1 conflicts with CSHARPC_SKIP_ATTESTATION=1" >&2
    exit 1
  fi
  if ! command -v gh >/dev/null 2>&1; then
    echo "install.sh: --verify-attestation requires the GitHub CLI ('gh') on PATH" >&2
    exit 1
  fi
  if ! gh auth status >/dev/null 2>&1; then
    echo "install.sh: --verify-attestation requires an authenticated 'gh' session (run 'gh auth login')" >&2
    exit 1
  fi
elif [[ "${CSHARPC_SKIP_ATTESTATION:-0}" != "1" ]] && command -v gh >/dev/null 2>&1; then
  if ! gh auth status >/dev/null 2>&1; then
    echo "install.sh: error: 'gh' is installed but not authenticated, so build provenance attestation cannot be verified" >&2
    echo "install.sh: run 'gh auth login' to verify, or explicitly opt out with CSHARPC_SKIP_ATTESTATION=1" >&2
    exit 1
  fi
fi

need() { command -v "$1" >/dev/null 2>&1 || { echo "install.sh: need '$1' on PATH" >&2; exit 1; }; }
need curl
need tar
if command -v sha256sum >/dev/null 2>&1; then sha256=(sha256sum); else need shasum; sha256=(shasum -a 256); fi

uname_s="$(uname -s)"
uname_m="$(uname -m)"
case "$uname_s/$uname_m" in
  Linux/x86_64)   RID=linux-x64 ;;
  Linux/aarch64)  RID=linux-arm64 ;;
  Darwin/arm64)   RID=osx-arm64 ;;
  *) echo "install.sh: unsupported platform $uname_s/$uname_m (supported: linux-x64, linux-arm64, osx-arm64; use install.ps1 on Windows)" >&2; exit 1 ;;
esac

if [[ ! "$REPO" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]]; then
  echo "install.sh: invalid repository '$REPO'" >&2
  exit 1
fi

api="https://api.github.com/repos/${REPO}/releases"
if [[ -z $VERSION ]]; then
  # The newest v* release (prereleases included: csharpc's first tags are -alpha). Not the rolling
  # latest-main build, whose assets aren't named by a version.
  tag="$(curl --proto '=https' --tlsv1.2 -fsSL "$api" | sed -n 's/.*"tag_name": *"\(v[^"]*\)".*/\1/p' | head -1 || true)"
  if [[ -z $tag ]]; then
    echo "install.sh: no releases found at $REPO" >&2
    exit 1
  fi
else
  tag="$VERSION"
  [[ $tag == v* ]] || tag="v$tag"
fi

if [[ ! "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]]; then
  echo "install.sh: invalid release tag '$tag'" >&2
  exit 1
fi

ver="${tag#v}"
asset="csharpc-${ver}-${RID}.tar.gz"
base="https://github.com/${REPO}/releases/download/${tag}"
tmpdir="$(mktemp -d)"
trap 'rm -rf "$tmpdir"' EXIT

echo "install.sh: downloading $asset ($tag)"
curl --proto '=https' --tlsv1.2 -fsSL "$base/$asset" -o "$tmpdir/$asset"
curl --proto '=https' --tlsv1.2 -fsSL "$base/SHA256SUMS" -o "$tmpdir/SHA256SUMS"
(
  cd "$tmpdir"
  awk -v f="$asset" '($2 == f || $2 == "*" f) && $1 ~ /^[0-9a-fA-F]{64}$/ { print $1 "  " f; found=1; exit } END { exit !found }' SHA256SUMS \
    | "${sha256[@]}" -c -
)

if [[ "$REQUIRE_ATTESTATION" == "1" ]]; then
  echo "install.sh: verifying GitHub build provenance attestation (required)"
  gh attestation verify "$tmpdir/$asset" --repo "$REPO"
elif [[ "${CSHARPC_SKIP_ATTESTATION:-0}" != "1" ]] && command -v gh >/dev/null 2>&1; then
  if gh auth status >/dev/null 2>&1; then
    echo "install.sh: verifying GitHub build provenance attestation"
    gh attestation verify "$tmpdir/$asset" --repo "$REPO"
  else
    echo "install.sh: error: 'gh' is installed but not authenticated, so build provenance attestation cannot be verified" >&2
    echo "install.sh: run 'gh auth login' to verify, or explicitly opt out with CSHARPC_SKIP_ATTESTATION=1" >&2
    exit 1
  fi
elif [[ "${CSHARPC_SKIP_ATTESTATION:-0}" == "1" ]]; then
  echo "install.sh: warning: skipping build provenance attestation (CSHARPC_SKIP_ATTESTATION=1)" >&2
fi

# Extract completely before touching an existing install, then swap atomically.
stage="$tmpdir/extract"
mkdir -p "$stage" "$BIN_DIR" "$(dirname "$PREFIX")"
tar -xzf "$tmpdir/$asset" -C "$stage" --strip-components=1
if [[ ! -x "$stage/csharpc" || ! -d "$stage/corelib" ]]; then
  echo "install.sh: archive did not contain expected csharpc layout" >&2
  exit 1
fi

# Replace only a previous csharpc install (or an empty directory): CSHARPC_INSTALL_DIR=$HOME must
# not wipe a home directory.
backup=""
if [[ -e $PREFIX ]]; then
  if [[ -x $PREFIX/csharpc && -d $PREFIX/corelib ]] || [[ -z "$(ls -A "$PREFIX")" ]]; then
    backup="${PREFIX}.bak.$$"
    mv "$PREFIX" "$backup"
  else
    echo "install.sh: $PREFIX exists and is not a csharpc install; choose another CSHARPC_INSTALL_DIR" >&2
    exit 1
  fi
fi
if ! mv "$stage" "$PREFIX"; then
  [[ -z "$backup" ]] || mv "$backup" "$PREFIX" || true
  exit 1
fi
[[ -z "$backup" ]] || rm -rf "$backup"
ln -sfn "$PREFIX/csharpc" "$BIN_DIR/csharpc"

echo "install.sh: installed $tag ($RID) to $PREFIX"
echo "install.sh: symlink $BIN_DIR/csharpc"
if ! command -v clang >/dev/null 2>&1; then
  echo "install.sh: note: install clang (and lld) to compile programs — e.g. apt install clang-20 lld-20, or brew install llvm@20" >&2
fi
case ":$PATH:" in
  *":$BIN_DIR:"*) ;;
  *) echo "install.sh: add $BIN_DIR to PATH" >&2 ;;
esac
"$BIN_DIR/csharpc" --help >/dev/null
echo "install.sh: done. Try: csharpc hello.cs -o hello && ./hello"
