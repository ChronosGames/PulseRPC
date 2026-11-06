$ErrorActionPreference = 'Stop'
if (!('P1HostTimes' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class P1HostTimes {
    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
'@
}
function Read-HostSample {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $processes = @{}
    foreach ($process in Get-CimInstance Win32_PerfRawData_PerfProc_Process) {
        if ($process.IDProcess -eq 0) { continue }
        $processes[[int]$process.IDProcess] = @{
            name = $process.Name -replace '#\d+$', ''
            cpu = [ulong]$process.PercentProcessorTime
            timestamp = [ulong]$process.Timestamp_Sys100NS
            start = [ulong]$process.ElapsedTime
        }
    }
    [ulong]$idle = 0; [ulong]$kernel = 0; [ulong]$user = 0
    if (![P1HostTimes]::GetSystemTimes([ref]$idle, [ref]$kernel, [ref]$user)) {
        throw 'System CPU counters unavailable'
    }
    $watch.Stop()
    @{
        utc = [DateTimeOffset]::UtcNow
        timestamp = [Diagnostics.Stopwatch]::GetTimestamp()
        idle = $idle; kernel = $kernel; user = $user
        processes = $processes
        readerMilliseconds = $watch.Elapsed.TotalMilliseconds
    }
}
function Write-HostDelta($previous, $current, [string]$path, [int]$benchmarkId = 0) {
    $seconds = ($current.timestamp - $previous.timestamp) / [double][Diagnostics.Stopwatch]::Frequency
    $totalTicks = $current.kernel - $previous.kernel + $current.user - $previous.user
    $busyTicks = $totalTicks - ($current.idle - $previous.idle)
    $newProcesses = [Collections.Generic.List[object]]::new()
    $loads = @(foreach ($id in $current.processes.Keys) {
        $now = $current.processes[$id]
        if (!$previous.processes.ContainsKey($id) -or $previous.processes[$id].start -ne $now.start) {
            $newProcesses.Add([pscustomobject]@{id = $id; name = $now.name})
            continue
        }
        $old = $previous.processes[$id]
        $duration = $now.timestamp - $old.timestamp
        if ($duration -gt 0 -and $now.cpu -ge $old.cpu) {
            [pscustomobject]@{id = $id; name = $now.name; cores = ($now.cpu - $old.cpu) / [double]$duration}
        }
    })
    $measured = [double]($loads | Measure-Object cores -Sum).Sum
    [ordered]@{
        utc = $current.utc.ToString('o'); seconds = $seconds
        hostCpuPercent = 100 * $busyTicks / [double]$totalTicks
        benchmarkId = $benchmarkId
        benchmarkCores = ($loads | Where-Object id -eq $benchmarkId | Select-Object -First 1).cores
        backgroundTop = @($loads | Where-Object id -ne $benchmarkId | Sort-Object cores -Descending | Select-Object -First 10)
        cpuSource = 'Win32_PerfRawData_PerfProc_Process; excludes Idle/_Total; identity includes process start counter'
        sampledProcesses = $current.processes.Count
        measuredProcessCores = $measured
        unattributedCores = $busyTicks / 1e7 / $seconds - $measured
        newProcesses = @($newProcesses.ToArray())
        readerMilliseconds = $current.readerMilliseconds
    } | ConvertTo-Json -Depth 5 -Compress | Add-Content -LiteralPath $path -Encoding utf8
}
