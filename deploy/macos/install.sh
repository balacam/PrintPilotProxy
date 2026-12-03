#!/usr/bin/env bash
# Installs, upgrades or removes PrintPilotProxy on macOS (launchd daemon).
#
#   sudo ./install.sh                      install or upgrade and start the daemon
#   sudo ./install.sh --uninstall          remove the program; keep settings and logs
#   sudo ./install.sh --uninstall --purge  also remove settings, logs and the printpilotproxy account
#
# The binaries are not signed or notarized; Gatekeeper may need "xattr -dr com.apple.quarantine <folder>" on the
# extracted archive first. A .pkg installer is not provided. See docs/LINUX.md (macOS section).
set -euo pipefail

readonly SERVICE_USER="printpilotproxy"
readonly SERVICE_GROUP="printpilotproxy"
readonly PREFIX="/opt/printpilotproxy"
readonly LABEL="com.printpilotproxy.service"
readonly PLIST="/Library/LaunchDaemons/${LABEL}.plist"
readonly CLI_LINK="/usr/local/bin/printpilotproxy"
readonly APP_DIR="/Library/Application Support/PrintPilotProxy"
readonly LOG_DIR="/Library/Logs/PrintPilotProxy"

mode="install"
purge=0

die() {
    echo "install.sh: $*" >&2
    exit 1
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --uninstall) mode="uninstall" ;;
        --purge) purge=1 ;;
        -h | --help) sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) die "unknown option: $1" ;;
    esac
    shift
done

[ "$(id -u)" -eq 0 ] || die "run as root (sudo $0)."

# A free id below 500 (hidden system range) for the account and its group.
free_id() {
    local kind="$1" id=300
    while dscl . -list "/${kind}" "$( [ "${kind}" = Users ] && echo UniqueID || echo PrimaryGroupID )" | awk '{print $2}' | grep -qx "${id}"; do
        id=$((id + 1))
    done
    echo "${id}"
}

stop_daemon() {
    launchctl bootout "system/${LABEL}" > /dev/null 2>&1 || true
}

if [ "${mode}" = "uninstall" ]; then
    stop_daemon
    rm -f "${PLIST}"
    [ -L "${CLI_LINK}" ] && rm -f "${CLI_LINK}"
    rm -rf "${PREFIX:?}"
    if [ "${purge}" -eq 1 ]; then
        rm -rf "${APP_DIR:?}" "${LOG_DIR:?}"
        dscl . -delete "/Users/${SERVICE_USER}" > /dev/null 2>&1 || true
        dscl . -delete "/Groups/${SERVICE_GROUP}" > /dev/null 2>&1 || true
        echo "PrintPilotProxy, its settings, logs and account were removed."
    else
        echo "PrintPilotProxy was removed; settings in ${APP_DIR} and logs in ${LOG_DIR} were kept (--purge removes them)."
    fi
    exit 0
fi

source_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
for required in service/PrintPilotProxy.Service cli/printpilotproxy "${LABEL}.plist"; do
    [ -e "${source_dir}/${required}" ] || die "${required} is missing next to install.sh; run it from the extracted release archive."
done

# 1. Group and user (hidden, no login shell).
if ! dscl . -read "/Groups/${SERVICE_GROUP}" > /dev/null 2>&1; then
    gid="$(free_id Groups)"
    dscl . -create "/Groups/${SERVICE_GROUP}"
    dscl . -create "/Groups/${SERVICE_GROUP}" PrimaryGroupID "${gid}"
    dscl . -create "/Groups/${SERVICE_GROUP}" RealName "PrintPilotProxy"
    echo "Created group ${SERVICE_GROUP} (${gid})."
fi
gid="$(dscl . -read "/Groups/${SERVICE_GROUP}" PrimaryGroupID | awk '{print $2}')"
if ! dscl . -read "/Users/${SERVICE_USER}" > /dev/null 2>&1; then
    uid="$(free_id Users)"
    dscl . -create "/Users/${SERVICE_USER}"
    dscl . -create "/Users/${SERVICE_USER}" UniqueID "${uid}"
    dscl . -create "/Users/${SERVICE_USER}" PrimaryGroupID "${gid}"
    dscl . -create "/Users/${SERVICE_USER}" UserShell /usr/bin/false
    dscl . -create "/Users/${SERVICE_USER}" NFSHomeDirectory /var/empty
    dscl . -create "/Users/${SERVICE_USER}" RealName "PrintPilotProxy service"
    dscl . -create "/Users/${SERVICE_USER}" IsHidden 1
    echo "Created user ${SERVICE_USER} (${uid})."
