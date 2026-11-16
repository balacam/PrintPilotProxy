# Current Proxy context for assistants

## What runs

The service (Windows Service, systemd unit or launchd daemon) owns the engine and OS actions. The WPF App (Windows) and the CLI (all platforms) call it through the local management channel: the named pipe on Windows, the Unix socket `/run/printpilotproxy/management.sock` (macOS: `/Library/Application Support/PrintPilotProxy/run/management.sock`) elsewhere. TCP 3128 accepts CONNECT tunnels and plain HTTP requests; UDP 37421 advertises the Proxy. TLS interception is disabled. HTTPS confidentiality is supplied by the client-to-destination TLS session; forwarding plain HTTP/SMTP does not add encryption.

Proxy is optional for PrintPilot/Server outbound Internet access. It does not own account login, licences, pairing or mailbox consent. Current OldOS clients contact Server directly (`Proxy = null`) and do not configure this proxy themselves. Server and Proxy share discovery port 37421 but use distinct service messages; do not merge their protocols.

## Defaults are context dependent

- `JsonConfigurationManager.LoadAsync` creates an empty `AllowList` when the configuration file is absent. This is closed by default.
- `ClientAccessSettings` in the model defaults to `AllowAll`, and missing JSON sections are normalized from model defaults, except client access: a file (or restored backup, or import) without `clientAccess` or `clientAccess.mode` is loaded as `AllowList` with a warning (PX-03), and an IPC `UpdateConfiguration` without `clientAccess.mode` is refused. A file that states `AllowAll` keeps it. Code that builds a `ProxyConfiguration` in memory still gets `AllowAll` unless it sets the mode.
- An unreadable config.json throws `ConfigurationUnreadableException` from `LoadAsync`. The service then stays up with the proxy stopped and reports it in the status (`ConfigurationError`) and audit; it never starts on guessed settings.
- HMAC is optional and uses a secret derived from distributed code. It supplies replay checks, not a unique enrolled client identity. Do not claim only the genuine executable can generate headers.
- `Ipc:RequireAdministrator` defaults to false: the active console user (Windows) or a member of the `printpilotproxy` group (Linux/macOS, identified by SO_PEERCRED / LOCAL_PEERCRED) can mutate proxy/firewall configuration through the privileged service. Set it true for an administrator-only (root-only) management policy. This is a documented policy choice, not a missing pipe ACL.
- Off Windows the upstream password is protected by `FileKeyDataProtector` (AES-GCM key file 0600 in the state folder), not a system secret store; it protects config.json copies, not against root. The firewall is not managed there (`UnmanagedFirewallManager`).
- Management messages (pipe and Unix socket alike, `IpcConnectionHandler`) are capped at 1,048,576 characters, with 32 concurrent connections; this is a character limit, not an exact 1 MiB wire-byte limit. Mutation correlation IDs support idempotency.
- `Listener.MaxConnections` only emits a warning. It is not a hard resource ceiling. Destination restrictions cover ports and an optional, default-off host allow list (`Security.DestinationHostRestrictionsEnabled`, `Security.AllowedDestinationHosts`) that matches the requested host string and is not DNS-pinned (PX-05 is narrowed, not closed). It has no WPF UI yet.
- `ProxyStatus.TotalBytesTransferred` excludes CONNECT tunnel traffic (the engine library reports only one direction); do not present it as total traffic.
- Per-connection `[DIAG]` lines are Debug; at Information each request is one line (`Proxy request`, `Proxy request denied`, `Proxy request failed`).

## UI and verification

`NetworkSettingsPage` is the live network configuration page; `ProxySettingsPage` is a compatibility stub. Do not implement new controls in the stub. Preserve read-only secret placeholders in exported/IPC configuration. Local tests do not verify a real firewall policy, external SMTP session, enterprise upstream proxy, installation, a real DHCP/adapter address change or sustained connection load (the soak test is opt-in, see `docs/TESTING.md`).

## Supervision

`ProxySupervisor` (Infrastructure/Hosting) owns the desired state: `AutoStartProxy` at service start, `StartProxy`/`RestartProxy` set "running", `StopProxy` sets "stopped" and is never undone. While "running" it retries failed engine/discovery starts with capped exponential backoff (`RestartDelaySeconds` doubling to 300 s) when `AutoRestartOnFailure` is true, reloading config.json each time, and asks the engine to rebind its listeners (`IProxyEngine.RefreshListenersAsync`) after address changes in `Auto`/`SpecificAdapter` mode. Every pass holds the worker's `_mutationGate`.
