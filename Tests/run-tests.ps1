#Requires -Version 5.1
<#
    Builds and runs the user-mode test suite for the serial generator.

    The tests compile Source\serial_gen.cpp with the same compiler and warning
    level used by the driver, so they also catch portability mistakes.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$KeepObjects
)

$ErrorActionPreference = 'Stop'

$repo     = Split-Path -Parent $PSScriptRoot
$source   = Join-Path $repo 'Source'
$tests    = $PSScriptRoot
$buildDir = Join-Path $repo "build\tests\$Configuration"

function Get-VsInstallPath {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) {
        throw "vswhere.exe not found. Install Visual Studio with the Desktop development with C++ workload."
    }

    $path = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $path) {
        throw "No Visual Studio installation with the C++ toolset was found."
    }

    return $path
}

$vs = Get-VsInstallPath
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) {
    throw "vcvars64.bat not found under $vs."
}

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null

$extra = if ($Configuration -eq 'Debug') { '/D_DEBUG /MDd /Od /Zi' } else { '/O2 /MD' }

$command = @"
@echo off
call "$vcvars" >nul
if errorlevel 1 exit /b 1
cd /d "$buildDir"
cl /nologo /c /W4 /WX /EHsc /std:c++17 $extra "$source\serial_gen.cpp" "$tests\serial_gen_test.cpp" || exit /b 1
cl /nologo /EHsc /std:c++17 serial_gen.obj serial_gen_test.obj /Fe:serial_gen_test.exe /link /SUBSYSTEM:CONSOLE || exit /b 1
"@

$script = Join-Path $buildDir 'build-tests.cmd'
$command | Set-Content -Path $script -Encoding ASCII

Write-Host "Compiling tests ($Configuration)..." -ForegroundColor Cyan
& cmd.exe /c $script
if ($LASTEXITCODE -ne 0) {
    throw "Test build failed."
}

Write-Host "Running tests..." -ForegroundColor Cyan
& (Join-Path $buildDir 'serial_gen_test.exe')
$result = $LASTEXITCODE

if (-not $KeepObjects) {
    Remove-Item (Join-Path $buildDir '*.obj') -Force -ErrorAction SilentlyContinue
    Remove-Item $script -Force -ErrorAction SilentlyContinue
}

exit $result
