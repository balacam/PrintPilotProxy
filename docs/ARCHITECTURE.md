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
   - **Access checks**: in order client ACL, authentication, destination port, optional destination host allow list. `AccessControlList` holds an immutable snapshot with every entry parsed once (`IpAddressRule`, `DestinationHostRule` in Core) and swaps it atomically on `Refresh`; a request takes no lock. Each request is reported once through `RequestProcessed` with an `Outcome` (`Forwarded`, `Denied`, `Failed`).
   - **Traffic counter**: `TotalBytesTransferred` counts plain-HTTP response bodies only. Unobtanium 0.1.5 reports only the client-to-destination direction of a non-decrypted tunnel (`DataSent`; `DataReceived` never fires), so tunnel traffic is not counted rather than counted by half.
   - **Why Unobtanium?**: After evaluating alternatives like Titanium, YARP, Caddy, Squid, FiddlerCore, and PassThroughProxy, Unobtanium provided the right balance of a native .NET API, robust connection handling, and a lightweight footprint.

3. **`PrintPilotProxy.Service`**
   - **Responsibility**: The long-running Windows Service host (`IHostedService`).
   - **Details**: Hosts the proxy engine, manages Windows Firewall rules for the product, handles UDP auto-discovery, and exposes a Named Pipe IPC server for management.
   - **Supervision**: `ProxySupervisor` (in `PrintPilotProxy.Infrastructure/Hosting`) keeps the engine and discovery in the operator's desired state. Service start with `AutoStartProxy` and the `StartProxy`/`RestartProxy` commands mean "running"; `StopProxy` means "stopped" and is never undone. While "running", a failed or dead engine (`Stopped`/`Faulted`) and a dead discovery listener are restarted with capped exponential backoff when `Service.AutoRestartOnFailure` is true (no attempt limit, config.json reloaded each time). The named-pipe channel is started first and answers throughout. Every supervision pass holds the same gate as the state-changing IPC commands, so it cannot interleave with a configuration apply or an operator command.
   - **Status**: the `StatusResponse` adds the supervision state to the engine status: `DesiredRunning`, `StartRetryPending`, `FailedStartAttempts`, `NextStartAttempt`, `LastStartError`, and `ConfigurationError` while config.json cannot be read. The supervisor publishes an immutable snapshot after every change, so a status request reads it without the gate.
   - **Unreadable configuration**: if config.json cannot be parsed at service start, the service still starts the named pipe and supervision, refreshes the ACL with a closed (empty `AllowList`) configuration, and leaves the proxy stopped with the `AutoStartProxy` decision open. The first configuration applied over the pipe replaces the file (after a byte-for-byte backup) and its `AutoStartProxy` decides; a `StartProxy` after a hand repair also works. The start-up load runs under the gate, so it cannot overtake a configuration applied meanwhile.
   - **Shutdown**: the worker stops discovery and the engine while holding the gate (bounded wait of 15 s), and a mutating command that reaches the gate afterwards is refused, so a late `StartProxy` cannot bring the engine back.
   - **Logging**: the service owns a Serilog `LoggingLevelSwitch`; `Logging.MinimumLevel` is applied whenever a configuration is loaded to start the proxy or applied over the pipe. The file sink is synchronous on purpose (an asynchronous sink can lose the last lines before a crash). Per-connection tracing in the engine is Debug and source-generated, so below Debug it costs a level check.
   - **Listener addresses**: `ListenerAddressResolver` (Core) is the one place that turns the listener settings into addresses. The engine binds and rebinds with it and the service checks port availability on exactly those addresses.
   - **Address changes**: `INetworkChangeMonitor` (Core; Windows implementation `NetworkChangeMonitor` over `NetworkChange`, debounced 3 s) wakes the supervisor, which calls `IProxyEngine.RefreshListenersAsync`. In `Auto` and `SpecificAdapter` mode the engine closes listeners on vanished addresses and binds new ones, leaving listeners on unchanged addresses (and their open tunnels) alone; `AllInterfaces` and `SpecificAddress` are not rebound. A periodic pass every 30 s catches changes the OS did not report. A start waiting out its backoff is retried at once on an address change (DHCP arriving late after boot).

4. **`PrintPilotProxy.App`**
   - **Responsibility**: The graphical management application (WPF).
   - **Details**: Uses `CommunityToolkit.Mvvm`. It does not manage the proxy directly; instead, it acts as a client that sends configuration updates and status requests to the Windows Service via IPC.
   - **Status polling**: one `StatusPoller` (singleton) polls `GetStatus` every 5 s, and `GetConfiguration` only while a subscribed page needs it, and hands the snapshot to every subscribed view model (main window, Dashboard, Service). It runs only while someone is subscribed and never overlaps polls. It has no WPF dependency except the injected `IPollingTimer` (`DispatcherPollingTimer` in the app), so it can move with the view models to another UI toolkit.

5. **`PrintPilotProxy.Cli`**
   - **Responsibility**: Command-line management interface.
   - **Details**: Uses the same IPC mechanisms as the App to control the background service.

6. **`PrintPilotProxy.Infrastructure`**
   - **Responsibility**: Platform-specific implementations.
   - **Details**: Manages file paths (e.g., `C:\ProgramData\PrintPilotProxy`), reads/writes JSON configuration, and provides the HMAC authenticator logic.

## Cross-Platform Considerations
While the solution currently focuses on Windows environments (utilizing Windows Services and WPF), the `Core`, `Proxy`, and `Infrastructure` layers target `net10.0` (no Windows-only target framework). 
**Planned Linux Support**: Future support for Linux will focus on headless operation running as a `systemd` service for background execution, leveraging the CLI for management. A graphical UI for Linux is not planned.
