param([string]$PayloadDirectory,[string]$OutputDirectory=(Join-Path $PSScriptRoot 'out'))
$ErrorActionPreference='Stop'
if(-not $PayloadDirectory){throw 'Pass the payload directory extracted from the matching release ZIP.'}
$payload=[IO.Path]::GetFullPath($PayloadDirectory)
$manifest=Join-Path $payload 'manifest.json'
$hash=(Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToLowerInvariant()
$version=(Get-Content -LiteralPath $manifest -Raw|ConvertFrom-Json).Version
if($version -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+(-[a-z0-9.]+)?$'){throw 'Invalid version'}
New-Item -ItemType Directory -Path $OutputDirectory -Force|Out-Null
$info=Join-Path $OutputDirectory 'BuildInfo.cs'
[IO.File]::WriteAllText($info,('namespace TwmlChinese { internal static class BuildInfo { internal const string Version="'+$version+'"; internal const string ManifestSha256="'+$hash+'"; } }'),[Text.UTF8Encoding]::new($false))
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:winexe /optimize+ /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll ("/out:"+(Join-Path $OutputDirectory 'This_Way_Madness_Lies_CN.exe')) (Join-Path $PSScriptRoot 'Installer.cs') $info
if($LASTEXITCODE){throw 'Compiler failed'}
Copy-Item -LiteralPath $payload -Destination (Join-Path $OutputDirectory 'payload') -Recurse
Write-Output 'Installer rebuilt. This does not rebuild localization deltas; use the matching published payload.'
