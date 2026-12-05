using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Qdrant.Client;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.Qdrant.Tests;

/// <summary>
/// <see cref="QdrantVectorStore"/>'s count of chunks missing a metadata key (#1162), against a
/// real Qdrant, because the work is the <c>IsEmpty</c> condition on the <c>meta_*</c> payload.
/// </summary>
public class QdrantMetadataCountTests : IAsyncLifetime
{
    private readonly IContainer _qdrant = new ContainerBuilder(ContainerImages.For("qdrant/qdrant"))
        .WithPortBinding(6334, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Qdrant gRPC listening on 6334"))
        .Build();

    private const string CollectionName = "count-collection";

    private QdrantVectorStore _sut = null!;
    private int _port;

    public async ValueTask InitializeAsync()
    {
        await _qdrant.StartAsync(TestContext.Current.CancellationToken);
        _port = _qdrant.GetMappedPublicPort(6334);
        _sut = new QdrantVectorStore("localhost", _port, CollectionName, vectorDimensions: 3);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _qdrant.DisposeAsync();
    }

    internal static EmbeddedChunk Chunk(string documentId, int chunkIndex, params (string Key, string Value)[] metadata)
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

    [Fact]
    public async Task CountChunksMissingKey_CountsOnlyChunksWithoutTheKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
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
        await _sut.StoreAsync(
        [
            Chunk("a", 0, ("source", "wiki")),
            Chunk("a", 1, ("source", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "mail")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["source"] = "wiki" };

        Assert.Equal(1L, await _sut.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_TreatsADottedKeyAsOneKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source.store", "wiki")), Chunk("b", 0)], ct);

        Assert.Equal(1L, await _sut.CountChunksMissingKeyAsync("source.store", null, ct));

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["source.store"] = "wiki" };
        Assert.Equal(1L, await _sut.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_BeforeTheCollectionExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(0L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));

        using var client = new QdrantClient("localhost", _port);
        Assert.False(await client.CollectionExistsAsync(CollectionName, ct));
    }
}
