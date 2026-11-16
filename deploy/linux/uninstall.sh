#!/usr/bin/env bash
# Removes PrintPilotProxy from a Linux (systemd) system.
#
#   sudo /opt/printpilotproxy/uninstall.sh          remove the program; keep configuration, state and logs
#   sudo /opt/printpilotproxy/uninstall.sh --purge  also delete /etc, /var/lib and /var/log folders and the account
#
# Safe to run again. Firewall openings you added by hand are not touched.
set -euo pipefail

readonly SERVICE_USER="printpilotproxy"
readonly SERVICE_GROUP="printpilotproxy"
readonly PREFIX="/opt/printpilotproxy"
readonly UNIT_NAME="printpilotproxy.service"
readonly UNIT_PATH="/etc/systemd/system/${UNIT_NAME}"
readonly CLI_LINK="/usr/local/bin/printpilotproxy"

purge=0

usage() {
    sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//'
}

die() {
    echo "uninstall.sh: $*" >&2
    exit 1
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --purge) purge=1 ;;
        -h | --help) usage; exit 0 ;;
        *) usage >&2; die "unknown option: $1" ;;
    esac
    shift
done

[ "$(id -u)" -eq 0 ] || die "run as root (sudo $0)."

if command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then
    systemctl disable --now "${UNIT_NAME}" > /dev/null 2>&1 || true
fi
rm -f "${UNIT_PATH}"
if command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then
    systemctl daemon-reload
fi

if [ -L "${CLI_LINK}" ]; then
    rm -f "${CLI_LINK}"
fi

# The script itself lives in ${PREFIX}; bash has already read it, so removing the folder is safe.
rm -rf "${PREFIX:?}"
echo "PrintPilotProxy program files removed."

if [ "${purge}" -eq 1 ]; then
    rm -rf /etc/printpilotproxy /var/lib/printpilotproxy /var/log/printpilotproxy /run/printpilotproxy
    if id -u "${SERVICE_USER}" > /dev/null 2>&1; then
        userdel "${SERVICE_USER}" || true
    fi
    if getent group "${SERVICE_GROUP}" > /dev/null; then
        groupdel "${SERVICE_GROUP}" || true
    fi
    echo "Configuration, state, logs and the ${SERVICE_USER} account removed."
else
    echo "Kept: /etc/printpilotproxy (configuration), /var/lib/printpilotproxy (state, backups, secret key), /var/log/printpilotproxy."
    echo "Run with --purge to delete them."
fi
