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
On Linux or macOS, pass `-p:EnableWindowsTargeting=true` to a solution restore or build. This lets the SDK build the
WPF project against the Windows reference assemblies during a cross-platform build.

## Version
`Directory.Build.props` holds the only version number (`<Version>`). Assembly and file versions, the MSI
`ProductVersion` and the MSI file name (`PrintPilotProxy-<Version>-x64.msi`) are all derived from it, and
`deploy/pack.ps1 -Version x.y.z` overrides all of them together. Keep it three numeric parts.

## Packaging
The official releases are packaged in these formats:
1. **Windows Installer (.msi)**: Handled by the `PrintPilotProxy.Installer` project (WiX Toolset).
2. **Portable ZIP Archive**: Contains the published binaries for App, Cli, and Service.
3. **Linux and macOS archives** (`PrintPilotProxy-<version>-<rid>.tar.gz` for `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`): Service and CLI, self-contained single-file, with the install scripts. Built by `deploy/pack-unix.ps1`; see [LINUX.md](LINUX.md#building-the-archives).
4. **Linux and macOS desktop archives** (`PrintPilotProxy-<version>-<rid>-desktop.tar.gz`): Service, CLI and the self-contained Avalonia app. Build with `deploy/pack-unix.ps1 -IncludeDesktop`. [Desktop installation](LINUX.md#desktop-management)

To publish the self-contained binaries:
```bash
dotnet publish src/PrintPilotProxy.App -c Release -r win-x64 --self-contained true -o publish/App
dotnet publish src/PrintPilotProxy.Service -c Release -r win-x64 --self-contained true -o publish/Service
dotnet publish src/PrintPilotProxy.Cli -c Release -r win-x64 --self-contained true -o publish/Cli
```

Run Avalonia from source with `dotnet run --project src/PrintPilotProxy.Desktop`. Start the service before connecting.

The Service and CLI also publish for the other platforms from the same source (one `net10.0` target), e.g.
`dotnet publish src/PrintPilotProxy.Service -c Release -r linux-x64 --self-contained true -o <folder>`. Neither output
contains desktop libraries (only the 16-20 KB `WindowsBase.dll`/`System.Drawing.dll` type-forwarding facades that every
.NET runtime ships).

`deploy/pack.ps1` does the whole Windows release: single-file self-contained publishes into `publish\staging\{App,Service,Cli}`,
the MSI, the portable ZIP and `SHA256SUMS.txt`. (It passes `-p:OutputPath=<repo>\publish\` to the installer build, and it deletes the files in `publish\` first.)
`deploy/pack-unix.ps1`, run afterwards, adds the Unix archives and `SHA256SUMS-unix.txt` and touches nothing else there.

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
