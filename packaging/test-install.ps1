<#
.SYNOPSIS
  Installs, updates and uninstalls a release zip on a THROWAWAY machine, and checks that nothing is left behind (SPEC §11.3).
.DESCRIPTION
  It changes the machine: services, Program Files, ProgramData, a certificate. It refuses to run outside CI unless
  -ThrowawayMachine is given, and on a machine where SysLense is already installed.
#>
param(
    [Parameter(Mandatory)][string]$Zip,
    [switch]$ThrowawayMachine
)
$ErrorActionPreference = 'Stop'
if (-not $ThrowawayMachine -and $env:GITHUB_ACTIONS -ne 'true') { throw 'This installs and removes services. Run it on a throwaway machine with -ThrowawayMachine.' }

$services = 'SysLenseAgent', 'SysLenseServer'
$program = Join-Path $env:ProgramFiles 'SysLense'
$data = Join-Path $env:ProgramData 'SysLense'
$work = Join-Path ([IO.Path]::GetTempPath()) ('syslense-install-' + [Guid]::NewGuid().ToString('N'))
if ((Get-Service $services -ErrorAction SilentlyContinue) -or (Test-Path $program) -or (Test-Path $data)) { throw 'SysLense is already on this machine.' }

function Assert([bool]$Condition, [string]$What) {
    if (-not $Condition) { throw "FAILED: $What" }
    Write-Host "  ok  $What"
}
function Invoke-SysLense([string]$Folder, [string[]]$Arguments) {
    Write-Host "> syslense $Arguments"
    & (Join-Path $Folder 'syslense.cmd') @Arguments | Out-Host
    $LASTEXITCODE
}
function Get-Footprint {
    @{
        Tasks    = @(Get-ScheduledTask | ForEach-Object { $_.TaskPath + $_.TaskName })
        Firewall = @(Get-NetFirewallRule | ForEach-Object { $_.Name })
        Certs    = @(Get-ChildItem Cert:\LocalMachine\My | ForEach-Object { $_.Thumbprint })
    }
}
function Test-NoOutbound {
    $ids = @(Get-Process syslense-agent, syslense-server).Id
    $local = @('127.0.0.1', '::1', '0.0.0.0', '::') + @((Get-NetIPAddress).IPAddress)
    $out = @(Get-NetTCPConnection | Where-Object { $_.OwningProcess -in $ids -and $_.RemoteAddress -notin $local })
    $listen = @(Get-NetTCPConnection | Where-Object { $_.OwningProcess -in $ids -and $_.RemotePort -eq 0 -and $_.LocalPort -in 7443, 7444, 7555 })
    Assert ($out.Count -eq 0) 'no connection to another machine'
    Assert ($listen.Count -eq 2 -and -not ($listen | Where-Object LocalAddress -ne '127.0.0.1')) 'both services listen on 127.0.0.1 only'
}
function Wait-Connected([string]$Folder) {
    foreach ($i in 1..30) {
        & (Join-Path $Folder 'App\syslense-server.exe') status | Out-Null
        if ($LASTEXITCODE -eq 0) { return $true }
        Start-Sleep 2
    }
    $false
}

$before = Get-Footprint
Expand-Archive $Zip $work

Write-Host 'Install'
Assert ((Invoke-SysLense $work 'install', '--port', '7555') -eq 0) 'install succeeds'
Assert (@(Get-Service $services | Where-Object Status -eq 'Running').Count -eq 2) 'both services run'
Assert (Wait-Connected $program) 'the App reaches the Agent'
Assert ((Invoke-SysLense $program 'status') -eq 0) 'status succeeds'
Assert ((curl.exe -sk -o NUL -w '%{http_code}' https://127.0.0.1:7443/healthz) -eq '200') 'the web page answers'
Assert ((curl.exe -sk -o NUL -w '%{http_code}' https://127.0.0.1:7443/) -eq '401') 'it refuses without a sign-in'
Assert ((curl.exe -sk --negotiate -u : -o NUL -w '%{http_code}' https://127.0.0.1:7443/health-check) -eq '200') 'it lets an administrator in'
$users = (Get-Acl $data).Access | Where-Object { $_.IdentityReference -notmatch 'SYSTEM|Administrators' }
Assert (-not $users) 'the data folder is for Administrators and SYSTEM only'
Test-NoOutbound

Write-Host 'Update'
Assert ((Invoke-SysLense $work 'install') -eq 0) 'installing again succeeds'
Assert ((Get-Content (Join-Path $data 'agent.json') -Raw | ConvertFrom-Json).SysLense.Api.Port -eq 7555) 'the port is kept'
Assert (Wait-Connected $program) 'the App reaches the Agent again'
Start-Sleep 90
Test-NoOutbound

Write-Host 'Uninstall'
Assert ((Invoke-SysLense $program 'uninstall', '--yes') -eq 0) 'uninstall succeeds'
Start-Sleep 3
Assert (-not (Get-Service $services -ErrorAction SilentlyContinue)) 'no services left'
Assert (-not (Get-Process syslense-agent, syslense-server -ErrorAction SilentlyContinue)) 'no processes left'
Assert (-not (Test-Path $program)) 'no program folder left'
Assert (-not (Test-Path $data)) 'no data folder left'
foreach ($source in 'syslense-agent', 'syslense-server') {
    Assert (-not (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$source")) "no event source $source left"
}
$after = Get-Footprint
foreach ($kind in 'Tasks', 'Firewall', 'Certs') {
    $new = @($after[$kind] | Where-Object { $_ -notin $before[$kind] -and ($kind -eq 'Certs' -or $_ -match 'syslense') })
    Assert ($new.Count -eq 0) "nothing of SysLense left in: $kind"
}
Remove-Item $work -Recurse -Force
Write-Host 'All install checks passed.'
