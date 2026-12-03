# Communication & Protocols

This document details the internal and external communication protocols used by PrintPilotProxy.

## 1. Proxy Tunneling (Client -> Proxy -> External)
The core proxy functionality is built on the standard HTTP `CONNECT` mechanism.

- **Port**: Default TCP `3128` (configurable).
- **Flow**:
  1. PrintPilot client opens a TCP connection to the proxy.
  2. Client sends an HTTP request: `CONNECT smtp.example.com:443 HTTP/1.1`.
  3. (Optional) Client includes `Proxy-Authorization: PrintPilot-HMAC ...`.
  4. Proxy validates ACL, Authentication, the destination port and (if enabled) the destination host allow list. A refusal is `403 Forbidden` (ACL, port, host), `407` with `Proxy-Authenticate: PrintPilot-HMAC realm="PrintPilotProxy"` (authentication) or `400` (no destination).
  5. Proxy establishes a TCP connection to `smtp.example.com:443`.
  6. Proxy replies to client: `HTTP/1.1 200 Connection Established`.
  7. Client and External server communicate securely via TLS over the tunnel. Proxy acts as a blind TCP relay.

## 2. LAN Auto-Discovery (Client -> Proxy)
PrintPilot clients can automatically discover the proxy on the local network without manual IP configuration, on both IPv4 and IPv6 LANs.

- **Protocol**: UDP — IPv4 broadcast (`255.255.255.255`) and IPv6 link-local multicast (`ff12::5050:922d`, plus direct unicast when a cross-subnet IPv4 or IPv6 address is configured).
- **Port**: `37421`.
- **Flow**:
  1. Client sends a JSON payload requesting discovery (`{"service": "PrintPilotProxy", "protocolVersion": 1, "request": "discover"}`) over IPv4 broadcast and IPv6 link-local multicast (`ff12::5050:922d`).
  2. `PrintPilotProxy.Service` listens on UDP `37421` on both `0.0.0.0` (IPv4) and `[::]` (IPv6, joined to `ff12::5050:922d` across operational IPv6 interfaces).
  3. The Service validates the payload and applies per-IP rate limiting.
  4. The Service responds directly to the client's UDP endpoint with its active TCP proxy listener port and the matching IPv4 or IPv6 address for the client's interface/subnet (never leaking a server-local IPv6 `%scopeId`).

## 3. Inter-Process Communication (App/CLI <-> Service)
Because the background service runs under a different security context (`LocalSystem` on Windows, the `printpilotproxy` account on Linux/macOS) than the Management App or the command-line tool, they communicate via Inter-Process Communication (IPC).

