#requires -Version 7.0
param([Parameter(Mandatory)][string]$Directory)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $Directory).FullName
$protocol = Get-Content "$root/protocol.json" -Raw | ConvertFrom-Json
function Read-Optional([string]$path) {
    if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
}
function Change($before, $after) {
    if ($null -eq $before -or $null -eq $after -or $before -eq 0) { return $null }
    100 * ($after / $before - 1)
}
function Compare-Latency($before, $after) {
    foreach ($group in @(@($before.latency) + @($after.latency) | Group-Object traffic, phase)) {
        $key = $group.Group[0]
        $left = @($before.latency | Where-Object { $_.traffic -eq $key.traffic -and $_.phase -eq $key.phase })
        $right = @($after.latency | Where-Object { $_.traffic -eq $key.traffic -and $_.phase -eq $key.phase })
        if ($left.Count -gt 1 -or $right.Count -gt 1) { throw 'Duplicate traffic/phase distribution' }
        $a = $left | Select-Object -First 1; $b = $right | Select-Object -First 1
        [ordered]@{traffic=$key.traffic;phase=$key.phase;missingComparison=(!$a -or !$b);beforeCount=$a.count;afterCount=$b.count;
            beforeP50=$a.p50Milliseconds;afterP50=$b.p50Milliseconds;p50ChangePercent=(Change $a.p50Milliseconds $b.p50Milliseconds);
            beforeP99=$a.p99Milliseconds;afterP99=$b.p99Milliseconds;p99ChangePercent=(Change $a.p99Milliseconds $b.p99Milliseconds)}
    }
}
function Compare-Fixed([string]$prefix, [string]$control, [int]$rounds) {
    foreach ($round in 1..$rounds) {
        $a = Read-Optional "$root/$prefix-$control-r$round.json"
        $b = Read-Optional "$root/$prefix-p1-r$round.json"
        if (!$a -or !$b) { continue }
        [ordered]@{round=$round;before=$a.successPerSecond;after=$b.successPerSecond;
            throughputChangePercent=(Change $a.successPerSecond $b.successPerSecond);
            p50ChangePercent=(Change $a.p50Milliseconds $b.p50Milliseconds);p99ChangePercent=(Change $a.p99Milliseconds $b.p99Milliseconds);
            cpuChangePercent=(Change $a.cpuMicrosecondsPerSuccess $b.cpuMicrosecondsPerSuccess);
            allocationChangePercent=(Change $a.allocatedBytesPerSuccess $b.allocatedBytesPerSuccess);
            failures=($a.failures+$b.failures);mismatches=($a.mismatches+$b.mismatches)}
    }
}
function Compare-Client([string]$suffix) {
    $a = Read-Optional "$root/client-pump-$suffix/comparison.json"
    $b = Read-Optional "$root/client-p1-$suffix/comparison.json"
    if (!$a -or !$b) { return $null }
    [ordered]@{pair=$suffix;before=$a.successPerSecond;after=$b.successPerSecond;
        throughputChangePercent=(Change $a.successPerSecond $b.successPerSecond);
        hasFailures=($a.hasFailures -or $b.hasFailures);latency=@(Compare-Latency $a $b)}
}
[ordered]@{
    protocol=$protocol.id; utc=[DateTimeOffset]::UtcNow.ToString('o')
    interpretation='Measurements only: review every traffic/phase and retain negative runs. No pooled quantiles, latency tolerance or automatic acceptance.'
    shortStatus=(Read-Optional "$root/short-status.json"); longStatus=(Read-Optional "$root/long-status.json")
    fixedGate=(Read-Optional "$root/fixed-gate.json")
    fixed=@(Compare-Fixed 'fixed' 'pump' $protocol.fixed.rounds)
    client=@(foreach ($round in 1..$protocol.client.rounds) { $pair=Compare-Client "r$round"; if($pair){$pair} })
    incremental=@(Compare-Fixed 'incremental' 'before' $protocol.incremental.rounds)
    longClient=(Compare-Client $protocol.long.seconds.ToString())
    longCluster=(Read-Optional "$root/cluster-p1-$($protocol.long.seconds)/comparison.json")
}
