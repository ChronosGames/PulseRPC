param([Parameter(Mandatory = $true)][string[]]$Paths)

$ErrorActionPreference = 'Stop'
foreach ($path in $Paths) {
    $item = Get-Item -LiteralPath $path
    $files = if ($item.PSIsContainer) {
        @(Get-ChildItem -LiteralPath $item.FullName -Filter '*.summary.json' | Sort-Object Name)
    } else { @($item) }
    if ($files.Count -eq 0) { throw "No soak summaries found in $path" }
    foreach ($file in $files) {
        $report = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        $activeSeconds = 0.0
        foreach ($phase in @('baseline', 'fault', 'recovery')) {
            $activeSeconds += [double]$report.phaseDurationSeconds.$phase
        }
        if ($activeSeconds -le 0) { throw "Missing active phase durations in $($file.FullName)" }
        $successCount = [long]0
        $latency = @(foreach ($group in $report.traffic) {
            if ($group.phase -notin @('baseline', 'fault', 'recovery', 'transition')) { continue }
            foreach ($outcome in $group.outcomes) {
                if ($outcome.outcome -ne 'Success' -or $outcome.count -eq 0) { continue }
                $successCount += [long]$outcome.count
                # Quantiles belong to this distribution; averaging them cannot
                # produce a global percentile across traffic, phases or runs.
                [pscustomobject]@{
                    traffic = $group.traffic
                    phase = $group.phase
                    count = [long]$outcome.count
                    p50Milliseconds = $outcome.p50Milliseconds
                    p99Milliseconds = $outcome.p99Milliseconds
                    maxMilliseconds = $outcome.maxMilliseconds
                }
            }
        })
        $released = $report.checkpoints | Where-Object name -eq 'released' | Select-Object -Last 1
        [pscustomobject]@{
            file = $file.FullName
            scenario = $report.scenario
            hasFailures = [bool]$report.hasFailures
            unexpectedFailures = $report.unexpectedFailures
            dataMismatches = $report.dataMismatches
            invariantFailures = $report.invariantFailures
            activeSeconds = $activeSeconds
            successCount = $successCount
            successPerSecond = $successCount / $activeSeconds
            gcPausePercentAtRelease = $released.resources.gcPausePercent
            build = $report.build
            latency = $latency
            interpretation = 'Success rate includes transition completions over baseline+fault+recovery time; excludes warmup, teardown and idle. Latency stays per traffic/phase; no global percentile is inferred. Failed runs remain visible.'
        }
    }
}
