# PrintPilotProxy - Project Context

## Project Identity
**PrintPilotProxy** is a secure, forward HTTP/HTTPS proxy service designed specifically to enable **PrintPilot clients** to communicate safely over restricted networks.

## Project Purpose & Scope
In highly secured environments (such as hospitals, financial institutions, or corporate intranets), print clients are often isolated behind strict firewalls and cannot connect directly to external mail/SMTP servers. 
PrintPilotProxy solves this problem by acting as a controlled intermediary. It securely tunnels traffic through the perimeter firewall while providing granular access control (IP ACLs), destination port restrictions, cryptographic authentication (HMAC), and detailed traffic monitoring.

## PrintPilot ↔ PrintPilotProxy Relationship
- **Why it exists**: To act as a secure bridge for isolated PrintPilot clients that lack direct outbound internet access.
- **Auto-Discovery**: PrintPilot clients automatically locate the proxy on the LAN via UDP broadcasts on port 37421. The proxy responds with its IP, port, and authentication requirements.
- **Communication Flow**: PrintPilot sends standard HTTP `CONNECT` requests to the proxy (TCP 3128). The proxy establishes a blind TCP tunnel to the external server (e.g., SMTP). The client and external server communicate securely via TLS over this tunnel.
- **Authentication**: If enabled, PrintPilot sends a `PrintPilot-HMAC` zero-touch cryptographic signature in the `Proxy-Authorization` header.
- **Security Boundaries**: The proxy validates the IP ACL, the HMAC signature (if enabled), the destination port and (if enabled) the requested destination host. It does not perform SSL/TLS decryption (no MITM). It simply forwards the encrypted traffic.

## Architecture Summary
The project is built on .NET 10 (LTS) and consists of cleanly separated layers:
- **Service**: A headless Windows Service (`PrintPilotProxy.Service`) that hosts the proxy engine.
- **Proxy**: The proxy engine implementation (`PrintPilotProxy.Proxy`) wrapping Unobtanium Web Proxy.
- **Core**: Platform-agnostic domain models, interfaces, and business logic (`PrintPilotProxy.Core`).
- **Infrastructure**: Platform-specific implementations for I/O, IPC, and security (`PrintPilotProxy.Infrastructure`).
- **App**: A WPF-based graphical management interface (`PrintPilotProxy.App`).
- **Cli**: A command-line tool for headless configuration (`PrintPilotProxy.Cli`).

## Runtime & Communication Model
1. **Client to Proxy (Tunneling)**: Clients connect to the proxy via TCP (default port 3128) and issue HTTP CONNECT requests.
2. **Auto-Discovery**: Clients use UDP broadcasts on port 37421.
3. **IPC (Inter-Process Communication)**: The Management App (`PrintPilotProxy.App`) communicates with the background Windows Service (`PrintPilotProxy.Service`) using Named Pipes to read status and update configurations without requiring manual file edits.

## Security Model Overview
The proxy operates on a "deny-by-default" principle:
- **Network ACL**: Client IP addresses must be explicitly allowed.
- **HMAC Authentication**: Optional HMAC checks protocol membership and replay freshness. Its secret is derived from shared client/proxy code, so it is not a unique device or application identity; keep IP ACLs and firewall restrictions.
- **Destination Restrictions**: Outbound connections are restricted to specific ports (e.g., 80, 443), and optionally to a destination host allow list (name, `*.domain`, IP or CIDR; matched on the requested host, not DNS-pinned; off by default).
- **Fail closed**: a configuration file that does not state its client access mode is loaded as `AllowList`; an unreadable file keeps the proxy stopped until a valid configuration is applied.
- **No Interception**: The proxy does NOT perform SSL/TLS decryption.

## Important Implementation Notes
- Configuration is stored locally at `C:\ProgramData\PrintPilotProxy\config.json`.
- The root certificate for the underlying Unobtanium engine is stored in `C:\ProgramData\PrintPilotProxy\rootCert.pfx` (used for engine initialization, though MITM is disabled). Its folder comes from `IPlatformPathProvider.ConfigurationDirectory`; `WindowsPathProvider` resolves `C:\ProgramData\PrintPilotProxy` from CommonApplicationData. Tests pass a temporary provider and must never create the real folder.
- The service supervises the engine (`ProxySupervisor`): unlimited retries with capped backoff while the proxy should run and `AutoRestartOnFailure` is true, listener rebinding after IP address changes in `Auto`/`SpecificAdapter` mode, and a `StopProxy` is never undone. See `docs/ARCHITECTURE.md`.
- The version lives only in `Directory.Build.props`; the installer derives its version and file name from it. The solution build skips the installer; only `deploy/pack.ps1` writes release artifacts into `publish\`.
- The service manages two inbound firewall rules for its executable: TCP on the listener port and UDP 37421 (discovery), every profile.
- `Logging.MinimumLevel` applies without a restart; per-connection diagnostics are Debug.
- Core targets `net10.0`, not .NET Standard (the Service, App and App tests target `net10.0-windows`). The host and WPF management app are Windows-specific; a Linux/systemd deployment is not implemented here.
- **Build & Test Ambiguity (MSB1011)**: The repository contains both `PrintPilotProxy.sln` and `PrintPilotProxy.slnx`. Developers and AI assistants must explicitly target `PrintPilotProxy.sln` (e.g., `dotnet build PrintPilotProxy.sln` and `dotnet test PrintPilotProxy.sln`) to avoid MSBuild error `MSB1011`.


## Documentation Index

- `docs/AGENT_CONTEXT.md` - Actual defaults, management privileges, limits and cross-repository boundaries.

- `docs/ARCHITECTURE.md` - System overview, component breakdown, engine details.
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
