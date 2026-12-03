# PrintPilotProxy - Project Context

## Project Identity
**PrintPilotProxy** is a secure, forward HTTP/HTTPS proxy service designed specifically to enable **PrintPilot clients** to communicate safely over restricted networks.

## Project Purpose & Scope
In highly secured environments (such as hospitals, financial institutions, or corporate intranets), print clients are often isolated behind strict firewalls and cannot connect directly to external mail/SMTP servers. 
PrintPilotProxy solves this problem by acting as a controlled intermediary. It securely tunnels traffic through the perimeter firewall while providing granular access control (IP ACLs), destination port restrictions, cryptographic authentication (HMAC), and detailed traffic monitoring.

## PrintPilot ↔ PrintPilotProxy Relationship
- **Why it exists**: To act as a secure bridge for isolated PrintPilot clients that lack direct outbound internet access.
- **Auto-Discovery**: PrintPilot clients automatically locate the proxy on the LAN via UDP on port 37421 using IPv4 broadcast (`255.255.255.255`) and IPv6 link-local multicast (`ff12::5050:922d`). The proxy responds with its matching IPv4 or IPv6 IP, port, and authentication requirements.
- **Communication Flow**: PrintPilot sends standard HTTP `CONNECT` requests to the proxy (TCP 3128). The proxy establishes a blind TCP tunnel to the external server (e.g., SMTP). The client and external server communicate securely via TLS over this tunnel.
- **Authentication**: If enabled, PrintPilot sends a `PrintPilot-HMAC` zero-touch cryptographic signature in the `Proxy-Authorization` header.
- **Security Boundaries**: The proxy validates the IP ACL, the HMAC signature (if enabled), the destination port and (if enabled) the requested destination host. It does not perform SSL/TLS decryption (no MITM). It simply forwards the encrypted traffic.

## Architecture Summary
The project is built on .NET 10 (LTS) and consists of cleanly separated layers:
- **Service**: The headless service host (`PrintPilotProxy.Service`): a Windows Service, a systemd unit on Linux, a launchd daemon on macOS. One cross-platform `net10.0` project.
- **Proxy**: The proxy engine implementation (`PrintPilotProxy.Proxy`) wrapping Unobtanium Web Proxy.
- **Core**: Platform-agnostic domain models, interfaces, and business logic (`PrintPilotProxy.Core`).
- **Infrastructure**: Platform-specific implementations for I/O, IPC, and security (`PrintPilotProxy.Infrastructure`).
- **Management apps**: `PrintPilotProxy.App` is the Windows installer’s WPF console. `PrintPilotProxy.Desktop` is the Avalonia console for Windows, Linux and macOS. Both use the same view models, IPC client and 13 UI translations from `PrintPilotProxy.App.Core`.
- **Cli**: The command-line management tool (`PrintPilotProxy.Cli`; `printpilotproxy` on Linux/macOS), with English help for unattended and headless operation. Reference: `docs/CLI.md`.

## Runtime & Communication Model
1. **Client to Proxy (Tunneling)**: Clients connect to the proxy via TCP (default port 3128) and issue HTTP CONNECT requests.
2. **Auto-Discovery**: Clients use UDP on port 37421 (IPv4 broadcast and IPv6 link-local multicast `ff12::5050:922d`).
3. **IPC (Inter-Process Communication)**: The Management App and the CLI talk to the service over its local management channel to read status and update configurations: a named pipe on Windows, a Unix domain socket on Linux/macOS (same JSON protocol).

## Security Model Overview
The proxy provides optional LAN access control and traffic restrictions:
- **Network ACL**: New installations start in `AllowAll` mode so LAN PrintPilot clients work immediately; switch to `AllowList` to restrict access to explicit client IP/CIDR entries.
- **HMAC Authentication**: Optional HMAC checks protocol membership and replay freshness. Its secret is derived from shared client/proxy code, so it is not a unique device or application identity; keep IP ACLs and firewall restrictions.
- **Destination Restrictions**: Outbound destination port restrictions (`DestinationPortRestrictionsEnabled`, default `false`; ports `80, 443, 587, 465` when enabled) and an optional destination host allow list (name, `*.domain`, IP or CIDR; matched on the requested host, not DNS-pinned; off by default).
- **Fail closed on damaged files**: an existing configuration file that does not state its client access mode is loaded as `AllowList`; an unreadable file keeps the proxy stopped until a valid configuration is applied.
- **No Interception**: The proxy does NOT perform SSL/TLS decryption.

