#Requires -Version 5.1
<#
.SYNOPSIS
    Installs, starts, stops or removes the spoofer kernel service.

.DESCRIPTION
    The driver is a legacy (non-PnP) kernel service, so it is registered
    directly with the service control manager -- no INF file and no device
    node are involved.

    The driver must be signed with a certificate the machine trusts, or loaded
    with test signing enabled:

        bcdedit /set testsigning on
        (reboot, Secure Boot must be off)

    build.ps1 -Sign creates a self-signed code signing certificate, trusts it
    on this machine and signs the .sys file.

.EXAMPLE
    .\install.ps1 -Action Install
    .\install.ps1 -Action Status
    .\install.ps1 -Action Uninstall
#>
[CmdletBinding()]
param(
    [ValidateSet('Install', 'Start', 'Stop', 'Uninstall', 'Status')]
    [string]$Action = 'Status',

    [string]$DriverPath,

    [string]$ServiceName = 'spoofer'
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot

if (-not $DriverPath) {
    $candidates = @(
        (Join-Path $repo 'build\x64\Release\spoofer.sys'),
        (Join-Path $repo 'build\x64\Debug\spoofer.sys')
    )
    $DriverPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

function Test-Admin {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Show-Configuration {
    $bootLine = (& bcdedit /enum '{current}' 2>$null) | Select-String -Pattern 'testsigning'
    if ($bootLine) {
        Write-Host "boot configuration: $($bootLine.Line.Trim())"
    }
    else {
        Write-Host "boot configuration: testsigning not set"
    }

    try {
        $secureBoot = Confirm-SecureBootUEFI -ErrorAction Stop
        Write-Host "secure boot: $secureBoot"
        if ($secureBoot) {
            Write-Host "Secure Boot is on: the driver can only load if it is signed with a key the firmware trusts." -ForegroundColor Yellow
        }
    }
    catch {
        Write-Host "secure boot: not available (legacy BIOS)"
    }
}

switch ($Action) {
    'Status' {
        Write-Host "Service: $ServiceName"
        & sc.exe query $ServiceName
        if ($LASTEXITCODE -ne 0) {
            Write-Host "The service is not installed." -ForegroundColor Yellow
        }

        if ($DriverPath -and (Test-Path $DriverPath)) {
            $signature = Get-AuthenticodeSignature $DriverPath
            Write-Host ""
            Write-Host "Driver: $DriverPath"
            Write-Host "Signature: $($signature.Status)"
            if ($signature.SignerCertificate) {
                Write-Host "Signed by: $($signature.SignerCertificate.Subject)"
            }
        }
        else {
            Write-Host "No built driver found -- run build.ps1 first." -ForegroundColor Yellow
        }

        Write-Host ""
        Show-Configuration
        break
    }

    'Install' {
        if (-not (Test-Admin)) {
            throw "Installing a kernel driver requires an elevated PowerShell session."
        }
        if (-not $DriverPath -or -not (Test-Path $DriverPath)) {
            throw "Driver not found. Run build.ps1 first, or pass -DriverPath."
        }

        $signature = Get-AuthenticodeSignature $DriverPath
        Write-Host "Driver signature: $($signature.Status)"
        if ($signature.Status -ne 'Valid') {
            Write-Warning "The driver is not signed by a trusted certificate. Enable test signing (bcdedit /set testsigning on) and reboot, or run build.ps1 -Sign."
        }

        Show-Configuration
        Write-Host ""

        & sc.exe stop $ServiceName 2>$null | Out-Null
        & sc.exe delete $ServiceName 2>$null | Out-Null

        Write-Host "Creating service '$ServiceName' -> $DriverPath"
        & sc.exe create $ServiceName 'type=' 'kernel' 'start=' 'demand' "binPath= $DriverPath" 'DisplayName=' 'Storage Serial Spoofer'
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe create failed with exit code $LASTEXITCODE."
        }

        Write-Host "Starting service..."
        & sc.exe start $ServiceName
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe start failed with exit code $LASTEXITCODE. Check the signature and test signing configuration."
        }

        Write-Host "Loaded. Verify with Tools\DeviceIdProbe.ps1." -ForegroundColor Green
        break
    }

    'Start' {
        if (-not (Test-Admin)) {
            throw "Starting a kernel driver requires an elevated PowerShell session."
        }
        & sc.exe start $ServiceName
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe start failed with exit code $LASTEXITCODE."
        }
        break
    }

    'Stop' {
        if (-not (Test-Admin)) {
            throw "Stopping a kernel driver requires an elevated PowerShell session."
        }
        & sc.exe stop $ServiceName
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe stop failed with exit code $LASTEXITCODE."
        }
        break
    }

    'Uninstall' {
        if (-not (Test-Admin)) {
            throw "Removing a kernel driver requires an elevated PowerShell session."
        }
        & sc.exe stop $ServiceName 2>$null | Out-Null
        & sc.exe delete $ServiceName
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe delete failed with exit code $LASTEXITCODE."
        }
        Write-Host "Service '$ServiceName' removed. Reboot to make sure the driver is unloaded." -ForegroundColor Green
        break
    }
}
