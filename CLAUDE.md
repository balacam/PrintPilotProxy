# PrintPilotProxy

Secure forward HTTP CONNECT proxy for PrintPilot clients on restricted networks (hospitals, banks, intranets). .NET 10 (LTS). Service and CLI on Windows, Linux and macOS. WPF in the Windows installer, with Avalonia desktop management available on all three operating systems. Read `PROJECT_CONTEXT.md` first, then `docs/` (`ARCHITECTURE.md`, `SECURITY.md`, `COMMUNICATION.md`).

## Commands

```powershell
# Always name the solution: the repo may also contain a .slnx, which causes MSB1011 otherwise.
dotnet restore PrintPilotProxy.sln
dotnet build PrintPilotProxy.sln --configuration Release --no-restore
dotnet test PrintPilotProxy.sln --configuration Release --no-build
```

Run the solution checks locally before pushing. `scripts/verify.ps1` runs all three on Windows. Add `-p:EnableWindowsTargeting=true` on Linux or macOS to cross-build WPF and run the portable suites. Tests pass a temporary `IPlatformPathProvider` to keep live service data out of the test run. See `docs/BUILD.md` for packaging. `deploy/pack.ps1` regenerates the files in `publish\`. Use `-OutputDir` with `deploy/pack-unix.ps1` for Unix verification builds.

## Layout

`src/`: `Core` (domain), `Proxy` (engine), `Infrastructure` (platform-specific IPC, I/O and security), `Service` (cross-platform host), `App` (WPF), `Desktop` (Avalonia), `App.Core` (shared management view models and translations), `Cli`, and `Installer`. Tests are in `tests/PrintPilotProxy.*.Tests`. The management apps and CLI share the Windows named-pipe and Linux/macOS Unix-socket protocols. See `docs/LINUX.md` for the Unix socket and configuration paths.

## Rules that are easy to get wrong

- Access control: new installations start in `AllowAll` mode with destination port restrictions off (`DestinationPortRestrictionsEnabled = false`) for zero-friction LAN setup; administrators can switch to `AllowList`, enable destination port/host restrictions, or enable optional `PrintPilot-HMAC` auth in `Proxy-Authorization`. Never add TLS interception (no MITM); the proxy only tunnels.
- Clients find the proxy by UDP broadcast on 37421 and connect on TCP 3128. Changing either breaks deployed PrintPilot clients.
- Windows paths, the pipe name and ACL, DPAPI and the service name must not change: existing installs upgrade in place. CLI text is English only and not in the resx set.
- The proxy is a transport only. Authentication, licensing and device enrollment belong to PrintPilotServer / `alacam.it`.
- `.agents/rules/documentation-maintenance.md` applies: update `docs/` or `PROJECT_CONTEXT.md` with behaviour changes. `DOCUMENTATION_AUDIT.md` records known doc drift.
- `docs/archive/` holds one-off history (e.g. the 0.1.0 release note); `CHANGELOG.md` is the current change record.
