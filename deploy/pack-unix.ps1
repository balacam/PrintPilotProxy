<#
.SYNOPSIS
    Builds the Linux and macOS release archives (service + command-line tool, self-contained, no GUI).

.DESCRIPTION
    For each runtime identifier the Service and CLI are published self-contained and single-file, then packed with
    the install scripts into PrintPilotProxy-<version>-<rid>.tar.gz. The archive is written with System.Formats.Tar so
    that executables and scripts carry mode 0755 even when it is built on Windows (an NTFS checkout has no Unix
    modes, and Windows tar.exe would store 0644).

    Only these files are written: <OutputDir>\PrintPilotProxy-<version>-<rid>.tar.gz, <OutputDir>\SHA256SUMS-unix.txt
    and the scratch folder <OutputDir>\unix-staging. Nothing else in the output folder is deleted or replaced, so the
    Windows release files that deploy/pack.ps1 writes to publish\ are left alone. Run this script after pack.ps1 when
    building a full release (pack.ps1 clears the files in publish\).

.PARAMETER Version
    Defaults to <Version> in Directory.Build.props.

.PARAMETER RuntimeIdentifiers
    Defaults to linux-x64, linux-arm64, osx-x64, osx-arm64.

.PARAMETER OutputDir
    Defaults to <repo>\publish.
#>
param (
    [string]$Version,
    [string[]]$RuntimeIdentifiers = @("linux-x64", "linux-arm64", "osx-x64", "osx-arm64"),
    [string]$OutputDir
)
$ErrorActionPreference = "Stop"

$rootDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $rootDir "publish" }
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $rootDir "Directory.Build.props")
    $Version = $props.Project.PropertyGroup.Version.Trim()
}

New-Item $OutputDir -ItemType Directory -Force | Out-Null
$stagingRoot = Join-Path $OutputDir "unix-staging"
if (Test-Path $stagingRoot) { Remove-Item $stagingRoot -Recurse -Force }

# Files the archive must mark executable (relative to the package root, forward slashes).
$executables = @("service/PrintPilotProxy.Service", "cli/printpilotproxy", "install.sh", "uninstall.sh")

function Add-TarTree([System.Formats.Tar.TarWriter]$writer, [string]$folder, [string]$prefix) {
    $dirEntry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, "$prefix/")
    $dirEntry.Mode = [System.IO.UnixFileMode]"UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute"
    $writer.WriteEntry($dirEntry)
    $base = (Resolve-Path $folder).Path.TrimEnd('\', '/')
    Get-ChildItem $folder -Recurse | Sort-Object FullName | ForEach-Object {
        $relative = $_.FullName.Substring($base.Length + 1).Replace('\', '/')
        $name = "$prefix/$relative"
        if ($_.PSIsContainer) {
            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, "$name/")
            $entry.Mode = [System.IO.UnixFileMode]"UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute"
            $writer.WriteEntry($entry)
            return
        }
        $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $name)
        $entry.Mode = if ($executables -contains $relative) {
            [System.IO.UnixFileMode]"UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute"
        } else {
            [System.IO.UnixFileMode]"UserRead, UserWrite, GroupRead, OtherRead"
        }
        $entry.ModificationTime = $_.LastWriteTimeUtc
        $stream = [System.IO.File]::OpenRead($_.FullName)
        try {
            $entry.DataStream = $stream
            $writer.WriteEntry($entry)
        } finally {
            $stream.Dispose()
        }
    }
}

$hashes = @()
foreach ($rid in $RuntimeIdentifiers) {
    $package = "printpilotproxy-$Version-$rid"
    $stage = Join-Path $stagingRoot $package
    Write-Host "==> $rid" -ForegroundColor Cyan
    foreach ($part in @(@{ Name = "service"; Project = "src/PrintPilotProxy.Service/PrintPilotProxy.Service.csproj" },
                        @{ Name = "cli"; Project = "src/PrintPilotProxy.Cli/PrintPilotProxy.Cli.csproj" })) {
        $out = Join-Path $stage $part.Name
        dotnet publish (Join-Path $rootDir $part.Project) -c Release -r $rid --self-contained true `
            -p:PublishSingleFile=true -p:Version=$Version -p:DebugType=none -p:GenerateDocumentationFile=false -o $out
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($part.Name) $rid" }
    }

    # The Unix command name. The apphost embeds the assembly name, not its own file name, so a rename is safe.
    Move-Item (Join-Path $stage "cli/PrintPilotProxy.Cli") (Join-Path $stage "cli/printpilotproxy") -Force

    if ($rid.StartsWith("linux")) {
        Copy-Item (Join-Path $rootDir "deploy/linux/install.sh") $stage
        Copy-Item (Join-Path $rootDir "deploy/linux/uninstall.sh") $stage
        Copy-Item (Join-Path $rootDir "deploy/linux/printpilotproxy.service") $stage
    } else {
        Copy-Item (Join-Path $rootDir "deploy/macos/install.sh") $stage
        Copy-Item (Join-Path $rootDir "deploy/macos/com.printpilotproxy.service.plist") $stage
    }
    New-Item (Join-Path $stage "docs") -ItemType Directory -Force | Out-Null
    Copy-Item (Join-Path $rootDir "docs/LINUX.md"), (Join-Path $rootDir "docs/CLI.md") (Join-Path $stage "docs")
    Copy-Item (Join-Path $rootDir "README.md"), (Join-Path $rootDir "LICENSE"), (Join-Path $rootDir "THIRD-PARTY-NOTICES.md") $stage

    # Shell scripts and units must not carry CRLF, whatever the checkout did.
    Get-ChildItem $stage -File | Where-Object { $_.Extension -in ".sh", ".service", ".plist" } | ForEach-Object {
        $text = [System.IO.File]::ReadAllText($_.FullName).Replace("`r`n", "`n")
        [System.IO.File]::WriteAllText($_.FullName, $text, [System.Text.UTF8Encoding]::new($false))
    }

    $archive = Join-Path $OutputDir "PrintPilotProxy-$Version-$rid.tar.gz"
    $file = [System.IO.File]::Create($archive)
    try {
        $gzip = [System.IO.Compression.GZipStream]::new($file, [System.IO.Compression.CompressionLevel]::Optimal)
        $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax, $false)
        try { Add-TarTree $writer $stage $package } finally { $writer.Dispose(); $gzip.Dispose() }
    } finally {
        $file.Dispose()
    }
    $hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLower()
    $hashes += "$hash  $(Split-Path -Leaf $archive)"
    Write-Host "    $archive" -ForegroundColor Green
}

$hashes | Out-File -FilePath (Join-Path $OutputDir "SHA256SUMS-unix.txt") -Encoding utf8
Remove-Item $stagingRoot -Recurse -Force
Write-Host "==> Unix packages complete." -ForegroundColor Green
