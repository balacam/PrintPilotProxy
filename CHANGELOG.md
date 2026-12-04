# Changelog

## [1.3.0] - 2026-12-04

- Publish the Windows x64 and Linux x64/ARM64 packages at version 1.3.0.
- Add Docker Hub installation and management instructions for Linux and Docker Desktop.
- Document Ubuntu 26.04's ICU dependency and the distinction between LAN discovery and a published container port.

## [1.2.2] - 2026-12-03

### Added
- Added IPv6 LAN auto-discovery over UDP 37421 link-local multicast (`ff12::5050:922d`) alongside IPv4 broadcast (`255.255.255.255`), returning the matching IPv4 or IPv6 listener address for the client's subnet.

### Fixed
- Isolated `NamedPipeServerStream.RunAsClient` in `NamedPipeIpcServer.ResolveWindowsCallerIdentity` onto a flow-suppressed `ExecutionContext` so client impersonation state cannot leak into async continuations of the `LocalSystem` IPC handler (which caused `UnauthorizedAccessException` during configuration backup/save after the first `await` when applying settings from a non-elevated Windows desktop user).
- Prevented `WindowsPathProvider.EnsureDirectoriesExist` from re-granting `BUILTIN\Users` read access to the `backups` directory on repeated calls.

## [1.2.1] - 2026-12-03

### Added
- Added IPv6 LAN discovery support alongside IPv4 broadcast on UDP `37421`: `UdpBroadcastDiscoveryTransport` now binds a companion IPv6 socket (`[::]:37421`, `DualMode = false`) and joins the link-local multicast group `ff12::5050:922d` across operational IPv6 interfaces (re-joining on network changes). `ProxyDiscoveryService` resolves IPv6 clients to the matching adapter/prefix (preferring ULA over GUA and stripping server-local scope IDs), `UnobtaniumProxyEngine` formats IPv6 endpoints in RFC 3986 `[ip]:port` notation and adds a companion `[::]` listener in `AllInterfaces` mode when supported.
- Added Docker support (`Dockerfile`, `.dockerignore`, `deploy/docker/docker-compose.yml`, `docs/DOCKER.md`) with a non-root Linux container image running `PrintPilotProxy.Service` and the `printpilotproxy` CLI under `PRINTPILOTPROXY_ROOT=/data`.

### Changed
- New installations now default to `ClientAccess.Mode = AllowAll` and `Security.DestinationPortRestrictionsEnabled = false` (all destination ports allowed). Existing configurations keep their saved settings, and damaged files missing `clientAccess.mode` still fail closed to `AllowList` (PX-03).

### Fixed
- Fixed Windows named-pipe console-session detection (`NamedPipeIpcServer` called nonexistent `GetActiveConsoleSessionId` instead of `WTSGetActiveConsoleSessionId` in `kernel32.dll`, which silently fell back to session 0 and rejected non-elevated console users with `Access denied` on configuration updates and proxy control commands).

## [1.2.0] - 2026-12-03

- Added the Avalonia management console for Windows, Linux and macOS. It shares the management view models and 13 interface languages with WPF.
- Added optional Linux and macOS desktop archives for x64 and arm64. macOS desktop archives include a `.app` bundle.
- The Avalonia Security page edits allowed destination hosts. Network Settings preserves the listener mode and asks for confirmation before changing ports.
- The Unix service saves configuration and an updated upstream password in one operation. The desktop console shows the service’s connection, configuration and retry status.
- Includes the deny-by-default model and engine ACL and the translated connection warning threshold from the main branch.
- The desktop refreshes the open window when the interface language changes. Optional Unix socket credential queries keep the management connection open if the platform cannot return additional peer metadata.
- The Avalonia Diagnostics page renders localized status labels instead of Windows-only icon glyphs, and `deploy/linux/install.sh` explicitly sets executable permissions when installing the desktop binary.

