param([string]$BuildOutputDirectory = (Join-Path $PSScriptRoot 'build'))
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1') -OutputDirectory $BuildOutputDirectory
$version = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
$package = Join-Path $PSScriptRoot "dist/HonorQuiet-M1050-v$version"
if (Test-Path -LiteralPath $package) { throw "Package staging directory already exists: $package. Use a clean dist directory." }
New-Item -ItemType Directory -Force -Path $package | Out-Null
foreach ($file in @("HonorQuiet-v$version.exe", "HonorQuiet-v$version.exe.config")) {
    Copy-Item -LiteralPath (Join-Path $BuildOutputDirectory $file) -Destination $package
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '使用说明.txt') -Destination $package
@"
@echo off
start "" "%~dp0HonorQuiet-v$version.exe"
"@ | Set-Content -LiteralPath (Join-Path $package 'Start.cmd') -Encoding ASCII
$zip = "$package.zip"
Compress-Archive -LiteralPath $package -DestinationPath $zip
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $zip)" | Set-Content -LiteralPath ($zip + '.sha256') -Encoding ASCII
Write-Host "Packaged $zip (without personal settings, sessions or backups)."
