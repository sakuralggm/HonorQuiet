param([Parameter(Mandatory=$true)][string]$WorkDirectory)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts/version.ps1')
New-Item -ItemType Directory -Force -Path $WorkDirectory | Out-Null
$WorkDirectory = (Resolve-Path -LiteralPath $WorkDirectory).Path
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter *.cs | Select-Object -ExpandProperty FullName)
$sources += (Join-Path $PSScriptRoot 'tests\Tests.cs')
$sources += $versionSource
$exe = Join-Path $WorkDirectory 'HonorQuiet.Tests.exe'
& $compiler /nologo /utf8output /target:exe /main:Tests /platform:x64 /codepage:65001 /reference:System.Management.dll /reference:System.Web.Extensions.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll ('/out:' + $exe) @sources
if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
& $exe (Join-Path $WorkDirectory ([guid]::NewGuid().ToString('N')))
if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