## Important Implementation Notes
- Configuration is stored locally at `C:\ProgramData\PrintPilotProxy\config.json` (Windows), `/etc/printpilotproxy/config.json` (Linux), `/Library/Application Support/PrintPilotProxy/config.json` (macOS). `InfrastructureServiceExtensions.AddInfrastructureServices` picks the platform implementation set at run time (`WindowsPathProvider`/`UnixPathProvider`, DPAPI/`FileKeyDataProtector`, SCM/systemd/launchd, Windows Firewall/`UnmanagedFirewallManager`, named pipe/Unix socket).
- The root certificate for the underlying Unobtanium engine is stored in `C:\ProgramData\PrintPilotProxy\rootCert.pfx` (used for engine initialization, though MITM is disabled). Its folder comes from `IPlatformPathProvider.EngineDirectory` (the configuration folder on Windows, the state folder `/var/lib/printpilotproxy` on Linux); `WindowsPathProvider` resolves `C:\ProgramData\PrintPilotProxy` from CommonApplicationData. Tests pass a temporary provider and must never create the real folder.
- The service supervises the engine (`ProxySupervisor`): unlimited retries with capped backoff while the proxy should run and `AutoRestartOnFailure` is true, listener rebinding after IP address changes in `Auto`/`SpecificAdapter` mode, and a `StopProxy` is never undone. See `docs/ARCHITECTURE.md`.
- The version lives only in `Directory.Build.props`; the installer derives its version and file name from it. The solution build skips the installer; only `deploy/pack.ps1` writes release artifacts into `publish\`.
- On Windows the service manages two inbound firewall rules for its executable: TCP on the listener port and UDP 37421 (discovery), every profile. On Linux/macOS it does not manage the firewall (`UnmanagedFirewallManager`); `docs/LINUX.md` has the ufw/firewalld/nftables commands.
- `Logging.MinimumLevel` applies without a restart; per-connection diagnostics are Debug.
- Core, Proxy, Infrastructure, Service, CLI and the Avalonia console target `net10.0`. WPF and its tests target `net10.0-windows`. See `docs/LINUX.md` for headless and graphical deployment and platform verification.
- **Build & Test Ambiguity (MSB1011)**: The repository contains both `PrintPilotProxy.sln` and `PrintPilotProxy.slnx`. Developers and AI assistants must explicitly target `PrintPilotProxy.sln` (e.g., `dotnet build PrintPilotProxy.sln` and `dotnet test PrintPilotProxy.sln`) to avoid MSBuild error `MSB1011`.


## Documentation Index

- `docs/AGENT_CONTEXT.md` - Actual defaults, management privileges, limits and cross-repository boundaries.

- `docs/ARCHITECTURE.md` - System overview, component breakdown, engine details.
- `docs/LINUX.md` - Linux and macOS installation, headless server walkthrough, firewall commands.
- `docs/DOCKER.md` - Docker container deployment, Compose setup, offline image loading, and host vs bridge networking.
- `docs/CLI.md` - Command-line reference (generated from the built-in help).
- `docs/COMMUNICATION.md` - Protocols (HTTP CONNECT, UDP Discovery, IPC, PrintPilot integration).
- `docs/SECURITY.md` - Security model, threat model, authentication details.
- `docs/CONFIGURATION.md` - Schema and properties of `config.json`.
- `docs/DEVELOPMENT.md` - Setup, coding guidelines.
- `docs/BUILD.md` - Building and packaging instructions.
- `docs/DEPLOYMENT.md` - Installation, upgrade, and uninstall procedures.
- `docs/ADMINISTRATION.md` - Network topology, firewall rules, service operations, and logging.
- `docs/TROUBLESHOOTING.md` - Diagnosing and resolving common issues.
- `docs/TESTING.md` - Running automated tests.
- `docs/GLOSSARY.md` - Project terminology.
