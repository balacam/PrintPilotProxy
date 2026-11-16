# Configuration Reference

PrintPilotProxy stores its configuration in a JSON file.
- **Location**: `C:\ProgramData\PrintPilotProxy\config.json` (Windows), `/etc/printpilotproxy/config.json` (Linux), `/Library/Application Support/PrintPilotProxy/config.json` (macOS). See [LINUX.md](LINUX.md#what-is-where) for the other folders.
- **Application**: Changes can be made via the WPF UI (Windows), the `printpilotproxy` command ([CLI.md](CLI.md)), or by editing the JSON directly. The Service validates the configuration upon loading.

The schema matches the `ProxyConfiguration` class. The tables below use the class names; in the file every property
name is camelCase (`clientAccess.mode`, `security.allowedDestinationHosts`) and names are matched exactly, so a
PascalCase key written by hand is ignored and the setting keeps its default. Enum values may be written as names or
numbers.

## Root Object (`ProxyConfiguration`)

| Property | Type | Description |
| :--- | :--- | :--- |
| `SchemaVersion` | int | Schema version for forward compatibility (Current: 2). |
| `Listener` | object | Listener behavior. See [Listener Settings](#listener-settings). |
| `UpstreamProxy` | object | Corporate upstream proxy. See [Upstream Proxy Settings](#upstream-proxy-settings). |
| `ClientAccess` | object | Network access control. See [Client Access Settings](#client-access-settings). |
| `Security` | object | Port restriction and auth. See [Security Settings](#security-settings). |
| `Logging` | object | Log retention and levels. See [Logging Settings](#logging-settings). |
| `Service` | object | Windows Service behavior. See [Service Settings](#service-settings). |
| `Firewall` | object | Windows Firewall integration. See [Firewall Settings](#firewall-settings). |
| `Language` | object | UI localization preferences. |
| `LastModified` | string (ISO 8601) | Timestamp of the last configuration change. |

## Listener Settings (`Listener`)

Defines how the proxy binds to network interfaces.

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Mode` | string | `"Auto"` | Allowed values: `"Auto"`, `"SpecificAddress"`, `"AllInterfaces"`, `"SpecificAdapter"`. |
| `ListenAddress` | string | `"0.0.0.0"` | IP to bind to. Only used if `Mode` is `SpecificAddress`. |
| `AdapterName` | string | `null` | Network adapter name. Only used if `Mode` is `SpecificAdapter`; the proxy listens on every usable address of that adapter (IPv4 and IPv6). |
| `Port` | int | `3128` | The TCP port for the HTTP CONNECT proxy. |
| `MaxConnections` | int | `1000` | Advisory warning threshold, not an admission limit. The engine logs excess connections; it does not refuse them on this count. `ConnectionTimeoutSeconds` is enforced separately. |
| `ConnectionTimeoutSeconds` | int | `120` | Timeout for idle connections. |

## Upstream Proxy Settings (`UpstreamProxy`)

Configures how PrintPilotProxy routes traffic to the internet. Useful when PrintPilotProxy itself is behind a corporate network proxy.

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Mode` | string | `"Direct"` | Allowed values: `"Direct"`, `"Manual"`. If `"Direct"`, traffic is sent straight to the internet. |
| `Host` | string | `""` | The hostname or IP address of the upstream proxy. Required if Mode is Manual. |
| `Port` | int | `8080` | The port of the upstream proxy. |
| `Username` | string | `null` | Username for basic authentication, if required by the upstream proxy. |
| `ProtectedPassword` | string | `null` | DPAPI-encrypted password. Never edit this manually; configure via the UI. |

## Client Access Settings (`ClientAccess`)

Controls which IP addresses can connect to the proxy. **Deny-by-default is recommended.**

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Mode` | string or number | `"AllowList"` on a new installation, and whenever an existing file does not state it | Allowed values: `"AllowAll"` (`0`), `"AllowList"` (`1`). A fresh install creates its configuration with `AllowList` and an empty list, so no client is accepted until one is added. A file that states a mode keeps it, `AllowAll` included. A file whose `clientAccess` section is missing (or `null`), or has no `mode`, is loaded as `AllowList` with whatever `allowedClients` it lists, and the service logs a warning naming the file and the reason (PX-03). The file itself is not rewritten; the next configuration saved from the Management App writes the mode explicitly. A configuration sent over the management channel without `clientAccess.mode` is refused. Up to 1.0.2 such a file was loaded as `AllowAll`. |
| `AllowedClients` | array | `[]` | List of explicit client objects. Each object contains `Name` (string), `IpOrCidr` (string), `Description` (string) and `Enabled` (bool, default `true`); `Id`, `CreatedAt` and `ModifiedAt` are maintained automatically. |

## Security Settings (`Security`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `DestinationPortRestrictionsEnabled`| bool | `true` | If true, only connections to `AllowedDestinationPorts` are permitted. |
| `AllowedDestinationPorts` | array of int | `[80, 443, 587, 465]` | The outbound ports the proxy is allowed to connect to (web and SMTP submission). |
| `RequireAuthentication` | bool | `false` | If true, requires valid HMAC authentication headers from the client. |
| `DestinationHostRestrictionsEnabled` | bool | `false` | If true, a CONNECT or plain HTTP request is forwarded only when the host the client asked for matches `AllowedDestinationHosts`; any other host gets `403 Forbidden`. Checked after the port restriction. Takes effect when the configuration is applied, without a proxy restart. Off by default, so existing configurations behave as before. See [SECURITY.md](SECURITY.md#2a-destination-host-allow-list-optional). |
| `AllowedDestinationHosts` | array of string | `[]` | Entries: an exact host name (`smtp.office365.com`, case-insensitive, trailing dot ignored), a wildcard `*.example.com` (any subdomain, not `example.com` itself), a single IP address (`203.0.113.10`, `[2001:db8::25]`) or a CIDR range (`198.51.100.0/24`). Names match names and IP/CIDR entries match literal-IP requests; nothing is resolved. Every entry is validated, also while the restriction is off; an enabled restriction with an empty list is rejected. There is no UI for these two settings yet: edit config.json and restart the proxy, or send them over the management channel. The Management App keeps them unchanged when it saves other settings. |

A missing `Security` section loads with port restrictions on and the default ports above, host restrictions off.

## Logging Settings (`Logging`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `RequestLoggingEnabled` | bool | `true` | Whether to write one `Proxy request: ...` line (Information) per forwarded request. Refused requests (`Proxy request denied: ...`) and tunnels that could not be established (`Proxy request failed: ...`) are always written, one Warning line each, whatever this setting says. |
| `RetentionDays` | int | `30` | How long to keep log files before deleting. Read at service start. |
| `MaxSizeMb` | int | `100` | Maximum size of total logs in MB. Read at service start. |
| `MinimumLevel` | string | `"Information"` | Minimum log severity: `"Verbose"`, `"Debug"`, `"Information"`, `"Warning"`, `"Error"`, `"Fatal"` (case-insensitive; anything else means Information). Applied at once when a configuration is applied over the management channel (and whenever the service loads the file to start the proxy), without a service restart. `"Debug"` adds the step-by-step trace of every connection (`[DIAG] ClientConnectionAccepted`, `CONNECT_RECEIVED`, `AccessCheck`, `DestinationAclCheck`, `OutboundConnectionStarted`, `TunnelEstablished`/`TunnelFailed`); use it to troubleshoot and switch back afterwards. |

## Service Settings (`Service`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `AutoStartProxy` | bool | `true` | Start the proxy engine automatically when the Windows Service starts. |
| `AutoRestartOnFailure`| bool | `true` | While the proxy should run (service start with `AutoStartProxy`, or `StartProxy`/`RestartProxy`), retry a failed engine or discovery start, and restart an engine found `Stopped` or `Faulted`, without an attempt limit. A `StopProxy` command is never undone. When `false`, a failed start is tried once and then left stopped. |
| `RestartDelaySeconds` | int | `5` | First retry delay (1-300). Each further failure doubles it, capped at 300 seconds (5, 10, 20, 40, 80, 160, 300, 300 ...). config.json is reloaded before every attempt, and a configuration change or a network address change triggers an immediate retry. |

## Firewall Settings (`Firewall`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `RuleEnabled` | bool | `true` | Automatically manage two Windows Firewall inbound rules for the service executable: `PrintPilotProxy` (TCP, `Listener.Port`) and `PrintPilotProxy Discovery (UDP-In)` (UDP 37421). In `AllowList` mode both are limited to the enabled allowed clients' addresses; every firewall profile is covered (Domain, Private and Public). The rules are rewritten whenever the configuration is applied or the proxy starts, so they follow a port change. `false` removes both. |
| `InterfaceScope` | string | `"Any"` | Firewall rule scope: `"Any"`, `"LAN"`, `"Wireless"`, `"RAS"`. |

## When the file cannot be read

If `config.json` exists but is not valid JSON (or not a JSON object, or holds values of the wrong type), the service
does not guess settings: it keeps running with the management channel open, the proxy stays stopped, and the status
(`ConfigurationError`) and the security audit (SEC007, Critical) report the parser message. The Management App is
shown the closed defaults of a fresh install. Applying a configuration from the app (any page that saves) copies the
unreadable file byte for byte into `backups\config_backup_<timestamp>.json`, replaces `config.json`, and then the
proxy starts if the applied configuration has `Service.AutoStartProxy` set. Alternatively repair the file by hand and
use Start in the app.
