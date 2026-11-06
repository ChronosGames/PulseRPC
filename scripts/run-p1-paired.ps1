#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$ControlFixedProbe,
    [Parameter(Mandatory)][string]$PriorP1FixedProbe,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('Short', 'Long')][string]$Stage = 'Short',
    [switch]$PlanOnly
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$candidateRoot = (Get-Item -LiteralPath $Candidate).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
$protocolFile = Join-Path $candidateRoot 'protocol.json'
$protocol = Get-Content -LiteralPath $protocolFile -Raw | ConvertFrom-Json
if ($protocol.id -ne 'p1-original-v1') { throw 'Unsupported P1 protocol' }
$expectedProtocol = Get-Content (Join-Path $repository 'perf/BenchmarkApp/baselines/p1-protocol.json') -Raw | ConvertFrom-Json
if (($protocol | ConvertTo-Json -Depth 8 -Compress) -ne ($expectedProtocol | ConvertTo-Json -Depth 8 -Compress)) {
    throw 'Frozen workload differs from the checked-in P1 protocol.'
}
$runtime = @{
    pump = Join-Path $candidateRoot 'runtime-pump/PulseRPC.Benchmark.dll'
    p1 = Join-Path $candidateRoot 'runtime/PulseRPC.Benchmark.dll'
}
$fixed = @{
    pump = [IO.Path]::GetFullPath($ControlFixedProbe)
    before = [IO.Path]::GetFullPath($PriorP1FixedProbe)
    p1 = Join-Path $candidateRoot 'fixed-p1/FixedProbe.dll'
}
foreach ($path in @($runtime.Values) + @($fixed.Values)) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing frozen benchmark: $path" }
}
$plan = @(if ($Stage -eq 'Short') {
    foreach ($phase in @('fixed', 'client', 'incremental')) {
        $settings = $protocol.$phase
        $control = if ($phase -eq 'incremental') { 'before' } else { 'pump' }
        foreach ($round in 1..$settings.rounds) {
            $order = if ($round % 2) { @($control, 'p1') } else { @('p1', $control) }
            foreach ($variant in $order) {
                [pscustomobject]@{name="$phase-$variant-r$round";kind=if($phase -eq 'client'){'soak'}else{'fixed'};scenario=$phase;variant=$variant;seconds=$settings.seconds}
            }
        }
    }
} else {
    foreach ($entry in $protocol.long.order) {
        $parts = $entry.Split('-')
        [pscustomobject]@{name="$entry-$($protocol.long.seconds)";kind='soak';scenario=$parts[0];variant=$parts[1];seconds=$protocol.long.seconds}
    }
})
if ($PlanOnly) { return $plan }
if (!$IsWindows) { throw 'Full P1 measurements use PowerShell 7 on Windows, matching this baseline. PlanOnly and CI smoke are platform independent.' }
$manifest = Get-Content -LiteralPath "$candidateRoot/manifest.json" -Raw | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or @($manifest.binaries).Count -eq 0 -or
    (Get-FileHash -LiteralPath $protocolFile -Algorithm SHA256).Hash -ne $manifest.protocolSha256) { throw 'Invalid candidate manifest/protocol' }
