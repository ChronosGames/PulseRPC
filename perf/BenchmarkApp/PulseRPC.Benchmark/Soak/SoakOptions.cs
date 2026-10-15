namespace PulseRPC.Benchmark.Soak;

internal sealed class SoakOptions
{
    public TimeSpan Duration { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(10);
    public int Concurrency { get; init; } = 32;
    public int Connections { get; init; } = 8;
    public int ConcurrencyPerConnection { get; init; } = 2;
    public int PayloadBytes { get; init; } = 1024;
    public int ResponseBytes { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public int Seed { get; init; } = 20261011;
    public string OutputDirectory { get; init; } = "soak-results";
}

internal enum SoakOutcome
{
    Success,
    ExpectedFailure,
    UnexpectedFailure,
    DataMismatch
}
