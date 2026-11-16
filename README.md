# PrintPilotProxy

PrintPilotProxy is a forward HTTP/HTTPS proxy designed to enable PrintPilot clients to communicate over restricted networks. It safely tunnels traffic through firewalls while providing granular access control, security auditing, and monitoring.

## Why PrintPilotProxy?

In highly secured environments (like hospitals or financial institutions), print clients often cannot connect directly to external mail/SMTP servers due to firewall restrictions. PrintPilotProxy solves this by acting as a secure intermediary.

```mermaid
graph LR
    subgraph LAN["Restricted Local Network (LAN)"]
        PC1["Print Client 1"]
        PC2["Print Client 2"]
        Proxy["PrintPilotProxy<br/>(TCP 3128 / UDP 37421)"]

        PC1 -.->|1. Discovery Broadcast<br/>UDP 37421| Proxy
        PC1 -->|2. HTTP CONNECT<br/>TCP 3128| Proxy
        PC2 -->|HTTP CONNECT<br/>TCP 3128| Proxy
    end

    subgraph Perimeter["Perimeter / Edge"]
        FW["Firewall"]
    end

    subgraph External["External Network"]
        SMTP["SMTP Server<br/>(Mail Server / Relay)"]
    end

    Proxy -->|Forward / Tunnel| FW
    FW --> SMTP

    PC1 -.->|Direct Access Blocked ✕| FW
    style FW fill:#f9f,stroke:#333,stroke-dasharray: 5 5
```

## Features

- **Forward HTTP/HTTPS Proxy**: Tunnels traffic securely using CONNECT.
- **Client Access Control (ACL)**: Restrict access by IP or CIDR ranges.
- **Destination Port Restrictions**: Only allow connections to required ports (e.g., 80, 443).
- **Background service**: Windows Service, systemd unit on Linux, launchd daemon on macOS.
- **WPF Management Interface** (Windows): Graphical interface for configuration and monitoring.
- **Command-line management** (`printpilotproxy`, all platforms): everything the management app does, scriptable, with `--json` output. See [docs/CLI.md](docs/CLI.md).
- **Security Audits**: Automated checks to ensure your configuration is secure.

## Supported Platforms

- **Windows**: Fully supported (Windows Service, WPF UI, CLI).
- **Linux** (x64, arm64): service (systemd) and CLI, headless, no GUI. Exercised in a container during development, not yet on a physical server. See [docs/LINUX.md](docs/LINUX.md).
- **macOS** (x64, arm64): service (launchd) and CLI. Compiled and unit-tested only; not yet run on a Mac. Unsigned, no `.pkg`.

## Quick Start

Take your system from nothing installed to PrintPilot using the proxy with these simple steps:

1. **Install**: Download and install PrintPilotProxy on your intended proxy server.
2. **Open App**: Launch the PrintPilotProxy Management application.
3. **Select Interface**: Choose the network interface to bind the proxy to.
4. **Config Port**: Ensure the port is set (default 3128).
5. **Add Client IP**: Add the IP address of your PrintPilot PC to the Allowed Clients list.
6. **Apply**: Save the configuration changes.
7. **Start**: Start the proxy service.
8. **Configure Client**: Configure your PrintPilot client to use the proxy server's IP and port.

## Configuration Overview

Configuration is stored in `C:\ProgramData\PrintPilotProxy\config.json` on Windows, `/etc/printpilotproxy/config.json` on Linux and `/Library/Application Support/PrintPilotProxy/config.json` on macOS. Manage it with the WPF UI (Windows) or the `printpilotproxy` command, or edit it directly.

On a headless Linux server: `sudo ./install.sh` from the release archive, then `printpilotproxy clients add <client-ip>` and `printpilotproxy status` ([walkthrough](docs/LINUX.md#headless-linux-server-walkthrough)).

## Proxy Engine

PrintPilotProxy uses the **Unobtanium Web Proxy** engine. After evaluating alternatives like Titanium, YARP, and FiddlerCore, Unobtanium was selected for its robust MITM capabilities and straightforward configuration, though we disable interception for PrintPilotProxy.

## Integration

Configure your PrintPilot clients to use the proxy server's IP and port (default 3128) or use LAN Auto-Discovery (UDP 37421).

## Building from Source

1. Clone the repository.
2. Build solution: `dotnet build PrintPilotProxy.sln`
3. Run tests: `dotnet test PrintPilotProxy.sln`

*(Note: Always specify `PrintPilotProxy.sln` to prevent MSBuild `MSB1011` ambiguity between `.sln` and `.slnx` files).*


## Contributing

Please see [CONTRIBUTING.md](CONTRIBUTING.md) for details on how to contribute.

## License

This project is licensed under the MIT License. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for details on third-party dependencies.
