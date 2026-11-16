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
        Cli[printpilotproxy CLI]
        Service[Service
Windows Service / systemd / launchd]
        
        App <-->|Named Pipes IPC| Service
        Cli <-->|Named pipe or Unix socket IPC| Service
        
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
   - **Responsibility**: The long-running service host (`IHostedService`), one cross-platform `net10.0` project: `UseWindowsService()` (Windows SCM), `UseSystemd()` (Linux, `Type=notify`), the console lifetime under launchd (macOS). Each is a no-op outside its service manager.
   - **Details**: Hosts the proxy engine, manages the Windows Firewall rules for the product (Windows only), handles UDP auto-discovery, and exposes the management channel (named pipe on Windows, Unix domain socket on Linux/macOS).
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
   - **Responsibility**: The full command-line management tool (`printpilotproxy` on Linux/macOS, `PrintPilotProxy.Cli.exe` on Windows); reference in [CLI.md](CLI.md).
   - **Details**: A hand-written parser over one command table (`Commands.cs`), so help, docs and tests share it. Commands use only `IIpcClient` (and `IPlatformServiceManager` / the log folder for `service status` and `logs tail`), so they are tested against a fake channel. Configuration changes read the whole configuration, change it, validate it locally and send it back, as the App does.

6. **`PrintPilotProxy.Infrastructure`**
   - **Responsibility**: Platform-specific implementations behind the Core seams (`IPlatformPathProvider`, `IDataProtector`, `IPlatformServiceManager`, `IPlatformFirewallManager`, `IIpcServer`/`IIpcClient`).
   - **Details**: `AddInfrastructureServices` registers one set per OS at run time:

     | Seam | Windows | Linux | macOS |
     |---|---|---|---|
     | Paths | `WindowsPathProvider` (`C:\ProgramData\PrintPilotProxy`) | `UnixPathProvider` (`/etc`, `/var/lib`, `/var/log/printpilotproxy`) | `UnixPathProvider` (`/Library/...`) |
     | File protection | `PrivateFileAcl` (SYSTEM + Administrators) | mode 0600 / 0700 | same |
     | Secrets | `DpapiDataProtector` (LocalMachine) | `FileKeyDataProtector` (AES-256-GCM, key file) | same |
     | Service manager | `WindowsServiceManager` (sc.exe) | `SystemdServiceManager` (systemctl) | `LaunchdServiceManager` (launchctl) |
     | Firewall | `WindowsFirewallManager` (netsh) | `UnmanagedFirewallManager` | same |
     | Management channel | `NamedPipeIpcServer`/`NamedPipeIpcClient` | `UnixSocketIpcServer`/`UnixSocketIpcClient` | same |

     Shared: JSON configuration, HMAC authenticator, discovery, `NetworkInterfaceDiscovery` (System.Net.NetworkInformation works on all three), `NetworkChangeMonitor` (`NetworkChange`: IP Helper on Windows, netlink on Linux, SystemConfiguration on macOS), and `IpcConnectionHandler`, the one protocol loop both servers run.

## Cross-Platform Considerations
The Service and the CLI publish for `win-x64`, `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64` from the same source; only the WPF App (`net10.0-windows`) is Windows-only (a later phase may port it). The Linux and macOS packages contain no desktop libraries. UDP discovery binds `0.0.0.0:37421` with `SocketOptionName.ReuseAddress`, which .NET maps to SO_REUSEADDR plus SO_REUSEPORT on Unix, so the listener can share the port with PrintPilotServer as on Windows and receives limited (255.255.255.255) and subnet broadcasts; replies are unicast. Installation and operation: [LINUX.md](LINUX.md).
