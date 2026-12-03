# Administration Guide

This guide details the network topology, routing, firewall requirements, and operational administration for deploying PrintPilotProxy.

## Example Network Topology

*Please note: The following IP addresses are for example purposes only.*

*   **PrintPilot PC**: `192.168.10.50` (The client requiring internet access)
*   **Proxy Server**: `192.168.10.10` (The server running PrintPilotProxy)
*   **Proxy Port**: `3128` (The TCP port PrintPilotProxy listens on)
*   **Allowed Client**: `192.168.10.50` (Configured in PrintPilotProxy's ACL)

## Routing and Firewall

In a restricted network, you must ensure traffic can flow between the necessary components while maintaining security.

1.  **PrintPilot PC to Proxy Server**:
    *   **Routing**: The PrintPilot PC (`192.168.10.50`) must have a valid route to the Proxy Server (`192.168.10.10`).
    *   **Firewall (Internal)**: Any internal firewalls must allow inbound TCP traffic from `192.168.10.50` to `192.168.10.10` on port `3128`.
2.  **Proxy Server to Internet**:
    *   **Routing**: The Proxy Server (`192.168.10.10`) requires a route to the public internet (usually via a default gateway).
    *   **Firewall (Edge)**: The perimeter firewall must allow outbound TCP traffic from `192.168.10.10` to the internet on required destination ports (typically `80` and `443`).
3.  **PrintPilot PC to Internet**:
    *   **Firewall (Edge)**: For maximum security, the perimeter firewall should **deny** direct outbound internet access from the PrintPilot PC (`192.168.10.50`). All traffic should be forced through the Proxy Server.

## Access Control Lists (ACL)

PrintPilotProxy uses an internal ACL to authorize clients.
*   By default, all incoming connections are denied.
*   You must explicitly add the PrintPilot PC's IP (`192.168.10.50` in our example) to the Allowed Clients list.

## DNS Resolution

*   **PrintPilot PC**: The client PC does *not* necessarily need public DNS resolution if it's configured to use the proxy. It only needs to resolve the IP of the Proxy Server (if a hostname is used instead of an IP).
*   **Proxy Server**: The Proxy Server *must* have functioning DNS resolution to look up the IP addresses of target SMTP / destination servers (e.g., via internal DNS servers that forward to public resolvers).

## HTTPS CONNECT and Destination Ports

PrintPilotProxy handles secure traffic using the HTTP `CONNECT` method.

*   **HTTPS CONNECT**: When the PrintPilot PC needs to establish a secure connection, it sends a `CONNECT` request to the Proxy Server. The proxy then establishes a blind TCP tunnel to the destination. The traffic remains end-to-end encrypted; PrintPilotProxy does not intercept or decrypt the TLS payload.
*   **Destination Ports**: To prevent abuse (e.g., tunneling unauthorized protocols through the proxy), PrintPilotProxy can restrict the destination ports it will connect to. Configure the allowed destination ports to match the requirements of your destination SMTP Server / Mail Relay.

## Network Auto-Discovery (V2)
PrintPilotProxy uses an Auto-discovery mechanism to find local private IPv4 addresses (RFC1918 blocks: 10.x.x.x, 172.16.x.x, 192.168.x.x) and binds exclusively to those. It migrates v1 127.0.0.1 setups to SpecificAddress to preserve legacy security.

## Windows Operations

### Windows Service
PrintPilotProxy runs natively as a Windows Service (`Microsoft.Extensions.Hosting.WindowsServices`). It handles auto-restarts and headless execution. You can manage it using the standard `services.msc` tool, the WPF Management App, or `PrintPilotProxy.Cli.exe` ([CLI.md](CLI.md); run `PrintPilotProxy.Cli help`).

### Linux and macOS
The same service runs as the systemd unit `printpilotproxy.service` or the launchd daemon `com.printpilotproxy.service`, under the unprivileged `printpilotproxy` account, and is managed with the `printpilotproxy` command. Installation, the management group, firewall commands and logs: [LINUX.md](LINUX.md).

### Windows Firewall
With `Firewall.RuleEnabled` (the default) the service keeps two inbound allow rules for `PrintPilotProxy.Service.exe`:
`PrintPilotProxy` (TCP, the listener port, moved when the port changes) and `PrintPilotProxy Discovery (UDP-In)`
(UDP 37421). In `AllowList` mode both admit only the enabled allowed clients. They cover every firewall profile, so a
network Windows classifies as Public keeps working. The management app gets no inbound rule: it only talks to the
service over a local named pipe.

### Logs
Logs are located in `C:\ProgramData\PrintPilotProxy\Logs\` (Linux: `/var/log/printpilotproxy` and the journal; macOS: `/Library/Logs/PrintPilotProxy`; `printpilotproxy logs tail` on every platform). Check the Event Viewer if the service fails to start or crashes unexpectedly.

At the default level the log has lifecycle events and one line per request (forwarded requests only while
`Logging.RequestLoggingEnabled` is on; refused and failed requests always, as warnings). The per-connection trace that
shows each step of a tunnel is written at Debug only: set `Logging.MinimumLevel` to `Debug` and apply the
configuration to see it (no service restart), and set it back afterwards. See
[TROUBLESHOOTING.md](TROUBLESHOOTING.md#reading-the-log). The file sink writes synchronously, so the last lines before
a crash are not lost.
