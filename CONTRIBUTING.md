# Contributing to PrintPilotProxy

We welcome contributions! Please follow these guidelines:

## Getting Started
1. Clone the repository: `git clone https://github.com/balacam/PrintPilotProxy.git`
2. Ensure you have the .NET 10 SDK installed.
3. Build the solution: `dotnet build PrintPilotProxy.sln` (always name the solution; see docs/BUILD.md)
4. Run tests: `dotnet test PrintPilotProxy.sln`

## Coding Conventions
- We use C# and target .NET 10 (`net10.0`, `net10.0-windows` for the service, the WPF app and its tests).
- Follow standard C# naming conventions.
- Use nullable reference types.
- Follow MVVM pattern for the WPF application.

## Pull Request Process
1. Fork the repo and create your branch from `main`.
2. Make your changes and write unit tests.
3. Ensure all tests pass. There is no CI: run `scripts/verify.ps1` (restore, Release build, tests) before you push, or enable the sample pre-push hook described in [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md#pre-push-verification).
4. Submit a Pull Request with a clear description of your changes.

## Issue Reporting
Use the GitHub issue tracker to report bugs or request features. Please use the provided templates.

## Security Reporting
Please see [SECURITY.md](SECURITY.md) for our responsible disclosure policy.
