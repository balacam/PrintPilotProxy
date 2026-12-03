# Troubleshooting Guide

This guide helps diagnose and resolve common issues encountered when running or connecting to PrintPilotProxy.

## Reading the log

At the default level (`Logging.MinimumLevel` = `Information`) `service.log` holds lifecycle events (start, stop,
listener changes, configuration applied) and one line per request:

- `Proxy request: <client> <method> <destination> - <status>` for a forwarded request (only while
  `Logging.RequestLoggingEnabled` is true),
- `Proxy request denied: ... - 403: Access denied by ACL` (or `Destination port N is not allowed`,
  `Destination host H is not allowed`, `407: Proxy authentication required: <reason>`), always, as a warning,
- `Proxy request failed: ... - <status>: Tunnel failed with status: <status>`, always, as a warning.

The step-by-step trace of a single connection (`[DIAG] ClientConnectionAccepted`, `CONNECT_RECEIVED`, `AccessCheck`,
`DestinationAclCheck`, `OutboundConnectionStarted`, `TunnelEstablished` / `TunnelFailed` with the exception type and
message) is written only at **Debug**. To troubleshoot a client, set `Logging.MinimumLevel` to `Debug` and apply the
configuration (the service logs `Minimum log level changed from Information to Debug.`; no restart needed),
reproduce the problem, then set it back to `Information`. Debug is verbose: several lines per connection.

## Service Fails to Start

**Symptom**: The PrintPilotProxy background service crashes on startup or refuses to start.

- **Possible Cause**: Port collision.
  - **Diagnosis**: Check the service logs located at `C:\ProgramData\PrintPilotProxy\logs\service.log`. Look for `System.Net.Sockets.SocketException: Only one usage of each socket address is permitted`.
  - **Resolution**: Open `config.json` and change `Listener.Port` to an available port, or stop the conflicting application.

