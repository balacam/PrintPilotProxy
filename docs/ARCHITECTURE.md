# Architecture

PrintPilotProxy is designed with a clean architecture and separation of concerns, heavily utilizing .NET 10 (LTS) standard libraries.

## System Overview

```mermaid
flowchart TD
    subgraph PrintPilot Environment
        Client[PrintPilot Client]
    end

    subgraph PrintPilotProxy Server
        App[Management App\nWPF UI]
        Cli[Command Line Interface]
        Service[Windows Service]
        
        App <-->|Named Pipes IPC| Service
        Cli <-->|Named Pipes IPC| Service
        
        Service --> Proxy[Proxy Engine\nUnobtanium]
        Service --> ConfigStore[Configuration\nC:\ProgramData\PrintPilotProxy\config.json]
    end

    subgraph External Network
        Upstream[Corporate Upstream Proxy\nOptional]
        SMTP[External SMTP Server\ne.g., Office365, SendGrid]
    end

    Client -.->|UDP 37421\nDiscovery| Service
    Client ===>|TCP 3128\nHTTP CONNECT| Proxy
    Proxy ===>|TCP 443/587\nEncrypted Tunnel\nOptional Basic Auth| Upstream
    Upstream ===>|TCP 443/587| SMTP
    Proxy ===>|Direct Connection\nIf no upstream| SMTP
```

## Component Breakdown

1. **`PrintPilotProxy.Core`**
   - **Responsibility**: Contains platform-independent domain models (`ProxyConfiguration`), validation logic, interfaces, and security logic.
   - **Key Fact**: Has no dependencies on the proxy engine or UI frameworks.

2. **`PrintPilotProxy.Proxy`**
   - **Responsibility**: Implements the `IProxyEngine` abstraction.
   - **Details**: Wraps the **Unobtanium Web Proxy** library (version 0.1.5, MIT License). Handles incoming HTTP CONNECT requests, enforces the Access Control List (ACL), validates HMAC authentication, and establishes the tunnel. Interception/decryption is explicitly disabled.
   - **Why Unobtanium?**: After evaluating alternatives like Titanium, YARP, Caddy, Squid, FiddlerCore, and PassThroughProxy, Unobtanium provided the right balance of a native .NET API, robust connection handling, and a lightweight footprint.

3. **`PrintPilotProxy.Service`**
   - **Responsibility**: The long-running Windows Service host (`IHostedService`).
   - **Details**: Hosts the proxy engine, manages Windows Firewall rules for the product, handles UDP auto-discovery, and exposes a Named Pipe IPC server for management.
   - **Supervision**: `ProxySupervisor` (in `PrintPilotProxy.Infrastructure/Hosting`) keeps the engine and discovery in the operator's desired state. Service start with `AutoStartProxy` and the `StartProxy`/`RestartProxy` commands mean "running"; `StopProxy` means "stopped" and is never undone. While "running", a failed or dead engine (`Stopped`/`Faulted`) and a dead discovery listener are restarted with capped exponential backoff when `Service.AutoRestartOnFailure` is true (no attempt limit, config.json reloaded each time). The named-pipe channel is started first and answers throughout. Every supervision pass holds the same gate as the state-changing IPC commands, so it cannot interleave with a configuration apply or an operator command.
   - **Address changes**: `INetworkChangeMonitor` (Core; Windows implementation `NetworkChangeMonitor` over `NetworkChange`, debounced 3 s) wakes the supervisor, which calls `IProxyEngine.RefreshListenersAsync`. In `Auto` and `SpecificAdapter` mode the engine closes listeners on vanished addresses and binds new ones, leaving listeners on unchanged addresses (and their open tunnels) alone; `AllInterfaces` and `SpecificAddress` are not rebound. A periodic pass every 30 s catches changes the OS did not report. A start waiting out its backoff is retried at once on an address change (DHCP arriving late after boot).

4. **`PrintPilotProxy.App`**
   - **Responsibility**: The graphical management application (WPF).
   - **Details**: Uses `CommunityToolkit.Mvvm`. It does not manage the proxy directly; instead, it acts as a client that sends configuration updates and status requests to the Windows Service via IPC.

5. **`PrintPilotProxy.Cli`**
   - **Responsibility**: Command-line management interface.
   - **Details**: Uses the same IPC mechanisms as the App to control the background service.

6. **`PrintPilotProxy.Infrastructure`**
   - **Responsibility**: Platform-specific implementations.
   - **Details**: Manages file paths (e.g., `C:\ProgramData\PrintPilotProxy`), reads/writes JSON configuration, and provides the HMAC authenticator logic.

## Cross-Platform Considerations
While the solution currently focuses on Windows environments (utilizing Windows Services and WPF), the `Core`, `Proxy`, and `Infrastructure` layers target `net10.0` (no Windows-only target framework). 
**Planned Linux Support**: Future support for Linux will focus on headless operation running as a `systemd` service for background execution, leveraging the CLI for management. A graphical UI for Linux is not planned.
