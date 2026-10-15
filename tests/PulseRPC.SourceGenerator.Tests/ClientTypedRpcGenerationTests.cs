using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace PulseRPC.SourceGenerator.Tests;

public sealed class ClientTypedRpcGenerationTests
{
    private const string Source = """
        #nullable enable
        using System.Threading;
        using System.Threading.Tasks;
        using PulseRPC;
        namespace TypedRpcContract
        {
            [Channel("GameServer")]
            public interface IGameHub : IPulseHub
            {
                Task<string?> QueryAsync(int id, CancellationToken cancellationToken = default);
                ValueTask<int> MoveAsync(int x, int y, CancellationToken cancellationToken = default);
                Task<int> CountAsync();
                Task NotifyAsync(int id, CancellationToken cancellationToken = default);
                Task<string> EchoAsync(string text);
                Task SendNameAsync(string text);
            }
            [PulseClientGeneration(typeof(IGameHub))]
            public partial class ClientRegistrar { }
        }
        """;

    [Fact]
    public void GeneratedProxy_MustDelegateTypedLifetimeToRuntime_WithoutBorrowingLegacyWriters()
    {
        var compilation = ProtocolIdConsistencyTestsHelpers.CreateCompilation(Source);
        var result = ProtocolIdConsistencyTestsHelpers.RunClientGeneratorRaw(compilation);
        var generated = string.Join("\n", result.Results.SelectMany(value => value.GeneratedSources)
            .Where(value => !value.HintName.EndsWith("AotPreservation.g.cs", StringComparison.Ordinal))
            .Select(value => value.SourceText.ToString()));

        generated.Should().Contain("ClientRpc.InvokeAsync<int, string?>");
        generated.Should().Contain("ClientRpc.InvokeAsync<(int, int), int>");
        generated.Should().Contain("ClientRpc.InvokeAsync<PulseRPC.EmptyResponse, int>");
        generated.Should().Contain("ClientRpc.SendAsync<int>");
        generated.Should().Contain("\"GameHub\"");
        generated.Should().Contain("cancellationToken: cancellationToken");
        generated.Should().NotContain("RentSerializationBuffer");
        generated.Should().NotContain("ArrayBufferWriter");
        generated.Should().NotContain("InvokeHubRawAsync");
        generated.Should().NotContain("(id, cancellationToken)");
    }

    [Fact]
    public void TypedProxy_MustCompileWithCSharp9IncludingNullableTupleAndEmptyRequests()
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp9);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(IPulseHub).Assembly.Location)
            .Append(typeof(PulseRPC.Client.GatewayClientChannelExtensions).Assembly.Location)
            .Append(typeof(MemoryPack.MemoryPackSerializer).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("TypedRpcGeneratedCompilation",
            new[] { CSharpSyntaxTree.ParseText(Source, options) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic>
                {
                    ["CS8604"] = ReportDiagnostic.Error,
                    ["CS8625"] = ReportDiagnostic.Error
                }));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new global::PulseRPC.Generator.ServiceProxyGenerator().AsSourceGenerator() }, parseOptions: options);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        diagnostics.Where(value => value.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics().Where(value => value.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }
}
