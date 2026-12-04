# Linux and macOS

Linux and macOS packages target x64 and arm64. The service and `printpilotproxy` command run on headless hosts. The
optional desktop archive adds the Avalonia graphical console. The CLI has English help and JSON output. [CLI reference](CLI.md)

## Verification

- **Linux x64**. The portable test suites and the packaged service, CLI and desktop app ran in an Ubuntu 24.04
  container. The desktop ran as a management group member and connected to the service account over the Unix socket.
  Tested engine start/stop, host list changes, listener port confirmation and a live switch to Turkish. A headless
  upgrade retained the configuration and desktop app. Normal uninstall kept the configuration.
- **Linux arm64**. The service, CLI and Avalonia dashboard ran in an Ubuntu 24.04 ARM64 container under emulation.
  The CLI read status and controlled the engine through the Unix socket.
- **macOS Intel and Apple Silicon**. The archives were built and checked for the expected CPU architecture, executable
  file modes and app bundle metadata. Launchd, Gatekeeper and native UI verification require a Mac.

Earlier Linux checks covered CONNECT traffic, UDP discovery and validation of the systemd unit. Systemd as PID 1 and
physical network adapter changes remain to be verified.

## What is where

| | Linux | macOS |
|---|---|---|
| Program | `/opt/printpilotproxy/service`, `/opt/printpilotproxy/cli` | same |
| Command | `/usr/local/bin/printpilotproxy` (symlink) | same |
| Optional desktop app | `/opt/printpilotproxy/desktop/PrintPilotProxy.Desktop` | `/opt/printpilotproxy/desktop/PrintPilotProxy.app` |
| Configuration | `/etc/printpilotproxy/config.json` | `/Library/Application Support/PrintPilotProxy/config.json` |
| State (instance id, backups, secret key, engine files) | `/var/lib/printpilotproxy` (`backups/`, `secret.key`) | `/Library/Application Support/PrintPilotProxy/data`, `.../backups` |
| Logs | `/var/log/printpilotproxy/service*.log` and the journal | `/Library/Logs/PrintPilotProxy` |
| Management socket | `/run/printpilotproxy/management.sock` | `/Library/Application Support/PrintPilotProxy/run/management.sock` |
| Service | systemd unit `printpilotproxy.service` | launchd daemon `com.printpilotproxy.service` |
| Account | user and group `printpilotproxy` (no login) | same |

`PRINTPILOTPROXY_ROOT=<folder>` moves configuration, state, logs and the socket (`<folder>/run/management.sock`) under one
folder, for a test run without root; `PRINTPILOTPROXY_SOCKET=<path>` overrides only the socket. Set the same variables
for the service, CLI and desktop app when you use them.

On macOS the socket is kept in the product folder rather than `/var/run`: `/var/run` is emptied at every boot and launchd
cannot create a folder there for a daemon that does not run as root.

## Who may manage the proxy

The socket is mode 0660 in a 0750 folder, both owned by `printpilotproxy:printpilotproxy`, and the service checks the
caller's kernel-reported identity on every connection (SO_PEERCRED on Linux, LOCAL_PEERCRED on macOS):

- **root** (`sudo printpilotproxy ...`) and the service account: everything.
- **members of the `printpilotproxy` group**: everything, like the person at the console on Windows. Set
  `Environment=Ipc__RequireAdministrator=true` in the unit (or `Ipc:RequireAdministrator` in
  `/opt/printpilotproxy/service/appsettings.json`) to restrict changes to root.
- **everyone else**: cannot open the socket (`Permission denied`, exit code 4). If the socket mode were widened by hand,
  they would still only get read-only commands.

```sh
sudo usermod -aG printpilotproxy alice          # Linux; log in again afterwards
sudo dseditgroup -o edit -a alice -t user printpilotproxy   # macOS
```

## Headless Linux server walkthrough

The steps below use the x64 archive; use `linux-arm64` on ARM servers. The archive is self-contained: no .NET runtime
and no desktop libraries are needed. Minimal server images without ICU need the distro's ICU package, for example
`libicu78` on Ubuntu 26.04, `libicu74` on Ubuntu 24.04 or `libicu` on RHEL/Fedora.

