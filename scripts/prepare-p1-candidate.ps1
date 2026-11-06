#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$ControlRuntime
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
$control = (Get-Item -LiteralPath $ControlRuntime).FullName
if (Test-Path -LiteralPath $output) { throw 'Output already exists; preserve prior candidates.' }
$runtimeSource = Join-Path $repository 'perf/BenchmarkApp/PulseRPC.Benchmark/bin/Release/net10.0'
foreach ($source in @($control, $runtimeSource)) {
    if ($output.StartsWith([IO.Path]::GetFullPath($source).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Candidate output must be outside the source runtime directories.'
    }
}
foreach ($name in @('PulseRPC.Benchmark.dll', 'PulseRPC.Server.dll', 'PulseRPC.Shared.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $control $name))) { throw "Missing control runtime file: $name" }
}
[void][IO.Directory]::CreateDirectory("$output/tests")
Push-Location $repository
try {
    $head = git -c "safe.directory=$repository" rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify source revision' }
    $changed = @(git -c "safe.directory=$repository" diff --name-only HEAD) +
        @(git -c "safe.directory=$repository" ls-files --others --exclude-standard)
    $sources = @($changed | Sort-Object -Unique | ForEach-Object {
        [pscustomobject]@{ path = $_; sha256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash }
    })
    git -c "safe.directory=$repository" diff HEAD --binary | Set-Content "$output/source.patch" -Encoding utf8
    foreach ($entry in $sources) {
        $target = Join-Path "$output/sources" $entry.path
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $entry.path -Destination $target
    }
    dotnet --info *> "$output/dotnet-info.log"
    dotnet build PulseRPC.sln -c Release -t:Rebuild --warnaserror *> "$output/build.log"
    if ($LASTEXITCODE -ne 0) { throw "Build failed; see $output/build.log" }
    foreach ($suite in @('Server', 'Client', 'Infrastructure')) {
        dotnet test "tests/PulseRPC.$suite.Tests/PulseRPC.$suite.Tests.csproj" -c Release --no-build --no-restore `
            --logger "trx;LogFileName=$($suite.ToLower()).trx" --results-directory "$output/tests" *> "$output/$suite-tests.log"
        if ($LASTEXITCODE -ne 0) { throw "$suite tests failed; preserve the reports in $output" }
    }
    Copy-Item -LiteralPath 'perf/BenchmarkApp/PulseRPC.Benchmark/bin/Release/net10.0' -Destination "$output/runtime" -Recurse
    Copy-Item -LiteralPath $control -Destination "$output/runtime-pump" -Recurse
    # The original protocol changes only the measurement harness in the old runtime.
    Copy-Item -LiteralPath "$output/runtime/PulseRPC.Benchmark.dll", "$output/runtime/PulseRPC.Benchmark.pdb" -Destination "$output/runtime-pump"
    dotnet "$output/runtime/PulseRPC.Benchmark.dll" architecture-baseline --smoke *> "$output/architecture-smoke.log"
    if ($LASTEXITCODE -ne 0) { throw 'Architecture smoke failed' }
    dotnet build perf/BenchmarkApp/FixedProbe/FixedProbe.csproj -c Release "-p:PulseOutput=$output/runtime" `
        -o "$output/fixed-p1" --warnaserror *> "$output/build-probe.log"
    if ($LASTEXITCODE -ne 0) { throw 'Fixed probe build failed' }
    foreach ($entry in $sources) {
        if ((Get-FileHash -LiteralPath $entry.path -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Source changed during preparation: $($entry.path)" }
    }
    $after = @(git -c "safe.directory=$repository" diff --name-only HEAD) +
        @(git -c "safe.directory=$repository" ls-files --others --exclude-standard)
    if ((@($changed | Sort-Object -Unique) -join "`n") -ne (@($after | Sort-Object -Unique) -join "`n") -or
        (git -c "safe.directory=$repository" rev-parse HEAD) -ne $head) { throw 'Source inventory/revision changed during preparation' }
    Copy-Item 'perf/BenchmarkApp/baselines/p1-protocol.json' "$output/protocol.json"
    $binaries = @(Get-ChildItem "$output/runtime", "$output/runtime-pump", "$output/fixed-p1" -File -Recurse | ForEach-Object {
            [ordered]@{ path = [IO.Path]::GetRelativePath($output, $_.FullName).Replace('\', '/'); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
        })
    [ordered]@{
        schemaVersion = 1; utc = [DateTimeOffset]::UtcNow.ToString('o'); head = $head; changedSources = $sources
        binaries = $binaries; controlSource = $control
        protocolSha256 = (Get-FileHash "$output/protocol.json" -Algorithm SHA256).Hash
        probeSourceSha256 = (Get-FileHash 'perf/BenchmarkApp/FixedProbe/Program.cs' -Algorithm SHA256).Hash
        status = 'Regression and smoke passed; frozen candidate, not performance acceptance'
    } | ConvertTo-Json -Depth 6 | Set-Content "$output/manifest.json" -Encoding utf8
    Write-Output "Frozen candidate: $output"
} finally { Pop-Location }
