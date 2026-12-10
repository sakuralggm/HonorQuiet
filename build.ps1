param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'build'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts/version.ps1')
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$buildDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter *.cs | Select-Object -ExpandProperty FullName)
$sources += $versionSource
$binaryPath = Join-Path $buildDirectory "HonorQuiet-v$version.exe"
$arguments = @('/nologo', '/utf8output', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001', '/reference:System.Management.dll', '/reference:System.Web.Extensions.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', ('/win32manifest:' + (Join-Path $PSScriptRoot 'app.manifest')), ('/win32icon:' + (Join-Path $PSScriptRoot 'assets/HonorQuiet.ico')), ('/resource:' + (Join-Path $PSScriptRoot 'assets/HonorQuiet.ico') + ',HonorQuiet.Icon'), ('/out:' + $binaryPath)) + $sources
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'app.config') -Destination ($binaryPath + '.config') -Force
Write-Host "Built $binaryPath. No hardware calls were made."
