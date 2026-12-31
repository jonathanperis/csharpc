#!/usr/bin/env bash
set -euo pipefail

# Disable unused preinstalled Microsoft/Azure apt lists on Ubuntu runners so
# intermittent packages.microsoft.com HTTP 403 errors do not fail CI jobs,
# then run apt-get update and apt-get install with bounded retries.

packages_str="${APT_PACKAGES:-}"
do_update="${APT_UPDATE:-true}"
update_timeout="${APT_UPDATE_TIMEOUT:-300}"
install_timeout="${APT_INSTALL_TIMEOUT:-600}"
link_clang="${APT_LINK_CLANG:-false}"
max_attempts="${APT_MAX_ATTEMPTS:-3}"
retry_delay="${APT_RETRY_DELAY:-5}"
apt_etc_dir="${APT_ETC_DIR:-/etc/apt}"
bin_dir="${APT_BIN_DIR:-/usr/bin}"
local_bin_dir="${APT_LOCAL_BIN_DIR:-/usr/local/bin}"

read -r -a packages <<< "$packages_str"
if [ "${#packages[@]}" -eq 0 ]; then
  echo "::error::APT_PACKAGES must not be empty" >&2
  exit 1
fi

run_priv() {
  if [ "$(id -u)" -eq 0 ]; then
    "$@"
  else
    sudo "$@"
  fi
}

disable_microsoft_apt_sources() {
  local sources_dir="$apt_etc_dir/sources.list.d"
  local main_list="$apt_etc_dir/sources.list"
  local f

  if [ -d "$sources_dir" ]; then
    # Remove known Microsoft/Azure lists unconditionally, plus any other non-Ubuntu
    # .list/.sources file in sources.list.d referencing packages.microsoft.com.
    # Removing whole .sources files avoids leaving broken DEB822 stanzas.
    run_priv rm -f \
      "$sources_dir"/microsoft-prod.list \
      "$sources_dir"/microsoft-prod.sources \
      "$sources_dir"/azure-cli.list \
      "$sources_dir"/azure-cli.sources \
      "$sources_dir"/*microsoft*.list \
      "$sources_dir"/*microsoft*.sources

    for f in "$sources_dir"/*.list "$sources_dir"/*.sources; do
      [ -f "$f" ] || continue
      case "${f##*/}" in
        ubuntu.list|ubuntu.sources|ubuntu-esm*.list|ubuntu-esm*.sources) continue ;;
      esac
      if run_priv grep -qi 'packages\.microsoft\.com' "$f"; then
        run_priv rm -f "$f"
      fi
    done
  fi

  if [ -f "$main_list" ] && run_priv grep -qi 'packages\.microsoft\.com' "$main_list"; then
    run_priv sed -i '/packages\.microsoft\.com/Id' "$main_list"
  fi
}

run_with_timeout() {
  local seconds="$1"
  shift
  if [ "${seconds:-0}" -gt 0 ]; then
    run_priv timeout "$seconds" "$@"
  else
    run_priv "$@"
  fi
}

rc=0
for ((attempt = 1; attempt <= max_attempts; attempt++)); do
  need_update="$do_update"
  if [ "$attempt" -gt 1 ]; then
    # Refresh apt indices before retrying a failed install (e.g., stale mirror state).
    need_update="true"
  fi

  if [ "$need_update" = "true" ]; then
    disable_microsoft_apt_sources
    if run_with_timeout "$update_timeout" apt-get update && \
       run_with_timeout "$install_timeout" apt-get install -y "${packages[@]}"; then
      rc=0
      break
    else
      rc=$?
    fi
  else
    if run_with_timeout "$install_timeout" apt-get install -y "${packages[@]}"; then
      rc=0
      break
    else
      rc=$?
    fi
  fi

  if [ "$attempt" -lt "$max_attempts" ]; then
    echo "apt-get attempt $attempt/$max_attempts failed (exit $rc); retrying in ${retry_delay}s..." >&2
    run_priv dpkg --configure -a || true
    sleep "$retry_delay"
  fi
done

if [ "$rc" -ne 0 ]; then
  exit "$rc"
fi

if [ "$link_clang" = "true" ]; then
  run_priv ln -sf "$bin_dir/clang-20" "$local_bin_dir/clang"
  run_priv ln -sf "$bin_dir/ld.lld-20" "$local_bin_dir/ld.lld"
fi