### 1. Install

```sh
tar -xzf PrintPilotProxy-1.3.0-linux-x64.tar.gz
cd printpilotproxy-1.3.0-linux-x64
sudo ./install.sh
```

`install.sh` creates the `printpilotproxy` user and group, copies the program to `/opt/printpilotproxy`, links
`/usr/local/bin/printpilotproxy`, creates `/etc/printpilotproxy`, `/var/lib/printpilotproxy` and
`/var/log/printpilotproxy` (owner `printpilotproxy`, mode 0750), installs and enables the systemd unit and starts it.
`--no-start` installs without starting. It is safe to run again.

A new installation starts in `AllowAll` mode with destination port restrictions off so LAN PrintPilot clients can connect right away. Switch to `AllowList` (`printpilotproxy access mode allow-list --yes`) and add allowed clients when locking down production networks.

### 2. Allow a client and check the status

```sh
sudo usermod -aG printpilotproxy "$USER"      # optional: manage without sudo (log in again)
printpilotproxy clients add 192.168.10.25 --name "Front desk PC"
printpilotproxy clients add 10.20.0.0/24 --name "Ward 3"
printpilotproxy status
printpilotproxy audit
```

To bind to one adapter instead of every usable address: `printpilotproxy interfaces`, then
`printpilotproxy listener set --mode adapter --adapter ens18 --yes`. Linux adapter names are the kernel names (`eth0`,
`ens18`, `enp3s0`, `wlp2s0`). Links that report the operational state "unknown" (VPN `tun`, `ppp`, some virtual
interfaces) are treated as up when they carry an address.

### 3. Open the firewall

The service does **not** change iptables, nftables, firewalld, ufw or pf: those belong to the distribution or to your
configuration management, and `printpilotproxy firewall status` says "not managed on this platform". Open TCP on the
listener port (default 3128) and UDP 37421 (discovery) for the client networks. Examples for 192.168.10.0/24:

ufw (Ubuntu, Debian):

```sh
sudo ufw allow from 192.168.10.0/24 to any port 3128 proto tcp
sudo ufw allow from 192.168.10.0/24 to any port 37421 proto udp
```

firewalld (RHEL, Rocky, Alma, Fedora, SUSE):

```sh
sudo firewall-cmd --permanent --new-zone=printpilot
sudo firewall-cmd --permanent --zone=printpilot --add-source=192.168.10.0/24
sudo firewall-cmd --permanent --zone=printpilot --add-port=3128/tcp --add-port=37421/udp
sudo firewall-cmd --reload
```

nftables (add to your `inet filter` input chain, e.g. in `/etc/nftables.conf`):

```
ip saddr 192.168.10.0/24 tcp dport 3128 accept
ip saddr 192.168.10.0/24 udp dport 37421 accept
```

Discovery answers are unicast replies to the client's port, so no outbound rule is needed for them on a stateful
firewall. Outbound, the server must reach the destinations (SMTP ports 25/465/587, HTTPS 443) or the upstream proxy.

### 4. Logs

```sh
printpilotproxy logs tail -n 100        # the service log file (group members can read it)
printpilotproxy logs tail -f
journalctl -u printpilotproxy -f        # the same lines in the journal
printpilotproxy logs level Debug        # per-connection trace, no restart; set back to Information afterwards
printpilotproxy requests -n 20
```

### 5. Upgrade

Extract the newer archive and run its `install.sh` again. It stops the service, replaces `/opt/printpilotproxy`, keeps
`/etc/printpilotproxy`, `/var/lib/printpilotproxy` (including `secret.key`, so the stored upstream password stays
readable) and the logs, and starts the service again.

### 6. Uninstall

```sh
sudo /opt/printpilotproxy/uninstall.sh          # keeps configuration, state and logs
sudo /opt/printpilotproxy/uninstall.sh --purge  # also deletes them and the printpilotproxy account
```

Firewall openings you added are not removed.

## The systemd unit

