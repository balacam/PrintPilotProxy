<#
.SYNOPSIS
Local pre-push verification: restore, Release build and tests of PrintPilotProxy.sln.

.DESCRIPTION
This repository has no CI, so this script is the gate before a push. It stops at the first failing step and exits
with a non-zero code. The solution is always named explicitly: the folder may also contain a .slnx, and a bare
`dotnet build` then fails with MSB1011. The solution build skips the WiX installer project, so this works on a fresh
clone and never writes into publish\ (released artifacts); deploy/pack.ps1 is the only path that does (docs/BUILD.md).

.PARAMETER SkipTests
Restore and build only.

.EXAMPLE
pwsh -File scripts/verify.ps1
#>
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'PrintPilotProxy.sln'

function Invoke-Step([string]$Name, [string[]]$Arguments) {
    Write-Host "==> $Name" -ForegroundColor Cyan
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        Write-Host "FAILED: $Name (exit code $LASTEXITCODE)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

Invoke-Step 'Restore' @('restore', $solution)
Invoke-Step 'Build (Release)' @('build', $solution, '--configuration', 'Release', '--no-restore')
if (-not $SkipTests) {
    Invoke-Step 'Test (Release)' @('test', $solution, '--configuration', 'Release', '--no-build')
}

Write-Host 'Verification passed.' -ForegroundColor Green
exit 0