## [1.1.0] - Development baseline
### Added (Linux and macOS, command-line management)
- The service and the command-line tool build and run on Linux (x64, arm64) and macOS (x64, arm64) as well as Windows. One cross-platform `net10.0` Service project chooses at run time: `UseWindowsService()` on Windows, `UseSystemd()` on Linux (`Type=notify` readiness, journal-friendly console output next to the file log), the console lifetime under launchd. `AddInfrastructureServices` registers the platform set (paths, secret protection, service manager, firewall, management channel) for the OS it runs on; the Windows set is unchanged. The WPF app stays Windows-only.
- Linux/macOS platform layer: `UnixPathProvider` (`/etc/printpilotproxy`, `/var/lib/printpilotproxy`, `/var/log/printpilotproxy`; `/Library/Application Support/PrintPilotProxy` and `/Library/Logs/PrintPilotProxy`; `PRINTPILOTPROXY_ROOT` override), 0600/0700/0750 modes as the counterpart of the Windows ACLs, `FileKeyDataProtector` (AES-256-GCM, key file 0600 in the state folder, values prefixed `ppx-aesgcm-v1:`) instead of DPAPI, `SystemdServiceManager`/`LaunchdServiceManager`, and `UnmanagedFirewallManager` (the service does not touch iptables/nftables/firewalld/ufw/pf; status, diagnostics and the firewall commands say "not managed" and point to `docs/LINUX.md`).
- Management channel on Linux/macOS: a Unix domain socket (`/run/printpilotproxy/management.sock`; macOS `/Library/Application Support/PrintPilotProxy/run/management.sock`), mode 0660 in a 0750 folder, with the same newline-delimited JSON protocol, size limit, connection budget and idle timeout as the named pipe (both now run one shared `IpcConnectionHandler`). Callers are identified by SO_PEERCRED / LOCAL_PEERCRED and mapped onto `IpcClientIdentity`: root and the service account like LocalSystem, members of the `printpilotproxy` group like the Windows console user (`Ipc:RequireAdministrator=true` limits changes to root), others read-only. The client picks the transport by OS (`LocalIpcClient`); a failed connection says whether the service is not running or access was denied (`IpcConnectException`, an `IOException`).
- Additive management messages: `GetBackups`, `BackupConfiguration`, `RestoreConfiguration` (a backup file name only, applied through the normal apply path) and `UpdateUpstreamProxy` (the service encrypts the password with its own protector, so a client never needs the key). `StatusResponse` adds `discoveryRunning`, `discoveryPort` and `platform`; `FirewallStatus` adds `managed`. Older clients ignore them; an older service answers the new messages with "Unknown management request.".
- `PrintPilotProxy.Cli` rewritten as the full management tool (`printpilotproxy` on Linux/macOS, `PrintPilotProxy.Cli.exe` on Windows): status, start/stop/restart, config show/validate/export/import/backup/backups/restore, listener, interfaces, clients, access mode, ports, hosts, auth, upstream (password only by prompt or `--password-stdin`), logs tail/level, requests, diagnostics, internet-test, audit, firewall, service status/install-hint, version. Help for every command with examples, `--json`, colour only on a terminal (`NO_COLOR`, `--no-color`), confirmation or `--yes` for commands that can cut clients off, documented exit codes 0-6. Reference: `docs/CLI.md` (generated by `scripts/generate-cli-doc.sh`).
- Deployment: `deploy/linux/printpilotproxy.service` (hardened systemd unit), `deploy/linux/install.sh` and `uninstall.sh [--purge]`, `deploy/macos/com.printpilotproxy.service.plist` and `deploy/macos/install.sh [--uninstall [--purge]]`, and `deploy/pack-unix.ps1`, which writes self-contained `PrintPilotProxy-<version>-<rid>.tar.gz` archives (mode 0755 executables, no GUI libraries) to `publish\` without touching the Windows release files. No `.deb`/`.rpm`, no macOS signing, notarization or `.pkg`.
- Tests: `tests/PrintPilotProxy.Cli.Tests` (parsing, help for every command, exit codes, confirmation, JSON shape, password never accepted as an argument), Unix platform, IPC and protector tests (Unix-only ones are skipped on Windows) and service tests for the new messages. `PrintPilotProxy.Service.Tests` targets `net10.0`, so it runs on Linux.
### Changed (Linux and macOS work)
- `PrintPilotProxy.Cli start` now starts the engine in the installed service (it used to run a throwaway engine on 127.0.0.1:8080 in the console; that is `standalone` now). `stop`, `status`, `validate [file]` (alias of `config validate`), `version` and `help` keep working; `status` prints a table instead of raw JSON (`--json` for the payload); `stop` asks for confirmation or `--yes`.
- The engine's unused root certificate folder comes from `IPlatformPathProvider.EngineDirectory`: unchanged on Windows (next to config.json), the state folder on Linux/macOS.
- Adapter discovery (`NetworkInterfaceDiscovery`; `WindowsNetworkDiscovery` kept as an alias) also accepts links whose state is "unknown" on Linux/macOS when they carry an address (VPN tun, ppp); Windows is unchanged (Up only).
- On Linux/macOS the firewall apply/remove commands are refused with an explanation instead of reporting success.
- The diagnostics "Service" and "IPC" checks name the systemd/launchd service and the Unix socket off Windows; on Windows they are unchanged.
### Security
- A configuration file without a `clientAccess` section or mode loads as `AllowList` with a warning (PX-03). Existing client entries and explicit access modes are preserved. Restored backups and imported files follow the same rule. Management updates require an explicit access mode.
- Optional destination host allow list (PX-05): `security.destinationHostRestrictionsEnabled` (default `false`) and `security.allowedDestinationHosts` (exact name, `*.domain`, IP, CIDR). When enabled, a CONNECT or plain HTTP request to any other host gets 403. Matching is on the requested host and is not DNS-pinned (see `docs/SECURITY.md`). Validated, audited (SEC008, Info hint while off), applied without a proxy restart; no UI yet, and the Management App keeps the fields when it saves.
- The managed Windows Firewall rule is narrowed from "any protocol, any port" for the service executable to inbound TCP on the listener port (`PrintPilotProxy`) plus inbound UDP 37421 (`PrintPilotProxy Discovery (UDP-In)`). Program scope, remote-address scope and the all-profiles setting are unchanged. The rule follows a listener port change, and an upgrade replaces the old broad rule by name the first time the service applies its firewall configuration. `deploy/Install-PrintPilotProxy.ps1` no longer adds an inbound rule for `PrintPilotProxy.App.exe` and creates the same two rules as the service.
### Changed
- Logging: the per-connection step-by-step `[DIAG]` lines (connection accepted, CONNECT received, authentication, destination check, outbound connection, tunnel established/failed) are Debug instead of Information. Each request is one line: `Proxy request: ...` (Information, governed by `Logging.RequestLoggingEnabled` as before), `Proxy request denied: ... - <status>: <reason>` and `Proxy request failed: ...` (Warning, always written). `Logging.MinimumLevel` now takes effect when a configuration is applied, without a service restart. The file sink stays synchronous.
- The access control list evaluates without locks: `Refresh` builds an immutable snapshot with every IP/CIDR entry parsed once and the ports in a set. Matching is identical to `NetworkValidator.IsMatch`. The snapshot no longer follows later in-place edits of the configuration object passed to `Refresh` (nothing in the product did that).
- The management app polls the service once every 5 s for all pages (`StatusPoller`) instead of one timer and one set of requests per page; the configuration is fetched only while a page that shows it is open, and nothing else is requested while the service does not answer.
- The service checks port availability on exactly the addresses the engine binds (`ListenerAddressResolver`); `Auto` mode used to be checked against every interface address.
- `PrintPilotProxy.sln` no longer builds the WiX installer, and the installer's default output is its own `bin\` folder: `dotnet build PrintPilotProxy.sln` works on a fresh clone and never overwrites the released MSI in `publish\`. `deploy/pack.ps1` passes the `publish\` output path explicitly.
### Added
- `StatusResponse` carries the supervision state (`desiredRunning`, `startRetryPending`, `failedStartAttempts`, `nextStartAttempt`, `lastStartError`) and `configurationError`; request entries carry `outcome`. All additive.
- `tests/PrintPilotProxy.Service.Tests` for the service worker.
### Fixed
- An unreadable `config.json` at service start left the proxy unsupervised, and the management app could not replace it (the apply path loaded the old file first and failed). Now the service stays up with the proxy closed, reports the reason in the status and the security audit, shows the closed defaults to the app, and an applied configuration replaces the file (the unreadable one is kept as a backup) and starts the proxy according to its `AutoStartProxy`.
- Service shutdown stopped the engine and discovery without the command gate, so a management command arriving at that moment could race it; shutdown now takes the gate and refuses later commands.
- The start-up configuration load could be overtaken by a configuration applied over the pipe in the same moment; it now runs under the command gate.
- `docs/DEPLOYMENT.md` named a firewall rule and a ProductCode the product does not use.
### Not changed
- `ProxyStatus.TotalBytesTransferred` still excludes CONNECT tunnel traffic: Unobtanium 0.1.5 reports only the client-to-destination direction of a non-decrypted tunnel. It is now documented as plain-HTTP response bodies only.
### Changed
- Runtime moved from .NET 8 (out of support since 2026-11-10) to .NET 10 LTS: `net10.0` / `net10.0-windows`, `Microsoft.Extensions.*` and `System.Security.Cryptography.ProtectedData` 10.0.14, Serilog.Extensions.Hosting 10.0.0, Serilog.Sinks.File 7.0.0, Serilog.Sinks.Console 6.1.1. The legacy `System.IO.Pipes.AccessControl` and `System.IO.FileSystem.AccessControl` 5.0.0 packages and the App's redundant ProtectedData reference were removed (the APIs are part of the framework). The C# language version is no longer pinned (SDK default, C# 14). The self-contained publish layout, including the native WPF libraries the MSI lists, is unchanged.
- Engine start at service start is no longer limited to three attempts. While the proxy should run and `Service.AutoRestartOnFailure` is true, a failed start is retried indefinitely with exponential backoff from `RestartDelaySeconds` up to 5 minutes, reloading config.json each time; the first failure is logged with its exception, repeats as one warning line. With `AutoRestartOnFailure` false a single attempt is made, as before. The management channel answers throughout.
- The MSI derives its version and file name from `Directory.Build.props` (it was named 1.0.1 while the package said 1.0.2); `deploy/pack.ps1` passes `-Version` through to it, and assembly/file versions follow the same value. The stale "v0.9.3" header in `Install-PrintPilotProxy.ps1` was removed.
### Added
- Runtime supervision (`ProxySupervisor`): an engine found `Stopped` or `Faulted`, or a dead UDP discovery listener, is restarted with the same backoff while the operator wants the proxy running. `StopProxy` is never undone. Supervision runs under the same gate as the management commands.
- IP address change handling: in `Auto` and `SpecificAdapter` listener modes the service rebinds its listeners a few seconds after an address change (DHCP renewal, adapter replug), closing only vanished addresses and binding new ones, so tunnels on unchanged addresses keep running. A start waiting out its backoff is retried as soon as an address appears.
- The MSI configures Windows service recovery (restart after 60 s, three times, reset after one day), matching `deploy/Install-PrintPilotProxy.ps1`.
- Engine contract tests over real loopback sockets (`IProxyEngine` only), an opt-in soak test, `scripts/verify.ps1` and an opt-in sample pre-push hook.
### Fixed
- A status request while the engine was stopping could fail with "collection was modified": the listener list is now always accessed under its lock.
- Running the test suite no longer creates `C:\ProgramData\PrintPilotProxy` (engine root certificate and App navigation log now take their folder from an injectable path).
- `SpecificAdapter` listener mode now binds every usable address of the adapter. It used to bind only the first one, which Windows often lists as IPv6, leaving IPv4 clients unable to connect.
- The upstream proxy password is entered in a masked password box instead of a plain text box, and a failure to encrypt it is reported instead of silently keeping the old password.
- The About page, the page headings and the Internet Connection section are translated in all 13 UI languages; internet test results are shown as translated sentences instead of raw codes.
- The About page describes what the product does: an HTTP CONNECT tunnel for PrintPilot clients, not a print stream relay.
### Changed
- Internal refactoring of the proxy engine and service worker: the access checks shared by CONNECT and plain HTTP requests, endpoint setup and IPC responses each live in one place. Behaviour is unchanged.

## [0.9.3] - 2026-08-22
### Fixed
- Fixed specific network adapter address resolution type mismatch bug (`string.Equals(IPAddress)`).
- Prevented secondary cleanup exception in `DisposeServer` from masking the primary proxy start failure message.
- Ensured `AdapterName` is correctly assigned on network configuration apply.

## [0.8.6] - 2026-08-21
### Added
- Added date display (yyyy-MM-dd HH:mm:ss) alongside time in Client Traffic logs and Dashboard activity tables.
- Widened Time column for full timestamp readability.

- Initial release of PrintPilotProxy
- Forward HTTP/HTTPS proxy with CONNECT tunneling
- Client IP/CIDR access control list
- Destination port restrictions
- WPF management interface
- Windows Service support
- Windows Firewall integration
- Configuration management with backup/restore
- Security audit
- Diagnostics
- Health monitoring
- Structured logging with Serilog
