using PulseRPC.Shared;
using PulseRPC.Shared.Kcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class KcpTransportSendSemanticsTests
{
    [Fact]
    public async Task SendAsync_WithPreCanceledToken_ReturnsFalseLikeTcpTransport()
    {
        using var transport = new ConnectedKcpTransport();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var sent = await transport.SendAsync(new byte[] { 1 }, cancellation.Token);

        Assert.False(sent);
    }

    [Fact]
    public async Task SendAsync_ExceedingFragmentLimit_ReturnsFalseWithoutBlockingNextMessage()
    {
        using var transport = new ConnectedKcpTransport();

        Assert.False(await transport.SendAsync(new byte[200 * 1024]));
        Assert.True(await transport.SendAsync(new byte[] { 1 }));
    }

    [Fact]
    public async Task SendAsync_WithUnacknowledgedMessages_RespectsConfiguredCapacity()
    {
        using var transport = new ConnectedKcpTransport(new KcpTransportOptions { SendQueueCapacity = 2 });

        Assert.True(await transport.SendAsync(new byte[] { 1 }));
        Assert.True(await transport.SendAsync(new byte[] { 2 }));
        Assert.False(await transport.SendAsync(new byte[] { 3 }));
    }

    [Fact]
    public void Constructor_WithNonPositiveCapacity_FailsBeforeCreatingConnection()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ConnectedKcpTransport(new KcpTransportOptions { SendQueueCapacity = 0 }));
    }

    private sealed class ConnectedKcpTransport : KcpTransport
    {
        public ConnectedKcpTransport(KcpTransportOptions? options = null)
            : base(options)
        {
            _state = ConnectionState.Connected;
        }

        public override string Id => "kcp-send-contract";
    }
}
