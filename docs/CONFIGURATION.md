# Configuration Reference

PrintPilotProxy stores its configuration in a JSON file.
- **Location**: `C:\ProgramData\PrintPilotProxy\config.json`
- **Application**: Changes can be made via the WPF UI, CLI, or by editing the JSON directly. The Service validates the configuration upon loading.

The schema matches the `ProxyConfiguration` class.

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
| `Mode` | string | `"AllowList"` on a new installation, `"AllowAll"` if the field is missing from an existing file | Allowed values: `"AllowAll"`, `"AllowList"`. A fresh install creates its configuration with `AllowList` and an empty list, so no client is accepted until one is added. Existing configuration files keep whatever mode they already contain. |
| `AllowedClients` | array | `[]` | List of explicit client objects. Each object contains `Name` (string), `IpOrCidr` (string), `Description` (string) and `Enabled` (bool, default `true`); `Id`, `CreatedAt` and `ModifiedAt` are maintained automatically. |

## Security Settings (`Security`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `DestinationPortRestrictionsEnabled`| bool | `true` | If true, only connections to `AllowedDestinationPorts` are permitted. |
| `AllowedDestinationPorts` | array of int | `[80, 443, 587, 465]` | The outbound ports the proxy is allowed to connect to (web and SMTP submission). |
| `RequireAuthentication` | bool | `false` | If true, requires valid HMAC authentication headers from the client. |

## Logging Settings (`Logging`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `RequestLoggingEnabled` | bool | `true` | Whether to log individual proxy requests. |
| `RetentionDays` | int | `30` | How long to keep log files before deleting. |
| `MaxSizeMb` | int | `100` | Maximum size of total logs in MB. |
| `MinimumLevel` | string | `"Information"` | Minimum log severity (e.g., `"Debug"`, `"Information"`, `"Warning"`). |

## Service Settings (`Service`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `AutoStartProxy` | bool | `true` | Start the proxy engine automatically when the Windows Service starts. |
| `AutoRestartOnFailure`| bool | `true` | While the proxy should run (service start with `AutoStartProxy`, or `StartProxy`/`RestartProxy`), retry a failed engine or discovery start, and restart an engine found `Stopped` or `Faulted`, without an attempt limit. A `StopProxy` command is never undone. When `false`, a failed start is tried once and then left stopped. |
| `RestartDelaySeconds` | int | `5` | First retry delay (1-300). Each further failure doubles it, capped at 300 seconds (5, 10, 20, 40, 80, 160, 300, 300 ...). config.json is reloaded before every attempt, and a configuration change or a network address change triggers an immediate retry. |

## Firewall Settings (`Firewall`)

| Property | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `RuleEnabled` | bool | `true` | Automatically manage a Windows Firewall inbound rule for the proxy port. |
| `InterfaceScope` | string | `"Any"` | Firewall rule scope: `"Any"`, `"LAN"`, `"Wireless"`, `"RAS"`. |
