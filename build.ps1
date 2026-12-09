#Requires -Version 5.1
<#
.SYNOPSIS
    Builds spoofer.sys (x64).

.DESCRIPTION
    Two build paths are supported:

      1. Visual Studio + the "Windows Driver Kit" workload. The .vcxproj is
         built with MSBuild, exactly like from the IDE.

      2. The standalone WDK. The driver is compiled and linked with cl.exe and
         link.exe from the "Windows Driver Kit" NuGet package, which is
         downloaded and cached under %LOCALAPPDATA%\spoofer-wdk. This path
         needs no Visual Studio WDK integration, which makes it usable on a
         clean machine or in CI.

    The script picks the first path when the WDK is integrated into Visual
    Studio and falls back to the second one otherwise.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Configuration Debug
    .\build.ps1 -Sign -Clean
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$Sign,

    [switch]$Clean,

    # Version of the Microsoft.Windows.WDK.x64 NuGet package used by the
    # standalone build path.
    [string]$WdkVersion = '10.0.26100.6584'
)

$ErrorActionPreference = 'Stop'

$repo    = $PSScriptRoot
$source  = Join-Path $repo 'Source'
$build   = Join-Path $repo 'build'
$outDir  = Join-Path $build "x64\$Configuration"
$driver  = Join-Path $outDir 'spoofer.sys'

function Get-VsInstallPath {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) {
        return $null
    }
    return (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
}

function Get-InstalledWdk {
    $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
    $include = Join-Path $root 'Include'
    if (-not (Test-Path $include)) {
        return $null
    }

    $version = Get-ChildItem $include -Directory |
        Where-Object { Test-Path (Join-Path $_.FullName 'km\wdm.h') } |
        Sort-Object Name -Descending |
        Select-Object -First 1

    if (-not $version) {
        return $null
    }

    return [pscustomobject]@{
        Include = $version.FullName
        Library = Join-Path $root "Lib\$($version.Name)\km\x64"
    }
}

function Get-WdkToolset {
    param([string]$VsPath)

    $base = Join-Path $VsPath 'MSBuild\Microsoft\VC'
    if (-not (Test-Path $base)) {
        return $null
    }

    return (Get-ChildItem $base -Directory -Recurse -Filter 'WindowsKernelModeDriver10.0' -ErrorAction SilentlyContinue |
        Select-Object -First 1)
}

function Get-WdkPackage {
    param([string]$Version)

    $cache = Join-Path $env:LOCALAPPDATA "spoofer-wdk\$Version"
    $include = Join-Path $cache 'c\Include'
    if (Test-Path $include) {
        return $cache
    }

    Write-Host "Downloading the WDK NuGet package $Version (one time, ~110 MB)..." -ForegroundColor Cyan

    $url = "https://api.nuget.org/v3-flatcontainer/microsoft.windows.wdk.x64/$Version/microsoft.windows.wdk.x64.$Version.nupkg"
    $package = Join-Path $env:TEMP "microsoft.windows.wdk.x64.$Version.nupkg"
    $archive = "$package.zip"

    Invoke-WebRequest -Uri $url -OutFile $package -UseBasicParsing
    Copy-Item $package $archive -Force
    Expand-Archive -Path $archive -DestinationPath $cache -Force
    Remove-Item $archive -Force

    return $cache
}

