# Changelog

## [Unreleased]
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
