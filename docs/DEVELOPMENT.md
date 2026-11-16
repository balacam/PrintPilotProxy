# Development Guide

This guide explains how to set up the development environment, build the project, and run it locally.

## Prerequisites
- **.NET 10 SDK** (the solution targets `net10.0`; only the WPF App and its tests target `net10.0-windows`, .NET 10 LTS).
- **Visual Studio 2022** (recommended for WPF support) or JetBrains Rider.
- **Windows 10/11** (required for the WPF App and Windows Service testing).

## Solution Structure
- `PrintPilotProxy.sln`: The main solution file encompassing all projects.

## Building the Project
Please see [BUILD.md](BUILD.md) for instructions on compiling the project and creating release packages.

## Running Locally

Because PrintPilotProxy uses a Windows Service and IPC, running it locally requires starting multiple components.

### 1. Run the Service (Background)
For debugging, you can run the Service as a console application instead of installing it as a Windows Service.
```bash
cd src/PrintPilotProxy.Service
dotnet run
```
*Note: The Service requires administrative privileges to modify Windows Firewall rules and bind to certain IPs. Run your terminal or IDE as Administrator.*

### 2. Run the Management App (UI)
While the Service is running, open a new terminal to start the UI.
```bash
cd src/PrintPilotProxy.App
dotnet run
```
The App will connect to the running Service via Named Pipes. On Linux/macOS, run the service without root under a scratch root and drive it with the CLI:

```sh
export PRINTPILOTPROXY_ROOT=/tmp/ppx
dotnet run --project src/PrintPilotProxy.Service &
dotnet run --project src/PrintPilotProxy.Cli -- status
```

## Running Tests
Please see [TESTING.md](TESTING.md) for details on running unit and integration tests.

## Pre-push verification
There is no CI for this repository (GitHub Actions does not start on this account), so verification is local.
`scripts/verify.ps1` runs `dotnet restore`, a Release `dotnet build` and `dotnet test` for `PrintPilotProxy.sln` and
exits non-zero on the first failure:

```powershell
pwsh -File scripts/verify.ps1            # restore, build, test
pwsh -File scripts/verify.ps1 -SkipTests # restore and build only
```

`scripts/hooks/pre-push` is a sample git hook that runs the script and blocks the push when it fails. It is not
enabled by default. To enable it for your clone:

```powershell
git config core.hooksPath scripts/hooks
```

Undo with `git config --unset core.hooksPath`; skip it for a single push with `git push --no-verify`. Building the
solution does not build the WiX installer and never writes into `publish\`; only `deploy/pack.ps1` does (see
[BUILD.md](BUILD.md)).

## Code Style & Guidelines
- The project follows standard C# naming conventions.
- Platform-specific logic (Windows registry, named pipes, firewall, Unix sockets, file modes) must be isolated in `PrintPilotProxy.Infrastructure` behind a Core interface, and registered per OS in `AddInfrastructureServices`.
- Command-line output is English only and is not part of the resx translation set. Add a command in `src/PrintPilotProxy.Cli/Commands.cs` (summary, details, at least one example) and regenerate `docs/CLI.md` with `scripts/generate-cli-doc.sh`.
- Core business logic, configuration models, and security validation must reside in `PrintPilotProxy.Core` without external dependencies.
- **Dependency Injection**: Services are registered in `InfrastructureServiceExtensions.cs` and `ProxyServiceExtensions.cs`.
