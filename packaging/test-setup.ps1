<#
.SYNOPSIS
  Installs, updates and uninstalls SysLense on a THROWAWAY machine, and checks that nothing is left behind (SPEC §11.3).
.DESCRIPTION
  For CI. It changes the machine: services, Program Files, ProgramData, a certificate. It refuses to run outside CI
  unless -ThrowawayMachine is given, and on a machine where SysLense is already installed.
#>
param(
    [Parameter(Mandatory)][string]$Setup,
    [switch]$ThrowawayMachine
)
$ErrorActionPreference = 'Stop'
if (-not $ThrowawayMachine -and $env:GITHUB_ACTIONS -ne 'true') { throw 'This installs and removes services. Run it on a throwaway machine with -ThrowawayMachine.' }

$services = 'SysLenseAgent', 'SysLenseServer'
$program = Join-Path $env:ProgramFiles 'SysLense'
$data = Join-Path $env:ProgramData 'SysLense'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\SysLense.lnk'
$log = Join-Path ([IO.Path]::GetTempPath()) 'syslense-setup.log'
if ((Get-Service $services -ErrorAction SilentlyContinue) -or (Test-Path $program) -or (Test-Path $data)) { throw 'SysLense is already on this machine.' }

function Assert([bool]$Condition, [string]$What) {
    if (-not $Condition) {
        if (Test-Path $log) { Get-Content $log | Select-Object -Last 60 | Out-Host }
        throw "FAILED: $What"
    }
    Write-Host "  ok  $What"
}
function Invoke-Silent([string]$File, [string[]]$More) {
    (Start-Process $File -ArgumentList (@('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"") + @($More | Where-Object { $_ })) -Wait -PassThru).ExitCode
}
function Get-Uninstaller {
    Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | Get-ItemProperty |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'SysLense' }
}
function Get-Footprint {
    @{
        Tasks    = @(Get-ScheduledTask | ForEach-Object { $_.TaskPath + $_.TaskName })
        Firewall = @(Get-NetFirewallRule | ForEach-Object { $_.Name })
        Certs    = @(Get-ChildItem Cert:\LocalMachine\My | ForEach-Object { $_.Thumbprint })
    }
}
function Get-AgentPort { (Get-Content (Join-Path $data 'agent.json') -Raw | ConvertFrom-Json).SysLense.Api.Port }
function Get-Url { ((Get-Content (Join-Path $program 'SysLense.url')) -match '^URL=') -replace '^URL=' }
function Test-Running {
    Assert (@(Get-Service $services | Where-Object Status -eq 'Running').Count -eq 2) 'both services run'
    $connected = $false
    foreach ($i in 1..30) {
        & (Join-Path $program 'App\syslense-server.exe') status | Out-Null
        if ($LASTEXITCODE -eq 0) { $connected = $true; break }
        Start-Sleep 2
    }
    Assert $connected 'the App reaches the Agent'
    $url = Get-Url
    Assert ((curl.exe -sk -o NUL -w '%{http_code}' "${url}healthz") -eq '200') "the web page answers on $url"
    $ids = @(Get-Process syslense-agent, syslense-server).Id
    $local = @('127.0.0.1', '::1', '0.0.0.0', '::') + @((Get-NetIPAddress).IPAddress)
    $mine = @(Get-NetTCPConnection | Where-Object { $_.OwningProcess -in $ids })
    $ports = (Get-AgentPort), ([uri]$url).Port
    $listen = @($mine | Where-Object { $_.RemotePort -eq 0 -and $_.LocalPort -in $ports })
    Assert (-not ($mine | Where-Object RemoteAddress -notin $local)) 'no connection to another machine'
    Assert ($listen.Count -eq 2 -and -not ($listen | Where-Object LocalAddress -ne '127.0.0.1')) 'both services listen on 127.0.0.1 only'
}

$before = Get-Footprint

Write-Host 'Install, while another program has port 7444'
$other = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 7444)
$other.Start()
Assert ((Invoke-Silent $Setup) -eq 0) 'Setup succeeds'
$other.Stop()
Assert ((Get-AgentPort) -eq 7445) 'the Agent took the next free port'
Test-Running
$url = Get-Url
Assert ((curl.exe -sk -o NUL -w '%{http_code}' $url) -eq '401') 'the web page refuses without a sign-in'
Assert ((curl.exe -sk --negotiate -u : -o NUL -w '%{http_code}' "${url}health-check") -eq '200') 'it lets an administrator in'
Assert (Test-Path $shortcut) 'the Start menu has a shortcut'
Assert ([bool](Get-Uninstaller)) 'SysLense is in the list of installed apps'
Assert (-not ((Get-Acl $data).Access | Where-Object { $_.IdentityReference -notmatch 'SYSTEM|Administrators' })) 'the data folder is for Administrators and SYSTEM only'

Write-Host 'Update'
'old' | Set-Content (Join-Path $program 'App\left-over.dll')
Assert ((Invoke-Silent $Setup) -eq 0) 'running Setup again succeeds'
Assert (-not (Test-Path (Join-Path $program 'App\left-over.dll'))) 'files of the old version are gone'
Assert ((Get-AgentPort) -eq 7445) 'the port is kept'
Start-Sleep 60
Test-Running

Write-Host 'Uninstall, keeping the data, and install again'
$uninstaller = (Get-Uninstaller).UninstallString.Trim('"')
Assert ((Invoke-Silent $uninstaller '/KEEPDATA') -eq 0) 'uninstall succeeds'
Assert ((Test-Path (Join-Path $data 'agent.json')) -and -not (Test-Path $program)) 'the program is gone and the data is kept'
Assert ((Invoke-Silent $Setup) -eq 0) 'Setup succeeds again'
Test-Running

Write-Host 'Uninstall'
Assert ((Invoke-Silent $uninstaller) -eq 0) 'uninstall succeeds'
Start-Sleep 3
Assert (-not (Get-Service $services -ErrorAction SilentlyContinue)) 'no services left'
Assert (-not (Get-Process syslense-agent, syslense-server -ErrorAction SilentlyContinue)) 'no processes left'
Assert (-not (Test-Path $program)) 'no program folder left'
Assert (-not (Test-Path $data)) 'no data folder left'
Assert (-not (Test-Path $shortcut)) 'no Start menu shortcut left'
Assert (-not (Get-Uninstaller)) 'not in the list of installed apps'
foreach ($source in 'syslense-agent', 'syslense-server') {
    Assert (-not (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$source")) "no event source $source left"
}
$after = Get-Footprint
foreach ($kind in 'Tasks', 'Firewall', 'Certs') {
    $new = @($after[$kind] | Where-Object { $_ -notin $before[$kind] -and ($kind -eq 'Certs' -or $_ -match 'syslense') })
    Assert ($new.Count -eq 0) "nothing of SysLense left in: $kind"
}
Write-Host 'All Setup checks passed.'
