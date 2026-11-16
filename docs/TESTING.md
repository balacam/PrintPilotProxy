# Testing Guide

Unit and integration tests are located in the `tests/` directory.

## Running All Tests
To execute all test suites across the solution, use the .NET CLI targeting the solution file:

```bash
dotnet test PrintPilotProxy.sln
```

`scripts/verify.ps1` runs restore, Release build and tests in one go; see [DEVELOPMENT.md](DEVELOPMENT.md#pre-push-verification).

> [!IMPORTANT]
> **AI & Developer Note (MSB1011 Ambiguity)**:
> You must explicitly specify `PrintPilotProxy.sln` (e.g., `dotnet test PrintPilotProxy.sln`). Because the directory contains both `PrintPilotProxy.sln` and `PrintPilotProxy.slnx`, running bare `dotnet test` will fail with MSBuild error `MSB1011: Specify which project or solution file to use`.

## Running Specific Test Suites
You can run individual test projects independently:

```bash
# Core Domain & Model Tests (Platform-agnostic, fast)
dotnet test tests/PrintPilotProxy.Core.Tests/PrintPilotProxy.Core.Tests.csproj

# Proxy Engine & ACL Tests
dotnet test tests/PrintPilotProxy.Proxy.Tests/PrintPilotProxy.Proxy.Tests.csproj

# Infrastructure, HMAC, IPC, supervision & Network Tests
dotnet test tests/PrintPilotProxy.Infrastructure.Tests/PrintPilotProxy.Infrastructure.Tests.csproj

# Service worker (management commands, start-up, shutdown, logging, firewall rules)
dotnet test tests/PrintPilotProxy.Service.Tests/PrintPilotProxy.Service.Tests.csproj

# WPF Management App & ViewModel Tests
dotnet test tests/PrintPilotProxy.App.Tests/PrintPilotProxy.App.Tests.csproj
```

## Test Suite Coverage
- **`PrintPilotProxy.Core.Tests`**: Validates configuration models, CIDR / IP ACL parsing, configuration validation, and security auditing rules.
- **`PrintPilotProxy.Proxy.Tests`**: Validates Unobtanium proxy engine lifecycle, connection tunneling, and client/port ACL enforcement.
  - `Contract/ProxyEngineContractTests.cs` is written against `IProxyEngine` only and runs real sockets on loopback with OS-assigned ports and a local TCP echo server as the destination: CONNECT tunnels bytes both ways, client not in the allow list gets 403, a disallowed destination port gets 403, a missing header with authentication required gets 407 with the exact `Proxy-Authenticate: PrintPilot-HMAC realm="PrintPilotProxy"` challenge, a valid `PrintPilot-HMAC` header tunnels, a replayed nonce gets 407, stopping closes the listeners, the status reports the listening addresses, and `RefreshListenersAsync` rebinds only changed addresses in `Auto` mode while a tunnel on an unchanged address keeps working. `UnobtaniumProxyEngineContractTests` runs it against the current engine; another engine implementation derives from the same base class and implements `CreateEngine`. The contract also covers the destination host allow list (an allowed name, IP or CIDR tunnels; another host gets 403 without reaching the destination, including name-vs-IP and apex-vs-wildcard cases; disabled means today's behaviour; a `Refresh` applies it without a restart) and that each request is reported once with its `Outcome`.
- **`PrintPilotProxy.Core.Tests`** also compares `IpAddressRule` (the pre-parsed ACL entry) with `NetworkValidator.IsMatch` over a grid of entries and addresses, so the lock-free ACL cannot drift from the original matching rules.
- **`PrintPilotProxy.Infrastructure.Tests`**: Validates zero-touch HMAC authentication (clock skew, replay, signature mismatch), named pipe IPC security, DPAPI data protection, UDP discovery rate limiting, `ProxySupervisor` (unlimited retries with capped backoff, single attempt when `AutoRestartOnFailure` is off, configuration reload per attempt, a deliberate stop never undone, restart of a dead engine or discovery, gate serialisation, the published supervision state), fail-closed loading of configuration files without a client access mode, unreadable configuration files, and the firewall rules and netsh arguments (generated only; the real firewall is never touched).
- **`PrintPilotProxy.Service.Tests`** (targets `net10.0`, so it also runs on Linux): Runs `ProxyWorker` against a real configuration manager on a temporary folder and fakes for the engine, pipe, firewall and network: an unreadable config.json at start (service stays up, proxy closed, reason in status and audit, a valid apply backs the file up, replaces it and starts the proxy), refusal of a payload without `clientAccess.mode`, the supervision fields of the status response, shutdown waiting for an in-flight command and refusing a late one, runtime `Logging.MinimumLevel` (also through the real host builder), one log line per request, firewall rules following the port, and the host allow list applied without an engine restart; the management messages for backups, restore (backup names only), the upstream proxy (password protected in the service) and the firewall where it is not managed.
- **`PrintPilotProxy.Cli.Tests`**: Runs every command against a fake `IIpcClient`: help for every command (`help <cmd>`, `--help`, `-h`, each with a description and an example), unknown commands with a suggestion, usage errors, the exit codes (service not reachable 3, permission denied 4, validation 5, not confirmed 6), confirmation rules (`--yes`, the non-interactive refusal, removing the last client), the JSON output shape, colour only on a terminal, that the whole configuration is sent back with `clientAccess.mode` and the password placeholder, and that a password is never accepted as an argument.
- **Linux/macOS parts**: `UnixPathProvider`, `FileKeyDataProtector` (round trip, tamper and wrong-key detection, DPAPI values recognised), `UnmanagedFirewallManager`, the systemd/launchd output parsers and the Unix peer authorization decisions (synthetic credentials) run on every OS. The Unix domain socket transport also runs on Windows 10+ (AF_UNIX), with fake peer credentials. Tests that need a real Unix OS (file modes, real SO_PEERCRED) are `[UnixFact]` and reported as skipped on Windows. On Linux run the projects one by one, all but `PrintPilotProxy.App.Tests` (WPF):

  ```sh
  for p in Core Infrastructure Service Proxy Cli; do dotnet test tests/PrintPilotProxy.$p.Tests/PrintPilotProxy.$p.Tests.csproj -c Release; done
  ```
- **`PrintPilotProxy.App.Tests`**: Validates WPF MVVM view models, log parsing, navigation routes, the shared `StatusPoller`, and that the pages which save the configuration send settings they have no UI for (the destination host list) back unchanged. Note that tests involving WPF views require a Windows STA (Single-Threaded Apartment) thread.

## Tests never write to ProgramData
The engine writes a root certificate file on every start and the App writes a navigation diagnostic log. Tests route
both to a per-run folder under `%TEMP%` (`TestPaths` in the Proxy tests, `TestEnvironment` in the App tests,
`TempPaths` in the Service tests), so a full
test run does not create `C:\ProgramData\PrintPilotProxy`. Keep it that way: pass a temporary `IPlatformPathProvider`
when a test constructs the engine.

## Soak / load test (opt-in)
`Soak_ManyConcurrentTunnels_AllEchoCorrectly` opens 200 concurrent tunnels and echoes 32 KiB through each five times.
It is skipped in the default run and only runs when `PRINTPILOT_RUN_SOAK=1` is set:

```powershell
$env:PRINTPILOT_RUN_SOAK = '1'
dotnet test tests/PrintPilotProxy.Proxy.Tests/PrintPilotProxy.Proxy.Tests.csproj -c Release --filter Category=Soak
Remove-Item Env:PRINTPILOT_RUN_SOAK
```

It runs on loopback only and does not measure a real network, an upstream proxy or long-term memory behaviour.
