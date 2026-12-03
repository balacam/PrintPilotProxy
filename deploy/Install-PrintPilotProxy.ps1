<#
.SYNOPSIS
Installs PrintPilotProxy from an extracted release ZIP (the version is the one the ZIP was built with)

.DESCRIPTION
This script copies the compiled binaries to Program Files, creates the ProgramData configuration directory,
installs the background Windows Service, and creates a Start Menu shortcut for the management application.

.NOTES
Requires Administrator Privileges.
#>

# Requires Run as Administrator
if (!([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Warning "Please run this script as Administrator."
    Pause
    Exit
}

$InstallDir = "C:\Program Files\PrintPilotProxy"
$DataDir = "C:\ProgramData\PrintPilotProxy"
$ServiceName = "PrintPilotProxy"

Write-Host "Installing PrintPilotProxy..." -ForegroundColor Cyan

# 1. Stop existing service if upgrading
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    Write-Host "Stopping existing PrintPilotProxy service..."
    Stop-Service -Name $ServiceName -Force
    Start-Sleep -Seconds 2
}

# 2. Create directories
Write-Host "Creating directories..."
if (!(Test-Path $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
if (!(Test-Path $DataDir)) { New-Item -ItemType Directory -Path $DataDir -Force | Out-Null }

Write-Host "Configuring folder permissions for $DataDir..."
try {
    # Least privilege: SYSTEM and Administrators own the data folder. Standard users may only read it, and may
    # write only to the logs folder (the management app writes its diagnostic log there). config.json and the
    # backups folder hold the protected upstream password and stay private to SYSTEM/Administrators.
    $LogsDir = Join-Path $DataDir "logs"
    if (!(Test-Path $LogsDir)) { New-Item -ItemType Directory -Path $LogsDir -Force | Out-Null }
    icacls $DataDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX" /Q | Out-Null
    icacls $LogsDir /grant "*S-1-5-32-545:(OI)(CI)M" /Q | Out-Null
    foreach ($Private in @((Join-Path $DataDir "config.json"), (Join-Path $DataDir "backups"))) {
        if (Test-Path $Private) {
            icacls $Private /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /Q | Out-Null
        }
    }
} catch {
    Write-Warning "Could not update folder ACLs on $DataDir."
}

# 3. Copy binaries (Assumes this script is run from the extracted release ZIP)
$BinDir = Join-Path $PSScriptRoot "bin"
if (Test-Path $BinDir) {
    $SourcePath = $BinDir
} else {
    $SourcePath = $PSScriptRoot
}

if ((Test-Path (Join-Path $SourcePath "Service")) -or (Test-Path (Join-Path $SourcePath "App"))) {
    Write-Host "Copying binaries to $InstallDir..."
    if (Test-Path (Join-Path $SourcePath "App")) { Copy-Item -Path "$SourcePath\App\*" -Destination $InstallDir -Force -ErrorAction SilentlyContinue }
    if (Test-Path (Join-Path $SourcePath "Service")) { Copy-Item -Path "$SourcePath\Service\*" -Destination $InstallDir -Force -ErrorAction SilentlyContinue }
    if (Test-Path (Join-Path $SourcePath "Cli")) { Copy-Item -Path "$SourcePath\Cli\*" -Destination $InstallDir -Force -ErrorAction SilentlyContinue }
} else {
    Write-Warning "Could not find binary directories (App, Service, Cli) next to installer script. Make sure you extracted the ZIP completely."
}

# 4. Install Windows Service
Write-Host "Configuring Windows Service..."
$ServiceExe = Join-Path $InstallDir "PrintPilotProxy.Service.exe"
if (Test-Path $ServiceExe) {
    if (!$service) {
        # Create service
        sc.exe create $ServiceName binPath= "`"$ServiceExe`"" DisplayName= "PrintPilotProxy Forward Proxy Service" start= auto
        
        # Configure recovery (restart on failure)
        sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000
    }

    Write-Host "Configuring Windows Firewall..."
    # The same two rules, under the same names, that the service manages itself (ManagedFirewallRules): inbound TCP on
    # the proxy port and inbound UDP 37421 for discovery, for the service executable, every profile. They only bridge
    # the time until the service applies its configuration, which replaces both by name (netsh deletes every rule with
    # a name) and narrows the remote addresses to the allow list. Deleting first also removes the all-protocol rules of
    # 1.0.2 and earlier, including the one for PrintPilotProxy.App.exe, which never accepts network connections.
    netsh advfirewall firewall delete rule name="PrintPilotProxy" 2>$null
    netsh advfirewall firewall delete rule name="PrintPilotProxy Discovery (UDP-In)" 2>$null

    # An upgrade keeps config.json, so its listener port wins over the default.
    $ProxyPort = 3128
    $ConfigFile = Join-Path $DataDir "config.json"
    if (Test-Path $ConfigFile) {
        try {
            $configuredPort = (Get-Content $ConfigFile -Raw | ConvertFrom-Json).listener.port
            if ($configuredPort -is [int] -or $configuredPort -is [long]) {
                if ($configuredPort -ge 1 -and $configuredPort -le 65535) { $ProxyPort = [int]$configuredPort }
            }
        } catch {
            Write-Warning "Could not read the listener port from $ConfigFile; using $ProxyPort until the service applies its own rule."
        }
    }

    netsh advfirewall firewall add rule name="PrintPilotProxy" dir=in action=allow program="`"$ServiceExe`"" protocol=TCP localport=$ProxyPort profile=any
    netsh advfirewall firewall add rule name="PrintPilotProxy Discovery (UDP-In)" dir=in action=allow program="`"$ServiceExe`"" protocol=UDP localport=37421 profile=any

    # Start the service
    Write-Host "Starting PrintPilotProxy service..."
    Start-Service -Name $ServiceName
}

# 5. Create Start Menu Shortcut
Write-Host "Creating Start Menu shortcut..."
$StartMenuPath = [Environment]::GetFolderPath('CommonStartMenu')
$ShortcutPath = Join-Path $StartMenuPath "Programs\PrintPilotProxy.lnk"
$WshShell = New-Object -comObject WScript.Shell
$Shortcut = $WshShell.CreateShortcut($ShortcutPath)
$Shortcut.TargetPath = Join-Path $InstallDir "PrintPilotProxy.App.exe"
$Shortcut.WorkingDirectory = $InstallDir
$Shortcut.Description = "PrintPilotProxy Management Application"
$Shortcut.Save()

Write-Host ""
Write-Host "PrintPilotProxy installed successfully!" -ForegroundColor Green
Write-Host "You can now open 'PrintPilotProxy' from the Start Menu to configure allowed clients." -ForegroundColor Yellow
Write-Host ""
Pause
