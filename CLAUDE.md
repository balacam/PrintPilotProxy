# PrintPilotProxy

Secure forward HTTP CONNECT proxy for PrintPilot clients on restricted networks (hospitals, banks, intranets). .NET 10 (LTS). Service on Windows (Windows Service), Linux (systemd) and macOS (launchd); WPF management app on Windows; `printpilotproxy` CLI everywhere. Read `PROJECT_CONTEXT.md` first, then `docs/` (`ARCHITECTURE.md`, `SECURITY.md`, `COMMUNICATION.md`).

## Commands

```powershell
# Always name the solution: the repo may also contain a .slnx, which causes MSB1011 otherwise.
dotnet restore PrintPilotProxy.sln
dotnet build PrintPilotProxy.sln --configuration Release --no-restore
dotnet test PrintPilotProxy.sln --configuration Release --no-build
```

There is no CI in this repo (the workflow was removed on 2026-10-18 because GitHub Actions did not start on this account); run the commands above locally before pushing (`scripts/verify.ps1` runs all three; `scripts/hooks/pre-push` is an opt-in sample hook, see `docs/DEVELOPMENT.md`). Tests must not write to `C:\ProgramData\PrintPilotProxy`: give the engine a temporary `IPlatformPathProvider`. Packaging and release: `docs/BUILD.md`, `RELEASE.md`, `src/PrintPilotProxy.Installer`. The solution build skips the installer project and never writes into `publish\` (released artifacts live there); only `deploy/pack.ps1` produces them, and it deletes and regenerates everything in `publish\`, so do not run it casually. `deploy/pack-unix.ps1` builds the Linux/macOS tar.gz archives and only adds its own files to `publish\`. On Linux run the test projects one by one (the App tests need Windows).

## Layout

`src/`: `Core` (platform-neutral domain), `Proxy` (engine wrapping Unobtanium Web Proxy), `Infrastructure` (IPC, I/O, security; Windows and Unix implementations chosen at run time in `AddInfrastructureServices`), `Service` (cross-platform host), `App` (WPF UI, Windows), `Cli` (full management tool), `Installer`. Tests are in `tests/PrintPilotProxy.*.Tests` (Core, Proxy, Infrastructure, Service, Cli, App). App and CLI talk to the Service over a named pipe (Windows) or the Unix socket `/run/printpilotproxy/management.sock`. Config lives in `C:\ProgramData\PrintPilotProxy\config.json` / `/etc/printpilotproxy/config.json`.

## Rules that are easy to get wrong

- Deny-by-default: client IP must be in the ACL, destination ports are restricted, optional `PrintPilot-HMAC` auth in `Proxy-Authorization`. Never add TLS interception (no MITM); the proxy only tunnels.
- Clients find the proxy by UDP broadcast on 37421 and connect on TCP 3128. Changing either breaks deployed PrintPilot clients.
- Windows paths, the pipe name and ACL, DPAPI and the service name must not change: existing installs upgrade in place. CLI text is English only and not in the resx set.
- The proxy is a transport only. Authentication, licensing and device enrollment belong to PrintPilotServer / `alacam.it`.
- `.agents/rules/documentation-maintenance.md` applies: update `docs/` or `PROJECT_CONTEXT.md` with behaviour changes. `DOCUMENTATION_AUDIT.md` records known doc drift.
- `docs/archive/` holds one-off history (e.g. the 0.1.0 release note); `CHANGELOG.md` is the current change record.