function Invoke-MSBuild {
    param([string]$VsPath)

    $msbuild = Join-Path $VsPath 'MSBuild\Current\Bin\MSBuild.exe'
    if (-not (Test-Path $msbuild)) {
        $msbuild = Join-Path $VsPath 'MSBuild\Current\Bin\amd64\MSBuild.exe'
    }

    Write-Host "Building with MSBuild ($Configuration|x64)..." -ForegroundColor Cyan

    & $msbuild (Join-Path $source 'spoofer.vcxproj') `
        "/p:Configuration=$Configuration" `
        '/p:Platform=x64' `
        '/m' `
        '/v:minimal' `
        '/nologo'

    if ($LASTEXITCODE -ne 0) {
        throw "MSBuild failed with exit code $LASTEXITCODE."
    }
}

function Invoke-StandaloneBuild {
    param([string]$VsPath)

    $vcvars = Join-Path $VsPath 'VC\Auxiliary\Build\vcvars64.bat'
    if (-not (Test-Path $vcvars)) {
        throw "vcvars64.bat not found under $VsPath."
    }

    $wdk = Get-InstalledWdk
    if ($wdk) {
        $wdkInclude = $wdk.Include
        $wdkLibrary = $wdk.Library
    }
    else {
        $package = Get-WdkPackage -Version $WdkVersion
        $wdkVersionDir = Get-ChildItem (Join-Path $package 'c\Include') -Directory | Select-Object -First 1
        $wdkInclude = $wdkVersionDir.FullName
        $wdkLibrary = Join-Path $package "c\Lib\$($wdkVersionDir.Name)\km\x64"
    }

    $sdkVersion = Get-ChildItem (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Include') -Directory |
        Where-Object { Test-Path (Join-Path $_.FullName 'um\windows.h') } |
        Sort-Object Name -Descending |
        Select-Object -First 1

    if (-not $sdkVersion) {
        throw "No Windows SDK found under ${env:ProgramFiles(x86)}\Windows Kits\10\Include."
    }

    $sdkInclude = $sdkVersion.FullName
    $includes = @(
        (Join-Path $wdkInclude 'km'),
        (Join-Path $sdkInclude 'shared'),
        (Join-Path $sdkInclude 'um'),
        (Join-Path $sdkInclude 'ucrt')
    )

    $cflags = @(
        '/nologo', '/c', '/kernel', '/GS-', '/GR-', '/EHs-c-', '/Zc:wchar_t-',
        '/std:c++17', '/W4', '/WX-',
        '/D_WIN64', '/D_AMD64_', '/DAMD64',
        '/DNTDDI_VERSION=0x0A00000C', '/D_WIN32_WINNT=0x0A00', '/DWINVER=0x0A00'
    )

    if ($Configuration -eq 'Debug') {
        $cflags += @('/Od', '/Zi', '/DDBG=1', '/DSPOOF_TRACE=1')
        $ldebug = @('/DEBUG')
    }
    else {
        $cflags += @('/O2')
        $ldebug = @()
    }

    foreach ($include in $includes) {
        $cflags += "/I`"$include`""
    }

    $ldflags = @(
        '/nologo', '/DRIVER', '/SUBSYSTEM:NATIVE', '/ENTRY:DriverEntry',
        '/MACHINE:X64', '/NODEFAULTLIB', '/INCREMENTAL:NO', '/MANIFEST:NO'
    ) + $ldebug

    $libraries = @(
        (Join-Path $wdkLibrary 'ntoskrnl.lib'),
        (Join-Path $wdkLibrary 'hal.lib'),
        (Join-Path $wdkLibrary 'BufferOverflowK.lib')
    )

    $lines = @(
        '@echo off',
        'setlocal',
        "call `"$vcvars`" >nul",
        'if errorlevel 1 exit /b 1',
        "cd /d `"$outDir`"",
        ("cl " + ($cflags -join ' ') + " `"$source\hwid.cpp`" `"$source\serial_gen.cpp`""),
        'if errorlevel 1 exit /b 2',
        ("link " + ($ldflags -join ' ') + " /OUT:`"$driver`" hwid.obj serial_gen.obj " + (($libraries | ForEach-Object { "`"$_`"" }) -join ' ')),
        'if errorlevel 1 exit /b 3',
        'exit /b 0'
    )

    $script = Join-Path $outDir 'compile.cmd'
    $lines | Set-Content -Path $script -Encoding ASCII

    Write-Host "Building with the standalone WDK toolchain ($Configuration|x64)..." -ForegroundColor Cyan
    & cmd.exe /c $script

    if ($LASTEXITCODE -ne 0) {
        throw "Driver build failed with exit code $LASTEXITCODE (see $script)."
    }

    Remove-Item (Join-Path $outDir '*.obj') -Force -ErrorAction SilentlyContinue
}

function Invoke-Sign {
    param([string]$DriverPath)

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Signing requires an elevated PowerShell session."
    }

    $signtool = Get-ChildItem (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin') -Directory |
        ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
        Where-Object { Test-Path $_ } |
        Select-Object -Last 1

    if (-not $signtool) {
        throw "signtool.exe not found. Install the Windows SDK signing tools."
    }

    $subject = 'CN=Spoofer Test Driver'
    $certificate = Get-ChildItem Cert:\LocalMachine\My |
        Where-Object { $_.Subject -eq $subject } |
        Select-Object -First 1

    if (-not $certificate) {
        Write-Host "Creating a self-signed code signing certificate..." -ForegroundColor Cyan
        $certificate = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $subject `
            -CertStoreLocation Cert:\LocalMachine\My `
            -NotAfter (Get-Date).AddYears(3)
    }

    $cerPath = Join-Path $build 'spoofer-test.cer'
    Export-Certificate -Cert $certificate -FilePath $cerPath -Force | Out-Null
    Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null

    Write-Host "Signing $DriverPath..." -ForegroundColor Cyan
    & $signtool sign /fd SHA256 /sha1 $certificate.Thumbprint /s My $DriverPath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed with exit code $LASTEXITCODE."
    }
}

if ($Clean) {
    if (Test-Path $build) {
        Remove-Item $build -Recurse -Force
    }
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$vs = Get-VsInstallPath
if (-not $vs) {
    throw "Visual Studio with the C++ toolset was not found."
}

$installedWdk = Get-InstalledWdk
$toolset = Get-WdkToolset -VsPath $vs

if ($installedWdk -and $toolset) {
    Invoke-MSBuild -VsPath $vs
}
else {
    Invoke-StandaloneBuild -VsPath $vs
}

if (-not (Test-Path $driver)) {
    throw "Build finished but $driver does not exist."
}

$file = Get-Item $driver
Write-Host ("Built {0} ({1:N0} bytes)" -f $file.FullName, $file.Length) -ForegroundColor Green

if ($Sign) {
    Invoke-Sign -DriverPath $driver
    Write-Host "Driver signed. Enable test signing (bcdedit /set testsigning on) and reboot before loading it." -ForegroundColor Yellow
}
