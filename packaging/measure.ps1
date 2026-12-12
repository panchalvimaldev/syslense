<#
.SYNOPSIS
  Records the CPU, memory and network connections of the SysLense services, for the 7-day test on a real server.
.DESCRIPTION
  Read-only. Takes one sample a minute into a CSV file and prints a summary at the end, or at any time with
  -SummaryOnly. Run it elevated, so it can read the connections of the services.
#>
param(
    [double]$Hours = 168,
    [string]$Csv = (Join-Path (Get-Location) 'syslense-footprint.csv'),
    [switch]$SummaryOnly
)
$ErrorActionPreference = 'Stop'
$names = 'syslense-agent', 'syslense-server'

if (-not $SummaryOnly) {
    $cpus = [Environment]::ProcessorCount
    $last = @{}
    $end = (Get-Date).AddHours($Hours)
    while ((Get-Date) -lt $end) {
        $local = @('127.0.0.1', '::1', '0.0.0.0', '::') + @((Get-NetIPAddress).IPAddress)
        foreach ($p in @(Get-Process $names -ErrorAction SilentlyContinue)) {
            $now = Get-Date
            $cpu = $p.TotalProcessorTime.TotalSeconds
            $previous = $last[$p.Id]
            $last[$p.Id] = @{ Time = $now; Cpu = $cpu }
            if (-not $previous) { continue }
            $remote = @(Get-NetTCPConnection -OwningProcess $p.Id -ErrorAction SilentlyContinue | Where-Object { $_.RemoteAddress -notin $local })
            [pscustomobject]@{
                TimeUtc      = $now.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
                Process      = $p.ProcessName
                CpuPct       = [math]::Round(100 * ($cpu - $previous.Cpu) / ($now - $previous.Time).TotalSeconds / $cpus, 3).ToString([cultureinfo]::InvariantCulture)
                WorkingSetMb = [math]::Round($p.WorkingSet64 / 1MB)
                Outbound     = ($remote | ForEach-Object { "$($_.RemoteAddress):$($_.RemotePort)" }) -join ' '
            } | Export-Csv $Csv -Append -NoTypeInformation
        }
        Start-Sleep 60
    }
}

Import-Csv $Csv | Group-Object Process | ForEach-Object {
    $cpu = $_.Group | ForEach-Object { [double]::Parse($_.CpuPct, [cultureinfo]::InvariantCulture) } | Measure-Object -Average -Maximum
    $ram = $_.Group | ForEach-Object { [double]$_.WorkingSetMb } | Measure-Object -Average -Maximum
    [pscustomobject]@{
        Process         = $_.Name
        Samples         = $_.Count
        CpuAvgPct       = [math]::Round($cpu.Average, 2)
        CpuMaxPct       = [math]::Round($cpu.Maximum, 2)
        MemoryAvgMb     = [math]::Round($ram.Average)
        MemoryMaxMb     = [math]::Round($ram.Maximum)
        OutboundSamples = @($_.Group | Where-Object Outbound).Count
    }
} | Format-Table -AutoSize