foreach ($entry in $manifest.binaries) {
    $path = [IO.Path]::GetFullPath((Join-Path $candidateRoot $entry.path))
    if (!$path.StartsWith($candidateRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Frozen candidate mismatch: $($entry.path)" }
}
# Hash the whole runtime closure, including deps/runtimeconfig and historical fixed controls.
$directories = @(@($runtime.Values) + @($fixed.Values) | ForEach-Object { Split-Path $_ -Parent } | Sort-Object -Unique)
foreach ($directory in $directories) {
    if ($output -eq $directory -or $output.StartsWith($directory.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Measurement output must be outside frozen runtime directories.'
    }
}
$inputs = @(Get-ChildItem -LiteralPath $directories -File -Recurse |
    Sort-Object FullName | ForEach-Object { [ordered]@{path=$_.FullName;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash} })
if ($Stage -eq 'Short') {
    if (Test-Path -LiteralPath $output) { throw 'Output already exists; preserve all earlier cohorts.' }
    [void][IO.Directory]::CreateDirectory($output)
    $inputs | ConvertTo-Json -Depth 4 | Set-Content "$output/input-hashes.json" -Encoding utf8
    Copy-Item -LiteralPath $protocolFile -Destination "$output/protocol.json"
    Copy-Item -LiteralPath "$candidateRoot/manifest.json" -Destination "$output/candidate-manifest.json"
} else {
    $short = Get-Content "$output/short-status.json" -Raw | ConvertFrom-Json
    $gate = Get-Content "$output/fixed-gate.json" -Raw | ConvertFrom-Json
    $previous = @(Get-Content "$output/input-hashes.json" -Raw | ConvertFrom-Json)
    if ($short.status -ne 'Completed' -or !$gate.passed) { throw 'Short cohort is incomplete or its original throughput gate failed.' }
    if (($previous | ConvertTo-Json -Depth 4 -Compress) -ne ($inputs | ConvertTo-Json -Depth 4 -Compress) -or
        (Get-FileHash "$output/protocol.json" -Algorithm SHA256).Hash -ne $manifest.protocolSha256) { throw 'Inputs changed between short and long stages.' }
}
$statusPath = Join-Path $output "$($Stage.ToLower())-status.json"
if (Test-Path -LiteralPath $statusPath) { throw 'This stage already ran; preserve its results.' }
$plan | ConvertTo-Json -Depth 4 | Set-Content "$output/$($Stage.ToLower())-plan.json" -Encoding utf8
. "$PSScriptRoot/p1-host-sampling.ps1"
$state = [ordered]@{stage=$Stage;status='Running';startedUtc=[DateTimeOffset]::UtcNow.ToString('o');completedRuns=0;failure=$null;acceptance='Requires phase-latency and correctness review; completion is not acceptance'}
function Save-State { $state | ConvertTo-Json | Set-Content -LiteralPath $statusPath -Encoding utf8 }
function Invoke-MeasuredProcess([string]$name, [string]$dll, [string[]]$arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application).Source)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $repository
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add($dll)
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $stdout = [IO.File]::Open((Join-Path $output "$name.log"), [IO.FileMode]::CreateNew)
    $stderr = $null; $process = $null; $copyOut = $null; $copyError = $null
    try {
        $stderr = [IO.File]::Open((Join-Path $output "$name.stderr.log"), [IO.FileMode]::CreateNew)
        $previous = Read-HostSample
        $process = [Diagnostics.Process]::Start($start)
        $copyOut = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
        $copyError = $process.StandardError.BaseStream.CopyToAsync($stderr)
        do {
            $finished = $process.WaitForExit(5000)
            $current = Read-HostSample
            Write-HostDelta $previous $current (Join-Path $output "$name.host.jsonl") $process.Id
            $previous = $current
        } while (!$finished)
        $process.WaitForExit()
        $code = $process.ExitCode
        [ordered]@{name=$name;processId=$process.Id;exitCode=$code;utc=[DateTimeOffset]::UtcNow.ToString('o')} |
            ConvertTo-Json -Compress | Add-Content "$output/exits.jsonl" -Encoding utf8
        if ($code -ne 0) { throw "Benchmark failed: $name (exit $code); raw output retained." }
    } finally {
        if ($process -and !$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        try {
            if ($copyOut) { [void]$copyOut.GetAwaiter().GetResult() }
            if ($copyError) { [void]$copyError.GetAwaiter().GetResult() }
        } finally {
            if ($process) { $process.Dispose() }
            $stdout.Dispose()
            if ($stderr) { $stderr.Dispose() }
        }
    }
}
Save-State
try {
    $previous = Read-HostSample
    foreach ($index in 1..4) {
        Start-Sleep -Seconds 5
        $current = Read-HostSample
        Write-HostDelta $previous $current "$output/$($Stage.ToLower())-preflight.jsonl"
        $previous = $current
    }
    foreach ($run in $plan) {
        Write-Host "START $($run.name)"
        if ($run.kind -eq 'fixed') {
            $path = Join-Path $output "$($run.name).json"
            if (Test-Path -LiteralPath $path) { throw "Result already exists: $path" }
            Invoke-MeasuredProcess $run.name $fixed[$run.variant] @($run.seconds.ToString(), $path)
            $result = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
            if ($result.failures -ne 0 -or $result.mismatches -ne 0 -or $result.successPerSecond -le 0) { throw "Fixed validation failed: $($run.name)" }
        } else {
            $path = Join-Path $output $run.name
            if (Test-Path -LiteralPath $path) { throw "Result already exists: $path" }
            Invoke-MeasuredProcess $run.name $runtime[$run.variant] @('rpc-soak', $run.scenario,
                '--duration', $run.seconds.ToString(), '--concurrency', $protocol.client.concurrency.ToString(),
                '--connections', $protocol.client.connectionsPerProtocol.ToString(), '--size', $protocol.client.payloadBytes.ToString(), '--output', $path)
            $result = & "$PSScriptRoot/compare-rpc-soak.ps1" -Paths $path
            $result | ConvertTo-Json -Depth 8 | Set-Content "$path/comparison.json" -Encoding utf8
            $summary = Get-Content -LiteralPath $result.file -Raw | ConvertFrom-Json
            $released = $summary.checkpoints | Where-Object name -eq released | Select-Object -Last 1
            if ($summary.hasFailures -ne $false -or !$released -or $released.resources.queueRegistrations -ne 0 -or @($released.resources.queues).Count -ne 0) { throw "Soak validation/cleanup failed: $($run.name)" }
            if ($run.scenario -eq 'cluster' -and ($summary.clusterOperationAccounting.valid -ne $true -or $summary.clusterOperationAccounting.unaccounted -ne 0)) { throw 'Cluster accounting failed' }
        }
        $state.completedRuns++
        Save-State
        Write-Host ("DONE {0}: {1:N0} successes/s" -f $run.name, $result.successPerSecond)
        if ($run.name -eq "fixed-p1-r$($protocol.fixed.rounds)") {
            $changes = @(foreach ($round in 1..$protocol.fixed.rounds) {
                $a = Get-Content "$output/fixed-pump-r$round.json" -Raw | ConvertFrom-Json
                $b = Get-Content "$output/fixed-p1-r$round.json" -Raw | ConvertFrom-Json
                100 * ($b.successPerSecond / $a.successPerSecond - 1)
            })
            $median = @($changes | Sort-Object)[[int][Math]::Floor($changes.Count / 2)]
            $gate = [ordered]@{changes=$changes;median=$median;threshold=$protocol.fixed.minimumMedianThroughputGainPercent;passed=$median -ge $protocol.fixed.minimumMedianThroughputGainPercent}
            $gate | ConvertTo-Json | Set-Content "$output/fixed-gate.json" -Encoding utf8
            if (!$gate.passed) { throw 'Original fixed throughput gate failed; subsequent stages not started.' }
        }
    }
    foreach ($entry in $inputs) {
        if ((Get-FileHash -LiteralPath $entry.path -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Input changed during measurement: $($entry.path)" }
    }
    $state.status = 'Completed'
} catch { $state.status = 'Failed'; $state.failure = $_.ToString(); throw }
finally {
    Save-State
    & "$PSScriptRoot/compare-p1-paired.ps1" -Directory $output | ConvertTo-Json -Depth 12 | Set-Content "$output/comparison.json" -Encoding utf8
}
Write-Host "$Stage completed. Review every phase and retained negative round; no automatic acceptance is declared."
