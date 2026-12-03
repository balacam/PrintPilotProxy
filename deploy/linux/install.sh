#!/usr/bin/env bash
# Installs or upgrades PrintPilotProxy on Linux (systemd).
#
#   sudo ./install.sh            install or upgrade, enable and start the service
#   sudo ./install.sh --no-start install or upgrade, do not start (e.g. to edit the configuration first)
#
# Run it from the extracted release archive (the folder that holds service/, cli/ and printpilotproxy.service).
# Safe to run again: existing configuration (/etc/printpilotproxy), state (/var/lib/printpilotproxy) and logs
# (/var/log/printpilotproxy) are kept; only the program files in /opt/printpilotproxy are replaced.
set -euo pipefail

readonly SERVICE_USER="printpilotproxy"
readonly SERVICE_GROUP="printpilotproxy"
readonly PREFIX="/opt/printpilotproxy"
readonly UNIT_NAME="printpilotproxy.service"
readonly UNIT_PATH="/etc/systemd/system/${UNIT_NAME}"
readonly CLI_LINK="/usr/local/bin/printpilotproxy"
readonly CONFIG_DIR="/etc/printpilotproxy"
readonly STATE_DIR="/var/lib/printpilotproxy"
readonly LOG_DIR="/var/log/printpilotproxy"

start_service=1

usage() {
    sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'
}

die() {
    echo "install.sh: $*" >&2
    exit 1
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --no-start) start_service=0 ;;
        -h | --help) usage; exit 0 ;;
        *) usage >&2; die "unknown option: $1" ;;
    esac
    shift
done

[ "$(id -u)" -eq 0 ] || die "run as root (sudo ./install.sh)."

source_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
for required in service/PrintPilotProxy.Service cli/printpilotproxy printpilotproxy.service uninstall.sh; do
    [ -e "${source_dir}/${required}" ] || die "${required} is missing next to install.sh; run it from the extracted release archive."
done

have_systemd=0
if command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then
    have_systemd=1
fi

# 1. Account: a system user without a login shell or home, and its group (management permission).
if ! getent group "${SERVICE_GROUP}" > /dev/null; then
    groupadd --system "${SERVICE_GROUP}"
    echo "Created group ${SERVICE_GROUP}."
fi
if ! id -u "${SERVICE_USER}" > /dev/null 2>&1; then
    nologin="$(command -v nologin || echo /usr/sbin/nologin)"
    useradd --system --gid "${SERVICE_GROUP}" --no-create-home --home-dir "${STATE_DIR}" --shell "${nologin}" "${SERVICE_USER}"
    echo "Created user ${SERVICE_USER}."
fi

# 2. Stop a running instance for the upgrade (the unit restarts below).
was_active=0
if [ "${have_systemd}" -eq 1 ] && systemctl is-active --quiet "${UNIT_NAME}"; then
    was_active=1
    systemctl stop "${UNIT_NAME}"
fi

# 3. Program files: copied next to the old ones, then swapped, so a failed copy leaves the old version in place.
install -d -m 0755 "${PREFIX}"
staging="$(mktemp -d "${PREFIX}/.install.XXXXXX")"
trap 'rm -rf "${staging}"' EXIT
cp -R "${source_dir}/service" "${source_dir}/cli" "${staging}/"
parts=(service cli docs)
if [ -f "${source_dir}/desktop/PrintPilotProxy.Desktop" ]; then
    cp -R "${source_dir}/desktop" "${staging}/"
    chmod 0755 "${staging}/desktop/PrintPilotProxy.Desktop"
    parts+=(desktop)
fi
install -d -m 0755 "${staging}/docs"
for doc in docs/LINUX.md docs/CLI.md README.md LICENSE THIRD-PARTY-NOTICES.md; do
    if [ -e "${source_dir}/${doc}" ]; then
        cp "${source_dir}/${doc}" "${staging}/docs/"
    fi
done
chmod 0755 "${staging}/service/PrintPilotProxy.Service" "${staging}/cli/printpilotproxy"
chown -R root:root "${staging}"
for part in "${parts[@]}"; do
    rm -rf "${PREFIX:?}/${part}.old"
    if [ -e "${PREFIX}/${part}" ]; then
        mv "${PREFIX}/${part}" "${PREFIX}/${part}.old"
    fi
    mv "${staging}/${part}" "${PREFIX}/${part}"
    rm -rf "${PREFIX:?}/${part}.old"
done
install -m 0755 "${source_dir}/uninstall.sh" "${PREFIX}/uninstall.sh"
ln -sfn "${PREFIX}/cli/printpilotproxy" "${CLI_LINK}"

# 4. Data folders. systemd creates state/log/runtime folders itself; the configuration folder must be writable by the
#    service (it saves config.json), which ConfigurationDirectory= alone does not arrange.
install -d -o "${SERVICE_USER}" -g "${SERVICE_GROUP}" -m 0750 "${CONFIG_DIR}" "${STATE_DIR}" "${LOG_DIR}"
chown "${SERVICE_USER}:${SERVICE_GROUP}" "${CONFIG_DIR}" "${STATE_DIR}" "${LOG_DIR}"
chmod 0750 "${CONFIG_DIR}" "${STATE_DIR}" "${LOG_DIR}"

# 5. The unit.
install -m 0644 "${source_dir}/printpilotproxy.service" "${UNIT_PATH}"
if [ "${have_systemd}" -eq 1 ]; then
    systemctl daemon-reload
    systemctl enable "${UNIT_NAME}" > /dev/null
    if [ "${start_service}" -eq 1 ] || [ "${was_active}" -eq 1 ]; then
        systemctl restart "${UNIT_NAME}"
        echo "Service ${UNIT_NAME} is enabled and started."
    else
        echo "Service ${UNIT_NAME} is enabled; start it with: systemctl start printpilotproxy"
    fi
else
    # Without systemd nobody creates RuntimeDirectory=; the service user could not create it under /run itself.
    install -d -o "${SERVICE_USER}" -g "${SERVICE_GROUP}" -m 0750 /run/printpilotproxy
    echo "systemd is not running on this system: the unit was copied to ${UNIT_PATH} but not enabled."
    echo "Start the service by hand as ${SERVICE_USER}: ${PREFIX}/service/PrintPilotProxy.Service"
fi

cat <<EOF

PrintPilotProxy is installed in ${PREFIX}.
Next steps:
  1. Let an administrator manage it without sudo:  usermod -aG ${SERVICE_GROUP} <user>   (then log in again)
  2. Allow a client:                               printpilotproxy clients add 192.168.10.25 --name "Front desk"
  3. Check:                                        printpilotproxy status
  4. Open the firewall for TCP 3128 and UDP 37421 (not done by this script): see ${PREFIX}/docs/LINUX.md
EOF
if [ -x "${PREFIX}/desktop/PrintPilotProxy.Desktop" ]; then
    echo "Open the desktop app from a graphical session: ${PREFIX}/desktop/PrintPilotProxy.Desktop"
fi