- **Transport**: Windows: the named pipe `\\.\pipe\PrintPilotProxy` (`NamedPipeIpcServer` / `NamedPipeIpcClient`). Linux: the Unix domain socket `/run/printpilotproxy/management.sock`; macOS: `/Library/Application Support/PrintPilotProxy/run/management.sock` (`UnixSocketIpcServer` / `UnixSocketIpcClient`; `PRINTPILOTPROXY_SOCKET` overrides the path). `LocalIpcClient.CreateForCurrentPlatform()` picks the transport.
- **Framing**: one JSON `IpcMessage` per line (UTF-8, newline-terminated), at most 1,048,576 characters, a connection closed after 60 s without a message, at most 32 concurrent connections. Both transports run the same loop (`IpcConnectionHandler`), and the server always replaces the `clientIdentity` a client sends with the identity the transport reports (pipe impersonation on Windows, SO_PEERCRED / LOCAL_PEERCRED on Unix).
- **Payload Format**: JSON serialized `IpcMessage` objects.
- **Message Types**:
  - `GetStatus` / `StatusResponse`: Retrieves metrics (connections, uptime) and, since the supervision work, the additive fields `desiredRunning`, `startRetryPending`, `failedStartAttempts`, `nextStartAttempt`, `lastStartError` and `configurationError` (all nullable; clients that do not know them ignore them). `totalBytesTransferred` counts plain-HTTP response bodies only, not tunnel traffic.
  - `GetConfiguration` / `ConfigurationResponse`: Reads the current `ProxyConfiguration`. While config.json cannot be read, the closed defaults of a fresh install are returned so a client can edit and apply a replacement; `GetStatus` and `GetSecurityAudit` report the problem.
  - `UpdateConfiguration`: Sends a new `ProxyConfiguration` to the service, which validates it, saves it to `config.json`, and dynamically restarts the proxy engine if necessary. The whole configuration is sent; settings a client does not edit must be sent back unchanged. A payload without `clientAccess.mode` is refused.
  - `GetRecentRequests` entries carry an additive `outcome` (`0` forwarded, `1` denied by the proxy, `2` tunnel failed).
  - `StartProxy` / `StopProxy` / `RestartProxy`: Engine lifecycle commands.
  - `GetRecentRequests`: Retrieves a buffer of the last 1000 HTTP connections for the UI log viewer.
  - `GetSecurityAudit`: Invokes the core security auditor.
  - `GetBackups` / `BackupsResponse` (read-only): the configuration backups as `name`, `createdAt`, `sizeBytes`.
  - `BackupConfiguration`: copies config.json into the backup folder; the answer names the file.
  - `RestoreConfiguration`: payload is a backup file name from `GetBackups` (no folder, ends in `.json`); it is applied through the `UpdateConfiguration` path (validation, pre-change backup, restart if needed, rollback on failure).
  - `UpdateUpstreamProxy`: payload `{mode, host, port, username, password, keepPassword}`. The service encrypts `password` with its own data protector and applies the configuration as `UpdateConfiguration` does, so no client needs the protection key (on Linux/macOS only the service account can read it).
  - `UpdateConfigurationWithUpstreamPassword`: payload `{configuration, upstreamPassword}`. Avalonia uses this mutation on Linux and macOS when replacing a password while saving network settings. The service protects the password before applying the complete configuration in one operation. This command requires the same permissions and explicit `clientAccess.mode` as `UpdateConfiguration`.
  - `StatusResponse` also carries `discoveryRunning`, `discoveryPort` and `platform`; `FirewallStatusResponse` carries `managed: false` where the service does not manage the firewall (Linux, macOS). All of these are additive: older clients ignore them, and an older service answers the new requests with "Unknown management request."

## 4. PrintPilot Client Integration

To route PrintPilot traffic through PrintPilotProxy, configure the proxy settings within your PrintPilot client:

1. **Auto-Discovery**: PrintPilot clients can automatically discover PrintPilotProxy on the local network using UDP on port `37421` (IPv4 broadcast and IPv6 link-local multicast `ff12::5050:922d`).
2. **Manual Proxy Host**: Set this to the IPv4 or IPv6 address (or hostname for manual proxy mode) of the server running PrintPilotProxy (e.g., `192.168.10.10` or `fd00::10`).
3. **Proxy Port**: Set this to the port PrintPilotProxy is listening on (default is `3128`).
4. **Protocols & Tunneling**: PrintPilotProxy supports HTTP and HTTPS/TLS tunneling using the HTTP `CONNECT` method, enabling secure, end-to-end encrypted proxying between PrintPilot clients and the destination SMTP Server / Mail Relay.
5. **Authentication**: If `RequireAuthentication` is enabled on the proxy, the PrintPilot client must be configured to automatically append a valid zero-touch `Proxy-Authorization: PrintPilot-HMAC ...` header to the `CONNECT` request. This is built into compatible versions of PrintPilot.

### Integration Network Requirements
- **Client to Proxy (LAN)**: The PrintPilot client PC must be able to reach the Proxy Server on the configured proxy port (TCP `3128`) and discovery port (UDP `37421`).
- **Proxy to SMTP / External**: The Proxy Server must have outbound network access to reach the target SMTP Server (e.g., ports 25, 465, 587 or custom).
- **Allowed Clients**: The IP address of the PrintPilot client must be explicitly allowed in PrintPilotProxy's ACL (or set to Allow All mode).
