$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = Join-Path $repository ('artifacts/soak/statistics-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $output | Out-Null
$groups = @(
    @{ traffic = 'healthy'; phase = 'baseline'; outcomes = @(@{ outcome = 'Success'; count = 990; p50Milliseconds = 1; p99Milliseconds = 1; maxMilliseconds = 1 }) },
    @{ traffic = 'fault-target'; phase = 'baseline'; outcomes = @(@{ outcome = 'Success'; count = 10; p50Milliseconds = 1000; p99Milliseconds = 1000; maxMilliseconds = 1000 }) },
    @{ traffic = 'healthy'; phase = 'transition'; outcomes = @(@{ outcome = 'Success'; count = 5; p50Milliseconds = 10; p99Milliseconds = 10; maxMilliseconds = 10 }) },
    @{ traffic = 'healthy'; phase = 'warmup'; outcomes = @(@{ outcome = 'Success'; count = 10000; p50Milliseconds = 1; p99Milliseconds = 1; maxMilliseconds = 1 }) }
)
$fixture = @{
    scenario = 'cluster'; elapsedSeconds = 150; hasFailures = $true
    unexpectedFailures = 2; dataMismatches = 0; invariantFailures = 0
    phaseDurationSeconds = @{ baseline = 10; fault = 5; recovery = 5; cleanup = 30; idle = 100 }
    traffic = $groups
    checkpoints = @(@{ name = 'released'; resources = @{ gcPausePercent = 12 } })
}
$path = Join-Path $output 'fixture.summary.json'
$fixture | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
$result = & (Join-Path $repository 'scripts/compare-rpc-soak.ps1') -Paths $output
if ($result.activeSeconds -ne 20 -or $result.successCount -ne 1005 -or $result.successPerSecond -ne 50.25) {
    throw 'Throughput must exclude warmup/cleanup/idle and include transition completions.'
}
if (-not $result.hasFailures -or $result.unexpectedFailures -ne 2) { throw 'Failed runs must remain visible.' }
if ($result.latency.Count -ne 3 -or $result.PSObject.Properties.Name -contains 'p99Milliseconds') {
    throw 'Do not infer a global quantile from group quantiles.'
}
if (($result.latency | Where-Object traffic -eq 'fault-target').p99Milliseconds -ne 1000 -or
    ($result.latency | Where-Object { $_.traffic -eq 'healthy' -and $_.phase -eq 'baseline' }).p99Milliseconds -ne 1) {
    throw 'Keep the independent latency distributions intact.'
}
$fixture.phaseDurationSeconds = @{}
$fixture | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
$rejected = $false
try { & (Join-Path $repository 'scripts/compare-rpc-soak.ps1') -Paths $path | Out-Null }
catch { $rejected = $_.Exception.Message -like 'Missing active phase durations*' }
if (-not $rejected) { throw 'Missing measurement duration must not silently use total elapsed time.' }
Write-Output 'PASS: throughput denominator, transition counts, per-group quantiles, failed runs, missing duration'
