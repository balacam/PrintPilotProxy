# Changelog

## [1.1.0] - Unreleased
### Security
- A configuration file without a `clientAccess` section, or without `clientAccess.mode`, is loaded as `AllowList` (deny by default, keeping the clients it lists) with a warning, instead of the model default `AllowAll` (PX-03). The file is not rewritten. Files that state `AllowAll` (name or number) keep it; restored backups and imports follow the same rule, and an `UpdateConfiguration` over the management channel without `clientAccess.mode` is refused.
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