`deploy/linux/printpilotproxy.service` runs `Type=notify` (the host reports readiness to systemd), as
`User=printpilotproxy`, with `Restart=on-failure`, `After=network-online.target`, and the `ConfigurationDirectory`,
`StateDirectory`, `LogsDirectory` and `RuntimeDirectory` folders. Sandboxing: `ProtectSystem=strict` with
`ReadWritePaths=/etc/printpilotproxy`, `ProtectHome`, `PrivateTmp`, `PrivateDevices`, `NoNewPrivileges`, an empty
capability set, `RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK` (netlink is needed for interface
enumeration and address-change notifications) and the kernel/clock/hostname protections. Deliberately not set:
`MemoryDenyWriteExecute` (breaks the .NET JIT) and any network isolation. Console output goes to the journal without
colour codes; the file log is written as well.

`sudo systemctl edit printpilotproxy` adds overrides, e.g. `Environment=Ipc__RequireAdministrator=true`.

## Secrets

The upstream proxy password is encrypted with AES-256-GCM under a key in `/var/lib/printpilotproxy/secret.key`
(created on first use, mode 0600, readable only by the service account). This protects a copied or exported
`config.json`; it does not protect against root or anyone who can read the key file. Details in
[SECURITY.md](SECURITY.md#protecting-the-configuration-and-the-management-channel). A password stored on Windows (DPAPI)
cannot be read on Linux: set it again with `printpilotproxy upstream set --host ... --password`.

## Running without root (testing)

```sh
export PRINTPILOTPROXY_ROOT="$HOME/ppx"
/opt/printpilotproxy/service/PrintPilotProxy.Service &   # or the published folder
printpilotproxy status
```

## macOS

```sh
tar -xzf PrintPilotProxy-1.2.0-osx-arm64.tar.gz
sudo ./printpilotproxy-1.2.0-osx-arm64/install.sh
printpilotproxy status
```

`install.sh` creates the hidden `printpilotproxy` user and group with `dscl`, installs `/opt/printpilotproxy`, the
folders listed above and `/Library/LaunchDaemons/com.printpilotproxy.service.plist`, and loads it (`RunAtLoad`,
`KeepAlive` on crash). `sudo /opt/printpilotproxy/install.sh --uninstall [--purge]` removes it. The macOS application
firewall and pf are not configured; allow incoming connections for `PrintPilotProxy.Service` if the firewall is on.

The install script can ad-hoc sign local builds. Developer ID signing, Gatekeeper verification and notarization for
distribution require a Mac.

## Desktop management

Extract the archive ending in `-desktop.tar.gz` for your platform and run its `sudo ./install.sh`. Add your operator
account to the `printpilotproxy` group as described above, then sign out and back in. Launch the console from that
account's graphical session.

- Linux. Run `/opt/printpilotproxy/desktop/PrintPilotProxy.Desktop`. Avalonia uses X11 or XWayland and installed system
  fonts. On a minimal Debian or Ubuntu desktop, install `libx11-6 libxrandr2 libxi6 libxcursor1 libice6 libsm6 libfontconfig1`
  and a font package. [Avalonia Linux guide](https://docs.avaloniaui.net/docs/platform-specific-guides/linux)
- macOS. Run `open "/opt/printpilotproxy/desktop/PrintPilotProxy.app"`. Choose the archive for Intel (`osx-x64`) or
  Apple Silicon (`osx-arm64`).

The console shows service health, network settings, the client list, logs, diagnostics and the destination host list.
The Firewall page shows manual configuration on Linux and macOS. Settings changes use the same management channel
and account permissions as the CLI.

## Building the archives

`deploy/pack-unix.ps1` (PowerShell 7, runs on Windows or Linux) publishes the Service and CLI self-contained and
single-file for `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64` and writes
`publish\PrintPilotProxy-<version>-<rid>.tar.gz` plus `publish\SHA256SUMS-unix.txt`. It writes the tar file itself so
that the executables carry mode 0755 even when built on Windows, and it does not touch the other files in `publish\`.
A `.deb`/`.rpm` package is not provided.

Run `./deploy/pack-unix.ps1 -IncludeDesktop` to create the separate `PrintPilotProxy-<version>-<rid>-desktop.tar.gz`
archives and `SHA256SUMS-unix-desktop.txt`. Use `-OutputDir <folder>` for a verification build.
