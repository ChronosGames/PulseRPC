#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = Join-Path $repository ('artifacts/p1-workflow-test-' + [guid]::NewGuid().ToString('N'))
$candidate = Join-Path $output 'candidate with spaces'
foreach ($folder in @('runtime', 'runtime-pump', 'fixed-p1')) {
    [void][IO.Directory]::CreateDirectory("$candidate/$folder")
    $name = if ($folder -eq 'fixed-p1') { 'FixedProbe.dll' } else { 'PulseRPC.Benchmark.dll' }
    Set-Content -LiteralPath "$candidate/$folder/$name" -Value 'Plan-only fixture; never execute'
}
Copy-Item "$repository/perf/BenchmarkApp/baselines/p1-protocol.json" "$candidate/protocol.json"
$parameters = @{
    Candidate=$candidate; ControlFixedProbe="$candidate/fixed-p1/FixedProbe.dll"
    PriorP1FixedProbe="$candidate/fixed-p1/FixedProbe.dll"; OutputDirectory="$output/results"
}
$runner = Join-Path $repository 'scripts/run-p1-paired.ps1'
$short = @(& $runner @parameters -Stage Short -PlanOnly)
$long = @(& $runner @parameters -Stage Long -PlanOnly)
if ($short.Count -ne 22 -or $long.Count -ne 3 -or (Test-Path "$output/results")) { throw 'Plan-only must describe all 25 runs without creating measurement output.' }
if (($short[0..3].name -join ',') -ne 'fixed-pump-r1,fixed-p1-r1,fixed-p1-r2,fixed-pump-r2' -or
    ($short[10..15].name -join ',') -ne 'client-pump-r1,client-p1-r1,client-p1-r2,client-pump-r2,client-pump-r3,client-p1-r3' -or
    ($long.name -join ',') -ne 'client-pump-600,client-p1-600,cluster-p1-600') { throw 'Original pairing/long order changed.' }
if (@($short|Where-Object { ($_.kind -eq 'fixed' -and $_.seconds -ne 30) -or ($_.kind -eq 'soak' -and $_.seconds -ne 60) }).Count -or
    @($long|Where-Object seconds -ne 600).Count) { throw 'Original durations changed.' }
$missing = $parameters.Clone(); $missing.ControlFixedProbe="$output/missing.dll"
$rejected=$false
try { & $runner @missing -PlanOnly | Out-Null } catch { $rejected=$_.Exception.Message -like 'Missing frozen benchmark:*' }
if (!$rejected) { throw 'Missing historical controls must fail before execution.' }
$protocol=Get-Content "$candidate/protocol.json" -Raw|ConvertFrom-Json
$protocol.fixed.minimumMedianThroughputGainPercent=5
$protocol|ConvertTo-Json -Depth 8|Set-Content "$candidate/protocol.json" -Encoding utf8
$rejected=$false
try { & $runner @parameters -PlanOnly | Out-Null } catch { $rejected=$_.Exception.Message -like 'Frozen workload differs*' }
if (!$rejected) { throw 'A changed throughput threshold must not silently reuse the original protocol ID.' }
Copy-Item "$repository/perf/BenchmarkApp/baselines/p1-protocol.json" "$candidate/protocol.json"

$reports=Join-Path $output 'reports'
[void][IO.Directory]::CreateDirectory($reports)
Copy-Item "$candidate/protocol.json" "$reports/protocol.json"
foreach($variant in @('pump','p1')) {
    [void][IO.Directory]::CreateDirectory("$reports/client-$variant-r1")
    $latency=@(
        @{traffic='tcp.normal';phase='baseline';count=100;p50Milliseconds=1;p99Milliseconds=if($variant -eq 'pump'){2}else{3}},
        @{traffic='kcp.normal';phase='recovery';count=10;p50Milliseconds=10;p99Milliseconds=if($variant -eq 'pump'){100}else{50}}
    )
    if($variant -eq 'p1') { $latency+=@{traffic='tcp.normal';phase='fault';count=1;p50Milliseconds=8;p99Milliseconds=8} }
    @{successPerSecond=if($variant -eq 'pump'){100}else{90};hasFailures=($variant -eq 'p1');latency=$latency} |
        ConvertTo-Json -Depth 6|Set-Content "$reports/client-$variant-r1/comparison.json" -Encoding utf8
}
$result=& "$repository/scripts/compare-p1-paired.ps1" -Directory $reports
$pair=$result.client[0]
if(!$pair.hasFailures -or [Math]::Abs($pair.throughputChangePercent+10) -gt 0.000001) { throw 'Negative and failed runs must remain visible.' }
if($pair.latency.Count -ne 3 -or $pair.Contains('p99Milliseconds')) { throw 'Do not pool phase quantiles.' }
if(($pair.latency|Where-Object { $_.traffic -eq 'tcp.normal' -and $_.phase -eq 'baseline' }).p99ChangePercent -ne 50 -or
    ($pair.latency|Where-Object traffic -eq 'kcp.normal').p99ChangePercent -ne -50 -or
    !($pair.latency|Where-Object phase -eq 'fault').missingComparison) { throw 'Keep phase regressions and missing comparisons visible.' }
if($result.shortStatus -or $result.longStatus -or $result.longClient) { throw 'Partial data must not be marked complete.' }
Write-Output 'PASS: original 25-run plan, order/durations, no plan side effects, missing controls, changed gate, failed/negative rounds, phase quantiles, missing phases, partial reports'
