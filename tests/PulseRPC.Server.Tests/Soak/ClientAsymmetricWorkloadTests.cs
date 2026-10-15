using NSubstitute;
using PulseRPC.Benchmark.Soak;
using PulseRPC.Server;
using Xunit;

namespace PulseRPC.Server.Tests.Soak;

public sealed class ClientAsymmetricWorkloadTests
{
    [Fact]
    public async Task DefaultMode_PreservesExistingEcho()
    {
        Assert.Equal(0, new SoakOptions().ResponseBytes);
        var payload = new byte[] { 1, 2, 3 };
        Assert.Same(payload, await CreateHub().EchoAsync(payload, false));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(32 * 1024)]
    [InlineData(64 * 1024)]
    public async Task Snapshot_ReturnsExactSizeAndCommand_WithoutAliasingCallerMemory(int responseBytes)
    {
        var hub = CreateHub();
        var command = Enumerable.Range(0, 64).Select(index => (byte)index).ToArray();
        var expected = command.ToArray();
        var first = await hub.SnapshotAsync(command, responseBytes);
        Assert.Equal(responseBytes, first.Length);
        Assert.Equal(expected, first.AsSpan(0, 64).ToArray());
        Assert.True(first.AsSpan(64).IndexOfAnyExcept((byte)0) < 0);

        command[0] = 0xAA;
        var second = await hub.SnapshotAsync(command, responseBytes);
        Assert.NotSame(first, second);
        Assert.Equal(expected, first.AsSpan(0, 64).ToArray());
        Assert.Equal(command, second.AsSpan(0, 64).ToArray());
    }

    [Theory]
    [InlineData(63, 64)]
    [InlineData(65, 64)]
    [InlineData(64, 0)]
    [InlineData(64, 63)]
    [InlineData(64, 65537)]
    public async Task Snapshot_RejectsInvalidCommandOrResponseSize(int commandBytes, int responseBytes)
        => await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            CreateHub().SnapshotAsync(new byte[commandBytes], responseBytes));

    [Fact]
    public async Task Snapshot_HonorsCancellationBeforeCreatingResult()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateHub().SnapshotAsync(new byte[64], 32768, cancellation.Token));
    }

    [Fact]
    public void ResponseValidation_RejectsWrongCommandLengthAndTail()
    {
        var command = Enumerable.Range(0, 64).Select(index => (byte)index).ToArray();
        var response = new byte[128];
        command.CopyTo(response, 0);
        Assert.True(ClientSoakHub.IsSnapshotResponse(command, response, 128));
        Assert.False(ClientSoakHub.IsSnapshotResponse(command, response, 129));
        response[0]++;
        Assert.False(ClientSoakHub.IsSnapshotResponse(command, response, 128));
        response[0]--;
        response[^1] = 1;
        Assert.False(ClientSoakHub.IsSnapshotResponse(command, response, 128));
    }

    private static ClientSoakHub CreateHub()
        => new(Substitute.For<IHubContext<IClientSoakReceiver>>());
}
