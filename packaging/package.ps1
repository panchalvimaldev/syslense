<#
.SYNOPSIS
  Builds the installer: artifacts\SysLense-Setup-<version>.exe and its .sha256 file.
.DESCRIPTION
  For developers and CI; users run the installer. Both programs are published self-contained, so the server needs no
  .NET installation. The Inno Setup compiler comes from a pinned NuGet package and is not installed.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    # The .NET runtime shipped in the installer. Raise it with every .NET security release.
    [string]$RuntimeVersion = '10.0.16'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$innoVersion = '6.7.3'
$innoSha256 = 'f780898e402ff80612cc8d9fcb8c6e02932bd1cb4c900ffdaa31f9341cfb49f4'

$root = Split-Path $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$stage = Join-Path $artifacts 'stage'
$setup = Join-Path $artifacts "SysLense-Setup-$Version.exe"
$inno = Join-Path $artifacts "inno-$innoVersion"
foreach ($old in $stage, $setup, "$setup.sha256") { if (Test-Path $old) { Remove-Item $old -Recurse -Force } }
New-Item -ItemType Directory -Force $stage | Out-Null

foreach ($p in @(@{ Project = 'SysLense.Agent'; Folder = 'Agent' }, @{ Project = 'SysLense.Server'; Folder = 'App' })) {
    dotnet publish (Join-Path $root "src\$($p.Project)") -c Release -r win-x64 --self-contained true `
        -p:Version=$Version -p:RuntimeFrameworkVersion=$RuntimeVersion -p:DebugType=none `
        -p:PublishReferencesDocumentationFiles=false -p:SatelliteResourceLanguages=en `
        -o (Join-Path $stage $p.Folder)
    if ($LASTEXITCODE -ne 0) { throw "Publishing $($p.Project) failed." }
}
foreach ($file in 'LICENSE', 'THIRD-PARTY-NOTICES.md') { Copy-Item (Join-Path $root $file) $stage }

if (-not (Test-Path (Join-Path $inno 'tools\ISCC.exe'))) {
    $package = Join-Path $artifacts "inno-$innoVersion.zip"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/tools.innosetup/$innoVersion/tools.innosetup.$innoVersion.nupkg" -OutFile $package -UseBasicParsing
    if ((Get-FileHash $package -Algorithm SHA256).Hash -ne $innoSha256) { throw 'The Inno Setup package is not the expected one.' }
    Expand-Archive $package $inno -Force
}
& (Join-Path $inno 'tools\ISCC.exe') /Q "/DVersion=$Version" "/DNumericVersion=$(($Version -split '-')[0])" "/DStage=$stage" "/DOutput=$artifacts" (Join-Path $PSScriptRoot 'SysLense.iss')
if ($LASTEXITCODE -ne 0) { throw 'Building the installer failed.' }

$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$setup.sha256", "$hash  $(Split-Path $setup -Leaf)`n")
'{0} ({1:N0} MB), SHA-256 {2}' -f $setup, ((Get-Item $setup).Length / 1MB), $hash
