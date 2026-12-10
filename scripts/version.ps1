$version = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../VERSION') -Raw).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'VERSION must contain major.minor.patch.' }
$buildDirectory = Join-Path $PSScriptRoot '../build'
New-Item -ItemType Directory -Force -Path $buildDirectory | Out-Null
$versionSource = Join-Path $buildDirectory 'VersionInfo.g.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("HonorQuiet")]
[assembly: AssemblyProduct("HonorQuiet")]
[assembly: AssemblyVersion("$version.0")]
[assembly: AssemblyFileVersion("$version.0")]
[assembly: AssemblyInformationalVersion("$version")]
"@ | Set-Content -LiteralPath $versionSource -Encoding UTF8
