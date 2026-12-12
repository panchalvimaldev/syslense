<#
.SYNOPSIS
  Builds the release zip: artifacts\syslense-<version>-win-x64.zip and its .sha256 file.
.DESCRIPTION
  Both programs are published self-contained, so the server needs no .NET installation. Nothing is extracted to a
  temporary folder at run time.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    # The .NET runtime shipped in the zip. Raise it with every .NET security release.
    [string]$RuntimeVersion = '10.0.16'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$name = "syslense-$Version-win-x64"
$stage = Join-Path $artifacts $name
$zip = Join-Path $artifacts "$name.zip"

Remove-Item $stage, $zip, "$zip.sha256" -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage | Out-Null

foreach ($p in @(@{ Project = 'SysLense.Agent'; Folder = 'Agent' }, @{ Project = 'SysLense.Server'; Folder = 'App' })) {
    dotnet publish (Join-Path $root "src\$($p.Project)") -c Release -r win-x64 --self-contained true `
        -p:Version=$Version -p:RuntimeFrameworkVersion=$RuntimeVersion -p:DebugType=none `
        -p:PublishReferencesDocumentationFiles=false -p:SatelliteResourceLanguages=en `
        -o (Join-Path $stage $p.Folder)
    if ($LASTEXITCODE -ne 0) { throw "Publishing $($p.Project) failed." }
}

Copy-Item (Join-Path $PSScriptRoot 'syslense.cmd') $stage
foreach ($file in 'README.md', 'LICENSE', 'SECURITY.md', 'THIRD-PARTY-NOTICES.md') { Copy-Item (Join-Path $root $file) $stage }

Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$hash  $name.zip`n")
'{0} ({1:N0} MB), SHA-256 {2}' -f $zip, ((Get-Item $zip).Length / 1MB), $hash
