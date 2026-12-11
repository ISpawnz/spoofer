#Requires -Version 5.1
<#
.SYNOPSIS
    Compila a interface gráfica (Ui\SpooferGui.exe).

.DESCRIPTION
    Publica um executável único, dependente do runtime .NET 10 para desktop,
    em build\ui. O app exige elevação (manifesto requireAdministrator) e
    procura o spoofer.sys em build\x64\{Release,Debug}.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $PSScriptRoot 'SpooferGui.csproj'
$output = Join-Path $repo 'build\ui'

$arguments = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', 'win-x64',
    '-o', $output,
    '-p:PublishSingleFile=true',
    '-p:DebugType=none'
)

if ($SelfContained) {
    $arguments += @('--self-contained', 'true', '-p:IncludeNativeLibrariesForSelfExtract=true')
}
else {
    $arguments += @('--self-contained', 'false')
}

Write-Host "Publicando interface ($Configuration)..." -ForegroundColor Cyan
& dotnet @arguments

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish falhou com código $LASTEXITCODE."
}

$exe = Join-Path $output 'SpooferGui.exe'
if (-not (Test-Path $exe)) {
    throw "Publicação concluída, mas $exe não existe."
}

$file = Get-Item $exe
Write-Host ("Pronto: {0} ({1:N0} bytes)" -f $file.FullName, $file.Length) -ForegroundColor Green
