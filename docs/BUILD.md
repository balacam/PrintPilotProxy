# Build & Packaging Guide

## Building the Project
You can build the project using the .NET CLI or Visual Studio.

```bash
# Clone the repository
git clone https://github.com/PrintPilotProxy/PrintPilotProxy.git
cd PrintPilotProxy

# Restore dependencies
dotnet restore PrintPilotProxy.sln

# Build the entire solution
dotnet build PrintPilotProxy.sln -c Release
```

> [!IMPORTANT]
> **AI & Developer Note (MSB1011 Ambiguity)**: 
> Always specify `PrintPilotProxy.sln` when invoking `dotnet build`, `dotnet test`, or `dotnet restore`. Because the repository contains both `PrintPilotProxy.sln` and `PrintPilotProxy.slnx`, invoking bare `dotnet build` without a target file will trigger MSBuild error `MSB1011: Specify which project or solution file to use`.


The solution targets .NET 10 (LTS); the .NET 10 SDK is required.

## Version
`Directory.Build.props` holds the only version number (`<Version>`). Assembly and file versions, the MSI
`ProductVersion` and the MSI file name (`PrintPilotProxy-<Version>-x64.msi`) are all derived from it, and
`deploy/pack.ps1 -Version x.y.z` overrides all of them together. Keep it three numeric parts.

## Packaging
The official releases are packaged in two formats:
1. **Windows Installer (.msi)**: Handled by the `PrintPilotProxy.Installer` project (WiX Toolset).
2. **Portable ZIP Archive**: Contains the published binaries for App, Cli, and Service.

To publish the self-contained binaries:
```bash
dotnet publish src/PrintPilotProxy.App -c Release -r win-x64 --self-contained true -o publish/App
dotnet publish src/PrintPilotProxy.Service -c Release -r win-x64 --self-contained true -o publish/Service
dotnet publish src/PrintPilotProxy.Cli -c Release -r win-x64 --self-contained true -o publish/Cli
```

`deploy/pack.ps1` does the whole release: single-file self-contained publishes into `publish\staging\{App,Service,Cli}`,
the MSI, the portable ZIP and `SHA256SUMS.txt`. It is the only path that writes release artifacts into `publish\`
(it passes `-p:OutputPath=<repo>\publish\` to the installer build).

`PrintPilotProxy.sln` lists the installer project but does not build it (it has no `Build.0` entry in any solution
configuration), so `dotnet build PrintPilotProxy.sln` works on a fresh clone without `publish\staging` and never
touches `publish\`. Building the installer on its own writes to `src\PrintPilotProxy.Installer\bin\<Configuration>\`
by default, not to `publish\`, so an ad-hoc build cannot overwrite a released MSI of the same version:

```powershell
# Packaging check against an existing publish output, into a scratch folder
dotnet build src/PrintPilotProxy.Installer/PrintPilotProxy.Installer.wixproj -c Release `
    -p:StagingDir=<repo>\publish\staging -p:OutputPath=<scratch>\
```

The installer packages `publish\staging` by default; `-p:StagingDir=<folder>` packages another publish output.

`src/PrintPilotProxy.Installer/Components.wxs` lists the native WPF libraries that a single-file publish leaves next to
`PrintPilotProxy.App.exe` (`D3DCompiler_47_cor3.dll`, `PenImc_cor3.dll`, `PresentationNative_cor3.dll`,
`vcruntime140_cor3.dll`, `wpfgfx_cor3.dll`; unchanged on .NET 10). After a runtime upgrade, compare that list with a
fresh publish of the App.
