using Azure;
using Azure.Core.Pipeline;
using AzureSearchClientOptions = Azure.Search.Documents.SearchClientOptions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.AzureAISearch.Tests;

/// <summary>
/// <see cref="AzureAISearchVectorStore"/>'s count of chunks missing a metadata key (#1162),
/// against the local simulator, because the work is the OData <c>not any()</c> filter and
/// <c>$count</c>.
/// </summary>
[Collection("AzureAISearch")]
public class AzureAISearchMetadataCountTests : IAsyncLifetime
{
    private readonly IContainer _simulator = new ContainerBuilder(ContainerImages.For("ghcr.io/ellerbach/azure-ai-search-simulator"))
        .WithPortBinding(8080, true)
        .WithPortBinding(8443, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Now listening on:"))
        .Build();

    private AzureAISearchVectorStore _sut = null!;
    private readonly string _indexName = $"ragnet-count-{Guid.CreateVersion7():N}"[..24];
    private Uri _endpoint = null!;
    private AzureKeyCredential _credential = null!;
    private AzureSearchClientOptions _clientOptions = null!;

    public async ValueTask InitializeAsync()
    {
        await SimulatorStart.StartAsync(_simulator, TestContext.Current.CancellationToken);
        var httpsPort = _simulator.GetMappedPublicPort(8443);

        var httpHandler = new HttpClientHandler
        {
#pragma warning disable MA0039 // Do not write your own certificate validation method — intentional for local test simulator
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
#pragma warning restore MA0039
        };

        _endpoint = new Uri($"https://localhost:{httpsPort}");
        _credential = new AzureKeyCredential("admin-key-12345");
        _clientOptions = new AzureSearchClientOptions { Transport = new HttpClientTransport(httpHandler) };

        _sut = new AzureAISearchVectorStore(
            _endpoint,
            _indexName,
            _credential,
            vectorDimensions: 3,
            clientOptions: _clientOptions);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _simulator.DisposeAsync();
    }

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, params (string Key, string Value)[] metadata)
    {
        var dict = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            dict[key] = value;
        return new EmbeddedChunk
        {
            Chunk = new TextChunk
            {
                DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex, Text = "t", Metadata = dict,
            },
            Embedding = new ReadOnlyMemory<float>([1f, 0f, 0f]),
        };
    }

    private async Task StoreAndSettleAsync(EmbeddedChunk[] chunks, CancellationToken ct)
    {
        await _sut.StoreAsync(chunks, ct);
        await SearchIndexSettle.WaitUntilAsync(
            $"all {chunks.Length} chunks are searchable",
            async () => (await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 100 }, ct)).Count == chunks.Length,
            ct);
    }

    [Fact]
    public async Task CountChunksMissingKey_CountsOnlyChunksWithoutTheKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await StoreAndSettleAsync(
        [
            Chunk("a", 0),
            Chunk("a", 1, ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "wiki")),
        ], ct);

        IChunkMetadataCountable countable = _sut;

        Assert.True(countable.SupportsMetadataCount);
        Assert.Equal(2L, await countable.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        await StoreAndSettleAsync(
        [
            Chunk("a", 0, ("source", "wiki")),
            Chunk("a", 1, ("source", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "mail")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["source"] = "wiki" };

        Assert.Equal(1L, await _sut.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_BeforeTheIndexExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(0L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.False(await _sut.CollectionExistsAsync(_indexName, ct));
    }
}