fi

# 2. Program files (replaced on upgrade).
stop_daemon
install -d -m 0755 "${PREFIX}"
rm -rf "${PREFIX:?}/service" "${PREFIX:?}/cli"
cp -R "${source_dir}/service" "${source_dir}/cli" "${PREFIX}/"
desktop_app="${PREFIX}/desktop/PrintPilotProxy.app"
installed_desktop=0
if [ -x "${source_dir}/desktop/PrintPilotProxy.app/Contents/MacOS/PrintPilotProxy.Desktop" ]; then
    install -d -m 0755 "${PREFIX}/desktop"
    staging="$(mktemp -d "${PREFIX}/desktop/.install.XXXXXX")"
    trap 'rm -rf "${staging}"' EXIT
    cp -R "${source_dir}/desktop/PrintPilotProxy.app" "${staging}/"
    rm -rf "${desktop_app:?}"
    mv "${staging}/PrintPilotProxy.app" "${desktop_app}"
    installed_desktop=1
fi
install -d -m 0755 "${PREFIX}/docs"
for doc in docs/LINUX.md docs/CLI.md README.md LICENSE THIRD-PARTY-NOTICES.md; do
    [ -e "${source_dir}/${doc}" ] && cp "${source_dir}/${doc}" "${PREFIX}/docs/"
done
install -m 0755 "${source_dir}/install.sh" "${PREFIX}/install.sh"
chmod 0755 "${PREFIX}/service/PrintPilotProxy.Service" "${PREFIX}/cli/printpilotproxy"
# Apple Silicon only runs signed arm64 code. An archive built on Windows or Linux cannot be signed there, so the
# binaries get an ad-hoc signature here (no identity, no notarization; it only satisfies the kernel's check).
if command -v codesign > /dev/null 2>&1; then
    codesign --force --sign - "${PREFIX}/service/PrintPilotProxy.Service" "${PREFIX}/cli/printpilotproxy" \
        || echo "install.sh: ad-hoc signing failed; on Apple Silicon the binaries may be refused." >&2
    if [ "${installed_desktop}" -eq 1 ] && ! codesign --verify --deep "${desktop_app}" 2>/dev/null; then
        codesign --force --deep --sign - "${desktop_app}" \
            || echo "install.sh: ad-hoc signing failed for the desktop app." >&2
    fi
fi
chown -R root:wheel "${PREFIX}"
install -d -m 0755 /usr/local/bin
ln -sfn "${PREFIX}/cli/printpilotproxy" "${CLI_LINK}"

# 3. Settings, state, management socket folder and logs: service user and group only.
for dir in "${APP_DIR}" "${APP_DIR}/data" "${APP_DIR}/backups" "${APP_DIR}/run" "${LOG_DIR}"; do
    install -d -o "${SERVICE_USER}" -g "${SERVICE_GROUP}" -m 0750 "${dir}"
done
chmod 0700 "${APP_DIR}/backups"

# 4. The daemon.
install -m 0644 -o root -g wheel "${source_dir}/${LABEL}.plist" "${PLIST}"
launchctl bootstrap system "${PLIST}"
launchctl kickstart "system/${LABEL}" > /dev/null 2>&1 || true

cat <<EOF
PrintPilotProxy is installed in ${PREFIX} and running as ${SERVICE_USER}.
  Manage without sudo:  sudo dseditgroup -o edit -a <user> -t user ${SERVICE_GROUP}   (then log in again)
  Status:               printpilotproxy status
  The macOS application firewall (pf / Application Firewall) is not configured by this script.
EOF
if [ -d "${desktop_app}" ]; then
    echo "  Open the desktop app: open \"${desktop_app}\""
fi
