using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PulseRPC.Benchmark.Clustering;
var seconds = int.Parse(args[0]);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 30));
await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
{
    UseProductionDispatcher = true, MaxConcurrentMessagesPerConnection = 32,
    LeaseDuration = TimeSpan.FromSeconds(30), RequestTimeout = TimeSpan.FromSeconds(5),
    CallTimeout = TimeSpan.FromSeconds(5), MinimumLogLevel = LogLevel.None
}, deadline.Token);
var payload = new string('x', 1024);
var expected = payload + "|node-a>node-b>node-c";
await Task.WhenAll(Enumerable.Range(0, 32).Select(async _ =>
{
    for (var i = 0; i < 32; i++)
        if (await topology.InvokeAsync(payload, deadline.Token) != expected) throw new Exception("Warmup mismatch");
}));
var histogram = new long[1024];
long successes = 0, failures = 0, mismatches = 0;
var process = Process.GetCurrentProcess();
var allocatedBefore = GC.GetTotalAllocatedBytes(true);
var cpuBefore = process.TotalProcessorTime.TotalSeconds;
var started = Stopwatch.GetTimestamp();
await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
{
    while (Stopwatch.GetElapsedTime(started).TotalSeconds < seconds)
    {
        var begin = Stopwatch.GetTimestamp();
        try
        {
            if (await topology.InvokeAsync(payload, deadline.Token) != expected) { Interlocked.Increment(ref mismatches); continue; }
            var us = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
            Interlocked.Increment(ref histogram[Math.Clamp((int)Math.Ceiling(Math.Log2(us + 1) * 32), 0, 1023)]);
            Interlocked.Increment(ref successes);
        }
        catch (Exception e) { Interlocked.Increment(ref failures); Console.Error.WriteLine(e.GetType().Name + ": " + e.Message); }
    }
})));
var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
var cpu = process.TotalProcessorTime.TotalSeconds - cpuBefore;
double Quantile(double fraction)
{
    long count = 0;
    for (var bucket = 0; bucket < histogram.Length; bucket++)
    {
        count += histogram[bucket];
        if (count >= Math.Ceiling(successes * fraction)) return (Math.Pow(2, bucket / 32d) - 1) / 1000;
    }
    return double.NaN;
}
var report = new
{
    scenario = "production A>B>C, no faults, c=32, connectionLimit=32, payload=1024",
    elapsed, successes, failures, mismatches, successPerSecond = successes / elapsed,
    allocatedBytesPerSuccess = allocated / (double)successes, cpuMicrosecondsPerSuccess = cpu * 1e6 / successes,
    p50Milliseconds = Quantile(.5), p99Milliseconds = Quantile(.99),
    serverModuleId = typeof(PulseRPC.Server.Clustering.ActorLeaseHeartbeat).Assembly.ManifestModule.ModuleVersionId
};
File.WriteAllText(args[1], JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report));
if (failures + mismatches != 0) Environment.ExitCode = 1;
