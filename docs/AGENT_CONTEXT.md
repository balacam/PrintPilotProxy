# Current Proxy context for assistants

## What runs

The service (Windows Service, systemd unit or launchd daemon) owns the engine. The WPF app (Windows), Avalonia app (Windows, Linux and macOS) and CLI call the local management channel. Windows uses a named pipe. Linux uses `/run/printpilotproxy/management.sock` and macOS uses `/Library/Application Support/PrintPilotProxy/run/management.sock`. TCP 3128 accepts CONNECT tunnels and plain HTTP requests. UDP 37421 advertises the Proxy. The client’s TLS traffic passes through the tunnel encrypted end to end.

Proxy is optional for PrintPilot/Server outbound Internet access. It does not own account login, licences, pairing or mailbox consent. Current OldOS clients contact Server directly (`Proxy = null`) and do not configure this proxy themselves. Server and Proxy share discovery port 37421 but use distinct service messages; do not merge their protocols.

## Defaults are context dependent

- `JsonConfigurationManager.LoadAsync` creates a new configuration with `ClientAccess.Mode = AllowAll` and `Security.DestinationPortRestrictionsEnabled = false` when the configuration file is absent.
- `ClientAccessSettings` defaults to `AllowAll` and `SecuritySettings.DestinationPortRestrictionsEnabled` defaults to `false`; the engine’s initial ACL before configuration load stays `AllowList`. A file, restored backup or import without a client access mode still fails closed to `AllowList` with a warning (PX-03). A file that explicitly states `AllowList` or `AllowAll` keeps it. IPC configuration updates require an explicit `clientAccess.mode`.
- An unreadable config.json throws `ConfigurationUnreadableException` from `LoadAsync`. The service then stays up with the proxy stopped and reports it in the status (`ConfigurationError`) and audit; it never starts on guessed settings.
- HMAC is optional and uses a secret derived from distributed code. It supplies replay checks, not a unique enrolled client identity. Do not claim only the genuine executable can generate headers.
- `Ipc:RequireAdministrator` defaults to false: the active console user (Windows) or a member of the `printpilotproxy` group (Linux/macOS, identified by SO_PEERCRED / LOCAL_PEERCRED) can mutate proxy/firewall configuration through the privileged service. Set it true for an administrator-only (root-only) management policy. This is a documented policy choice, not a missing pipe ACL.
- Off Windows the upstream password is protected by `FileKeyDataProtector` (AES-GCM key file 0600 in the state folder), not a system secret store; it protects config.json copies, not against root. The firewall is not managed there (`UnmanagedFirewallManager`).
- Management messages (pipe and Unix socket alike, `IpcConnectionHandler`) are capped at 1,048,576 characters, with 32 concurrent connections; this is a character limit, not an exact 1 MiB wire-byte limit. Mutation correlation IDs support idempotency.
- `Listener.MaxConnections` emits an advisory warning. Destination restrictions cover ports and an optional, default-off host allow list (`Security.DestinationHostRestrictionsEnabled`, `Security.AllowedDestinationHosts`) that matches the requested host string. Edit the host list from Avalonia’s Security page or with the CLI. See the DNS limitation in [SECURITY.md](SECURITY.md).
- `ProxyStatus.TotalBytesTransferred` excludes CONNECT tunnel traffic (the engine library reports only one direction); do not present it as total traffic.
- Per-connection `[DIAG]` lines are Debug; at Information each request is one line (`Proxy request`, `Proxy request denied`, `Proxy request failed`).

## UI and verification

`NetworkSettingsPage` is the live network configuration page; `ProxySettingsPage` is a compatibility stub. Do not implement new controls in the stub. Preserve read-only secret placeholders in exported/IPC configuration. Local tests do not verify a real firewall policy, external SMTP session, enterprise upstream proxy, installation, a real DHCP/adapter address change or sustained connection load (the soak test is opt-in, see `docs/TESTING.md`).

## Supervision

`ProxySupervisor` (Infrastructure/Hosting) owns the desired state: `AutoStartProxy` at service start, `StartProxy`/`RestartProxy` set "running", `StopProxy` sets "stopped" and is never undone. While "running" it retries failed engine/discovery starts with capped exponential backoff (`RestartDelaySeconds` doubling to 300 s) when `AutoRestartOnFailure` is true, reloading config.json each time, and asks the engine to rebind its listeners (`IProxyEngine.RefreshListenersAsync`) after address changes in `Auto`/`SpecificAdapter` mode. Every pass holds the worker's `_mutationGate`.
