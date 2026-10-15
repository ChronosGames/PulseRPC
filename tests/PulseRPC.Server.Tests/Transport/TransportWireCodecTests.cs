using System.Security.Cryptography;
using System.Buffers;
using PulseRPC.Abstractions.Transport.Security;
using PulseRPC.Shared;
using PulseRPC.Shared.Buffers;
using PulseRPC.Shared.Security;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class TransportWireCodecTests
{
    [Fact]
    public void DecodeOwned_ScratchReturnFailureMustNotLeakTheDecodedOwner()
    {
        var options = SecureOptions(new TestKeyProvider(Key(45, 0x4E)));
        var (clientSession, serverSession) = Negotiate(options, options);
        using var client = clientSession;
        using var server = serverSession;
        using var encoded = client.Encode(new byte[512]);
        var budget = new BufferBudget(0);
        var pool = new FailingReturnPool();

        Assert.Throws<InvalidOperationException>(() => server.DecodeOwned(encoded.Data, encoded.Flags, out _, budget, pool));

        Assert.Equal(2, pool.ReturnCalls);
        Assert.Equal(0, budget.UsedBytes);
    }

    private sealed class FailingReturnPool : ArrayPool<byte>
    {
        public int ReturnCalls { get; private set; }
        public override byte[] Rent(int minimumLength) => new byte[minimumLength + 32];
        public override void Return(byte[] array, bool clearArray = false)
        {
            if (++ReturnCalls == 1) throw new InvalidOperationException("Controlled scratch return failure.");
        }
    }

    [Theory]
    [InlineData(false, false, 511)]
    [InlineData(false, true, 545)]
    [InlineData(true, false, 512)]
    [InlineData(true, true, 512)]
    public void EncodeBudget_MustRejectBeforeAllocatingAndReleaseIntermediateBuffers(bool compression, bool encryption, int limit)
    {
        var options = DirectionalOptions(new TestKeyProvider(Key(41, 0x4A)), compression, encryption, null, null);
        var (clientSession, serverSession) = Negotiate(options, options);
        using var client = clientSession;
        using var server = serverSession;
        var budget = new BufferBudget(limit);

        Assert.Throws<BufferBudgetExceededException>(() => client.Encode(new byte[512], budget));
        Assert.Equal(0, budget.UsedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EncodeBudget_MustRetainOutputCapacityUntilPayloadIsDisposed(bool compression, bool encryption)
    {
        var options = DirectionalOptions(new TestKeyProvider(Key(42, 0x4B)), compression, encryption, null, null);
        var (clientSession, serverSession) = Negotiate(options, options);
        using var client = clientSession;
        using var server = serverSession;
        var budget = new BufferBudget(2048);
        using var encoded = client.Encode(new byte[512], budget);

        Assert.Equal(encoded.Data.Length, budget.UsedBytes);
        Assert.Equal(new byte[512], server.Decode(encoded.Data, encoded.Flags));
        encoded.Dispose();
        encoded.Dispose();
        Assert.Equal(0, budget.UsedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DecodeBudget_MustRejectInsufficientOutputCapacityAndReleaseScratch(bool compression, bool encryption)
    {
        var options = DirectionalOptions(new TestKeyProvider(Key(43, 0x4C)), compression, encryption, null, null);
        var (clientSession, serverSession) = Negotiate(options, options);
        using var client = clientSession;
        using var server = serverSession;
        using var encoded = client.Encode(new byte[512]);
        var budget = new BufferBudget(511);

        Assert.Throws<BufferBudgetExceededException>(() => server.Decode(encoded.Data, encoded.Flags, budget));
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void DecodeBudget_AuthenticationFailureMustReleaseScratchAndSuccessfulTransferMustReleaseLease()
    {
        var options = SecureOptions(new TestKeyProvider(Key(44, 0x4D)));
        var (clientSession, serverSession) = Negotiate(options, options);
        using var client = clientSession;
        using var server = serverSession;
        using var encoded = client.Encode(new byte[512]);
        var tampered = encoded.Data.ToArray();
        tampered[^1] ^= 1;
        var budget = new BufferBudget(2048);

        Assert.ThrowsAny<CryptographicException>(() => server.Decode(tampered, encoded.Flags, budget));
        Assert.Equal(0, budget.UsedBytes);
        var decoded = server.Decode(encoded.Data, encoded.Flags, budget);
        Assert.Equal(0, budget.UsedBytes);
        Assert.Equal(new byte[512], decoded);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DirectionalLimits_MustAllowSmallCommandsAndLargerResponses(bool compression, bool encryption)
    {
        var provider = new TestKeyProvider(Key(31, 0x3A));
        var clientOptions = DirectionalOptions(provider, compression, encryption, 256, 4096);
        var serverOptions = DirectionalOptions(provider, compression, encryption, 4096, 256);
        var (clientSession, serverSession) = Negotiate(clientOptions, serverOptions);
        using var client = clientSession;
        using var server = serverSession;
        var command = Enumerable.Repeat((byte)0x24, 256).ToArray();
        var response = Enumerable.Repeat((byte)0x42, 4096).ToArray();

        var request = client.Encode(command);
        Assert.Equal(command, server.Decode(request.Data, request.Flags));
        var reply = server.Encode(response);
        Assert.Equal(response, client.Decode(reply.Data, reply.Flags));
        if (encryption && !compression)
            Assert.Equal(response.Length + TransportWireSession.MaxEnvelopeOverhead, reply.Data.Length);

        Assert.Throws<InvalidDataException>(() => client.Encode(new byte[257]));
        Assert.Throws<InvalidDataException>(() => server.Encode(new byte[4097]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReceiveLimit_MustRejectOversizedOriginalPayloadBeforeDecode(bool compression, bool encryption)
    {
        var provider = new TestKeyProvider(Key(32, 0x3B));
        var senderOptions = DirectionalOptions(provider, compression, encryption, 4096, 4096);
        var receiverOptions = DirectionalOptions(provider, compression, encryption, 4096, 256);
        var (clientSession, serverSession) = Negotiate(senderOptions, receiverOptions);
        using var client = clientSession;
        using var server = serverSession;
        var encoded = client.Encode(new byte[257]);

        if (compression)
            Assert.True(encoded.Data.Length < 256, "A compressed wire frame can fit while its original payload exceeds the limit.");
        Assert.Throws<InvalidDataException>(() => server.Decode(encoded.Data, encoded.Flags));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsetDirectionalLimits_MustKeepLegacyLimitInBothDirections(bool transforms)
    {
        var provider = new TestKeyProvider(Key(33, 0x3C));
        var options = DirectionalOptions(provider, transforms, transforms, null, null);
        options.MaxPacketSize = 512;
        var (clientSession, serverSession) = Negotiate(options, options);
        using var client = clientSession;
        using var server = serverSession;
        var encoded = client.Encode(new byte[512]);
        Assert.Equal(new byte[512], server.Decode(encoded.Data, encoded.Flags));
        Assert.Throws<InvalidDataException>(() => client.Encode(new byte[513]));
        Assert.Throws<InvalidDataException>(() => server.Encode(new byte[513]));
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(-1, null, null)]
    [InlineData(null, 0, null)]
    [InlineData(null, -1, null)]
    [InlineData(null, null, 0)]
    [InlineData(null, null, -1)]
    public void ExplicitDirectionalOptions_MustRejectNonPositiveValues(int? send, int? receive, int? buffer)
    {
        var options = new TcpTransportOptions
        {
            MaxSendPacketSize = send, MaxReceivePacketSize = receive, ReceiveBufferSize = buffer
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => TransportWireNegotiator.ValidateOptions(options));
    }

    private static TcpTransportOptions DirectionalOptions(ITransportEncryptionKeyProvider provider,
        bool compression, bool encryption, int? send, int? receive)
        => new()
        {
            MaxPacketSize = 1024,
            MaxSendPacketSize = send,
            MaxReceivePacketSize = receive,
            UseCompression = compression,
            UseEncryption = encryption,
            EncryptionKeyProvider = provider,
            CompressionThreshold = 64,
        };

    [Fact]
    public void NegotiatedCompressionAndEncryption_MustRoundTripBothDirections()
    {
        var provider = new TestKeyProvider(Key(7, 0x37));
        var clientOptions = SecureOptions(provider);
        var serverOptions = SecureOptions(provider);
        var (client, server) = Negotiate(clientOptions, serverOptions);
        var payload = Enumerable.Repeat((byte)0x41, 4096).ToArray();

        var outbound = client.Encode(payload);
        Assert.Equal(
            TransportWireSession.CompressedFlag | TransportWireSession.EncryptedFlag,
            outbound.Flags);
        Assert.Equal(payload, server.Decode(outbound.Data, outbound.Flags));

        var response = server.Encode(payload);
        Assert.Equal(payload, client.Decode(response.Data, response.Flags));
    }

    [Fact]
    public void Encryption_MustRejectTamperingAndReplay()
    {
        var provider = new TestKeyProvider(Key(11, 0x5A));
        var (client, server) = Negotiate(SecureOptions(provider), SecureOptions(provider));
        var outbound = client.Encode(Enumerable.Repeat((byte)0x22, 2048).ToArray());
        var tampered = outbound.Data.ToArray();
        tampered[^1] ^= 0x80;

        Assert.ThrowsAny<CryptographicException>(() => server.Decode(tampered, outbound.Flags));
        var decoded = server.Decode(outbound.Data, outbound.Flags);
        Assert.Equal(2048, decoded.Length);
        Assert.Throws<InvalidDataException>(() => server.Decode(outbound.Data, outbound.Flags));
    }

    [Fact]
    public void CompressionThreshold_MustLeaveSmallPayloadUncompressedButEncrypted()
    {
        var provider = new TestKeyProvider(Key(13, 0x6B));
        var options = SecureOptions(provider);
        options.CompressionThreshold = 1024;
        var (client, server) = Negotiate(options, SecureOptions(provider));
        var payload = Enumerable.Repeat((byte)0x33, 128).ToArray();

        var outbound = client.Encode(payload);

        Assert.Equal(TransportWireSession.EncryptedFlag, outbound.Flags);
        Assert.Equal(payload, server.Decode(outbound.Data, outbound.Flags));
    }

    [Fact]
    public void CapabilityMismatch_MustFailInsteadOfDowngrading()
    {
        var clientOptions = new TcpTransportOptions { UseCompression = true };
        var serverOptions = new TcpTransportOptions();
        var offer = TransportWireNegotiator.CreateClientOffer(clientOptions);

        var accepted = TransportWireNegotiator.TryAcceptServerOffer(
            serverOptions,
            TransportWireNegotiator.SerializeOffer(offer),
            out _,
            out _,
            out var reason);

        Assert.False(accepted);
        Assert.Contains("能力不匹配", reason);
    }

    [Fact]
    public void RotationWindow_MustAcceptRetainedOldKeyAndUseNewKeyForNewOffers()
    {
        var oldKey = Key(21, 0x21);
        var newKey = Key(22, 0x22);
        var clientProvider = new TestKeyProvider(oldKey);
        var serverProvider = new TestKeyProvider(newKey, oldKey);
        var (oldClient, oldServer) = Negotiate(
            SecureOptions(clientProvider),
            SecureOptions(serverProvider));
        var oldPayload = oldClient.Encode(new byte[2048]);
        Assert.Equal(new byte[2048], oldServer.Decode(oldPayload.Data, oldPayload.Flags));

        clientProvider.SetCurrent(newKey);
        clientProvider.Add(newKey);
        var (newClient, newServer) = Negotiate(
            SecureOptions(clientProvider),
            SecureOptions(serverProvider));
        var newPayload = newClient.Encode(new byte[2048]);
        Assert.Equal(new byte[2048], newServer.Decode(newPayload.Data, newPayload.Flags));
    }

    private static (TransportWireSession Client, TransportWireSession Server) Negotiate(
        TransportOptions clientOptions,
        TransportOptions serverOptions)
    {
        var offer = TransportWireNegotiator.CreateClientOffer(clientOptions);
        Assert.True(TransportWireNegotiator.TryAcceptServerOffer(
            serverOptions,
            TransportWireNegotiator.SerializeOffer(offer),
            out var response,
            out var server,
            out var serverReason), serverReason);
        Assert.True(TransportWireNegotiator.TryCompleteClient(
            clientOptions,
            offer,
            response,
            out var client,
            out var clientReason), clientReason);
        return (client!, server!);
    }

    private static TcpTransportOptions SecureOptions(ITransportEncryptionKeyProvider provider)
        => new()
        {
            UseCompression = true,
            UseEncryption = true,
            EncryptionKeyProvider = provider,
            CompressionThreshold = 256
        };

    private static TransportEncryptionKey Key(uint id, byte fill)
        => new(id, Enumerable.Repeat(fill, 32).ToArray());

    private sealed class TestKeyProvider : ITransportEncryptionKeyProvider
    {
        private readonly Dictionary<uint, TransportEncryptionKey> _keys;
        private TransportEncryptionKey _current;

        public TestKeyProvider(TransportEncryptionKey current, params TransportEncryptionKey[] retained)
        {
            _current = current;
            _keys = retained.Append(current).ToDictionary(key => key.KeyId);
        }

        public TransportEncryptionKey GetCurrentKey() => _current;

        public bool TryGetKey(uint keyId, out TransportEncryptionKey key)
            => _keys.TryGetValue(keyId, out key);

        public void SetCurrent(TransportEncryptionKey key) => _current = key;

        public void Add(TransportEncryptionKey key) => _keys[key.KeyId] = key;
    }
}
