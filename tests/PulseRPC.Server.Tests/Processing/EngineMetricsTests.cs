using FluentAssertions;
using PulseRPC.Server.Processing.Engine;
using Xunit;

namespace PulseRPC.Server.Tests.Processing;

public sealed class EngineMetricsTests
{
    [Fact]
    public void BatchProcessingSamples_ProduceRealAverageAndP99()
    {
        var metrics = new EngineMetrics();

        metrics.RecordMessageProcessingTime(TimeSpan.FromMilliseconds(1));
        metrics.RecordMessageProcessingTime(TimeSpan.FromMilliseconds(3));
        metrics.RecordMessageProcessingTime(TimeSpan.FromMilliseconds(10));

        metrics.GetAverageLatencyMs().Should().BeApproximately(14d / 3d, 0.001);
        metrics.GetP99LatencyMs().Should().BeInRange(10, 10.5);
        metrics.GetLatencySampleCount().Should().Be(3);
    }

    [Fact]
    public void Histogram_MustRetainAllSamplesBeyondLegacyRingCapacity()
    {
        var metrics = new EngineMetrics();

        for (var index = 0; index < 10_000; index++)
            metrics.RecordMessageProcessingTime(TimeSpan.FromMilliseconds(index % 100 + 1));

        metrics.GetLatencySampleCount().Should().Be(10_000);
        metrics.GetAverageLatencyMs().Should().BeApproximately(50.5, 0.001);
        metrics.GetP50LatencyMs().Should().BeInRange(49, 53);
        metrics.GetP95LatencyMs().Should().BeInRange(95, 100);
        metrics.GetMaxLatencyMs().Should().Be(100);
    }

    [Fact]
    public void EmptyMetrics_AreZeroInsteadOfFabricatedValues()
    {
        var metrics = new EngineMetrics();

        metrics.GetAverageLatencyMs().Should().Be(0);
        metrics.GetP99LatencyMs().Should().Be(0);
    }
}
