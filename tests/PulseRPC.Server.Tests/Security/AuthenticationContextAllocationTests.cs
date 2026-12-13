using FluentAssertions;
using PulseRPC.Server.Security;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Security;

public sealed class AuthenticationContextAllocationTests
{
    private static object? _allocationSink;
    private readonly ITestOutputHelper _output;

    public AuthenticationContextAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthenticationWithoutProperties_DoesNotAllocateADictionary(bool clear)
    {
        const int iterations = 1024;
        MeasureAuthenticationAllocations(clear, 256);

        var bytesPerContext = (double)MeasureAuthenticationAllocations(clear, iterations) / iterations;
        _output.WriteLine($"clear={clear}: {bytesPerContext:F2} B/context, budget=256 B/context");

        // The context and its existing synchronization object fit comfortably in
        // this budget. An unused ConcurrentDictionary and its tables/locks do not.
        bytesPerContext.Should().BeLessThanOrEqualTo(256,
            "constructing, authenticating and clearing a context without accessing Properties " +
            "must not allocate the optional property dictionary");
    }

    [Fact]
    public async Task Properties_ConcurrentFirstAccessSharesOneDictionary()
    {
        var context = new AuthenticationContext("connection");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accesses = Enumerable.Range(0, 32).Select(index => Task.Run(async () =>
        {
            await start.Task;
            var properties = context.Properties;
            properties[index.ToString()] = index;
            return properties;
        })).ToArray();

        start.SetResult();
        var dictionaries = await Task.WhenAll(accesses).WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var dictionary in dictionaries)
            dictionary.Should().BeSameAs(context.Properties);
        context.Properties.Should().HaveCount(accesses.Length);
        for (var index = 0; index < accesses.Length; index++)
            context.Properties[index.ToString()].Should().Be(index);
    }

    [Fact]
    public void Properties_AreIndependentBetweenContexts()
    {
        var first = new AuthenticationContext("first");
        var second = new AuthenticationContext("second");
        first.Clear();

        first.Properties["scope"] = "first";
        second.Properties["scope"] = "second";

        first.Properties.Should().NotBeSameAs(second.Properties);
        first.Clear();
        first.Properties.Should().BeEmpty();
        second.Properties.Should().Contain("scope", "second");
    }

    [Fact]
    public void Clear_EmptiesExistingDictionaryWithoutReplacingHeldReference()
    {
        var context = new AuthenticationContext("connection");
        context.SetClientAuthentication("user", "User", "token");
        var heldProperties = context.Properties;
        heldProperties["before-clear"] = "value";

        context.Clear();

        context.IsAuthenticated.Should().BeFalse();
        context.Identity.Should().BeNull();
        context.Name.Should().BeNull();
        context.Token.Should().BeNull();
        context.Properties.Should().BeSameAs(heldProperties).And.BeEmpty();
        heldProperties["after-clear"] = "retained-reference";
        context.Properties.Should().Contain("after-clear", "retained-reference");

        context.SetClientAuthentication("next-user", "Next User");
        context.Properties.Should().BeSameAs(heldProperties);
        context.Clear();
        heldProperties.Should().BeEmpty();
    }

    private static long MeasureAuthenticationAllocations(bool clear, int iterations)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            var context = new AuthenticationContext("connection");
            context.SetClientAuthentication("user", "User", "token");
            if (clear)
                context.Clear();
            Volatile.Write(ref _allocationSink, context);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Volatile.Write(ref _allocationSink, null);
        return allocated;
    }
}