- **Possible Cause**: Invalid configuration file.
  - **Diagnosis**: An unreadable `config.json` no longer stops the service: the service runs, the proxy stays stopped, `service.log` has a critical `The configuration could not be loaded at service start` entry and `Failed to load configuration. The configuration file ... cannot be read: <parser message>`, the status response carries `ConfigurationError` (shown by `PrintPilotProxy.Cli status` / `printpilotproxy status`) and the Security page shows SEC007 as Critical. A file that parses but fails validation shows `ConfigurationValidator` messages instead.
  - **Resolution**: In the Management App, check the settings (they show the closed defaults of a fresh install) and apply them; the unreadable file is kept in `backups\` and the proxy starts. Or repair `C:\ProgramData\PrintPilotProxy\config.json` by hand and press Start.

- **Possible Cause**: The warning `The configuration file ... has no clientAccess section` (or `... without a mode`).
  - **Diagnosis**: The file does not state `clientAccess.mode`, so it is loaded as `AllowList` and clients not in the list get 403 (up to 1.0.2 such a file meant AllowAll).
  - **Resolution**: Choose the mode on the Allowed Clients page and save, or add `"mode": "AllowList"` (or `"AllowAll"`) to the `clientAccess` section. Note that property names in the file are camelCase and case-sensitive.

- **Possible Cause**: Insufficient permissions.
  - **Diagnosis**: The service cannot read/write to `C:\ProgramData\PrintPilotProxy`.
  - **Resolution**: Ensure the `LocalSystem` account (or whichever account the service runs under) has Full Control over the `C:\ProgramData\PrintPilotProxy` directory.

## Service Runs but the Proxy Is Not Listening

**Symptom**: The service is running and the Management App connects, but the dashboard shows the proxy `Faulted` or `Stopped` and clients cannot connect.

- **Possible Cause**: No usable network address yet (DHCP or Wi-Fi came up after the service), or the selected adapter/address is missing.
  - **Diagnosis**: `service.log` shows `Proxy engine start failed. Retrying in ... s` followed by `Proxy engine start attempt N failed: ...` warnings, e.g. "Automatic listener mode could not find a usable local network address." `PrintPilotProxy.Cli status` (Linux/macOS: `printpilotproxy status`) shows "Start retry pending: yes" with the attempt count, the next attempt and the last error (`--json`: `startRetryPending`, `failedStartAttempts`, `nextStartAttempt`, `lastStartError`).
  - **Resolution**: Usually none: with `Service.AutoRestartOnFailure` true the service keeps retrying (delays double up to 5 minutes) and retries at once when an address appears. If the configuration is wrong, fix it in the Management App; the next attempt uses the new settings immediately.
- **Possible Cause**: `Service.AutoRestartOnFailure` is false, or the proxy was stopped with the Stop command.
  - **Resolution**: Start the proxy from the Management App (or `PrintPilotProxy.Cli` / IPC `StartProxy`). A deliberate stop is never undone automatically.

**Symptom**: After a DHCP renewal or adapter replug, clients find the proxy by discovery but cannot connect.

- **Diagnosis**: In `Auto` or `SpecificAdapter` mode the service logs `[DIAG] ListenersRefreshed ... Removed=[old] Added=[new]` a few seconds after the change. If the line is missing, check for `ListenerBindFailed` (the new address could not be bound, e.g. the port is taken) — it is retried on the next change and at least every 30 seconds.
- **Resolution**: `SpecificAddress` mode binds one fixed address and is deliberately not rebound; use `Auto` or `SpecificAdapter` on machines whose address changes.

## Client Connection Timeout

**Symptom**: PrintPilot clients experience timeouts when attempting to connect to the external SMTP server via the proxy.

- **Possible Cause**: Windows Firewall is blocking the proxy port.
  - **Diagnosis**: Ensure `Firewall.RuleEnabled` is `true` in the configuration. Check Windows Defender Firewall inbound rules for "PrintPilotProxy" (TCP, the listener port) and "PrintPilotProxy Discovery (UDP-In)" (UDP 37421). In `AllowList` mode both admit only the enabled allowed clients' addresses.
  - **Resolution**: Toggle the Firewall switch in the Management App, or manually create an inbound TCP rule for port `3128`.

- **Possible Cause**: Client IP is not in the ACL.
  - **Diagnosis**: Open the Management App and check the "Recent Requests" log, or `service.log`: `Proxy request denied: <client> ... - 403: Access denied by ACL`.
  - **Resolution**: Add the client's IP address to the `AllowedClients` list in the configuration.

- **Possible Cause**: The destination is not on the host allow list (`Security.DestinationHostRestrictionsEnabled`).
  - **Diagnosis**: `Proxy request denied: ... - 403: Destination host <host> is not allowed`. The check compares the host name or literal IP the client asked for; an IP entry does not cover a name and vice versa.
  - **Resolution**: Add the exact name (or a `*.domain` wildcard, or the IP/CIDR the client uses) to `Security.AllowedDestinationHosts`.

- **Possible Cause**: Proxy Server lacks outbound internet access.
  - **Diagnosis**: The client connects to the proxy successfully, but the proxy cannot reach the destination. The Management App logs will show proxy errors.
  - **Resolution**: Check the perimeter firewall rules for the Proxy Server to ensure it can reach the destination SMTP ports (e.g., TCP 25, 465, 587).

## Proxy Authentication Failure

**Symptom**: Client receives `HTTP 407 Proxy Authentication Required`.

- **Possible Cause**: Clock skew between Client and Proxy.
  - **Diagnosis**: The HMAC authentication scheme relies on timestamps. If the client PC and Proxy Server clocks differ by more than 5 minutes, authentication will fail. The log line is `Proxy request denied: ... - 407: Proxy authentication required: Authorization timestamp expired or clock skew too large.`
  - **Resolution**: Sync the clocks on both the PrintPilot Client PC and the PrintPilotProxy Server using an NTP server.

- **Possible Cause**: Invalid Client Version.
  - **Diagnosis**: An older PrintPilot client might be using an incompatible HMAC protocol version.
  - **Resolution**: Upgrade the PrintPilot client to match the proxy's expected protocol version (Version 1).

## Management App Cannot Connect to Service

**Symptom**: Opening the WPF Management App shows a "Disconnected" state or fails to load settings.

- **Possible Cause**: The background service is not running.
  - **Diagnosis**: Open `services.msc` and check the status of "PrintPilotProxy".
  - **Resolution**: Start the service.

- **Linux/macOS, `printpilotproxy` says "Permission denied" (exit code 4)**: the account is not root and not in the `printpilotproxy` group. Use `sudo`, or `sudo usermod -aG printpilotproxy $USER` and log in again. "not reachable" (exit code 3): the service is not running; `systemctl status printpilotproxy`, `journalctl -u printpilotproxy`.
- **Possible Cause**: IPC Named Pipe failure.
  - **Diagnosis**: The app logs (if any) show `TimeoutException` when trying to connect to the named pipe.
  - **Resolution**: Restart the "PrintPilotProxy" Windows Service. Ensure no other instances of the App are hanging in the background.
