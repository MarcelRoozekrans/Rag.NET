using Rag.NET.Abstractions;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Pinecone.Tests;

/// <summary>
/// <see cref="PineconeVectorStore"/>'s count of chunks missing a metadata key (#1162), against
/// Pinecone Local, because the work is paging the namespace with <c>list</c> and <c>fetch</c>.
/// </summary>
/// <remarks>
/// One index for the whole class, deleted in teardown, as in <c>PineconeChunkLookupTests</c>:
/// Pinecone Local has ten data-plane ports, so each test uses its own namespace instead of its own
/// index.
/// </remarks>
[Collection("PineconeLocal")]
public class PineconeMetadataCountTests : IAsyncLifetime
{
    private readonly PineconeContainerFixture _fixture;
    private readonly string _indexName = $"count-{Guid.CreateVersion7():N}";
    private PineconeVectorStore _admin = null!;

    public PineconeMetadataCountTests(PineconeContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        _admin = CreateStore(_indexName, @namespace: null);
        await _admin.CreateCollectionAsync(_indexName, 3, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _admin.DeleteCollectionAsync(_indexName, TestContext.Current.CancellationToken);
        _admin.Dispose();
    }

    private PineconeVectorStore CreateStore(string indexName, string? @namespace) =>
        new(new PineconeOptions
        {
            ApiKey = "pclocal", // Pinecone Local ignores API keys but the client requires one.
            IndexName = indexName,
            VectorDimensions = 3,
            Endpoint = _fixture.Endpoint,
            Namespace = @namespace,
        });

    private PineconeVectorStore CreateStore() => CreateStore(_indexName, $"ns-{Guid.CreateVersion7():N}");

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, params (string Key, MetadataValue Value)[] metadata)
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
        using var store = CreateStore();
        await store.StoreAsync(
        [
            Chunk("a", 0),
            Chunk("a", 1, ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "wiki")),
        ], ct);

        IChunkMetadataCountable countable = store;

        Assert.True(countable.SupportsMetadataCount);
        Assert.Equal(2L, await countable.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_AppliesTheFilterWithTypedEquality()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        await store.StoreAsync(
        [
            Chunk("a", 0, ("source", "wiki"), ("tier", 3)),
            Chunk("a", 1, ("source", "wiki"), ("tier", 3), ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "mail"), ("tier", 3)),
            Chunk("b", 1, ("source", "wiki")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
        {
            ["source"] = "wiki",
            ["tier"] = 3,
        };
        var stringFilter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
        {
            ["source"] = "wiki",
            ["tier"] = "3",
        };

        Assert.Equal(1L, await store.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("allowed_roles", stringFilter, ct));
    }

    /// <summary>
    /// The pipeline writes <c>document_id</c> into every chunk's metadata, so a count filtered on it
    /// must see it, and so must a lookup.
    /// </summary>
    [Fact]
    public async Task CountChunksMissingKey_SeesTheDocumentIdMetadataEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        await store.StoreAsync(
        [
            Chunk("a", 0, ("document_id", "a")),
            Chunk("a", 1, ("document_id", "a"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("document_id", "b")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["document_id"] = "a" };

        Assert.Equal(1L, await store.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("document_id", null, ct));
        var found = Assert.Single(await store.GetChunksAsync([new ChunkKey("a", 0)], ct));
        Assert.Equal((MetadataValue)"a", found.Metadata["document_id"]);
    }

    /// <summary>
    /// The <c>document_id</c> entry is the chunk's identity, so it reads back as a string even when
    /// the id looks like the store's date sentinel.
    /// </summary>
    [Fact]
    public async Task ADocumentIdShapedLikeADateSentinel_ReadsBackAsAString()
    {
        var ct = TestContext.Current.CancellationToken;
        const string documentId = "$date:2026-01-01T00:00:00.0000000+00:00";
        using var store = CreateStore();
        await store.StoreAsync([Chunk(documentId, 0, ("document_id", documentId))], ct);

        var found = Assert.Single(await store.GetChunksAsync([new ChunkKey(documentId, 0)], ct));

        Assert.Equal(MetadataValueKind.String, found.Metadata["document_id"].Kind);
        Assert.Equal((MetadataValue)documentId, found.Metadata["document_id"]);
    }

    /// <summary>A key repeated across fetch batches still returns its chunk once.</summary>
    [Fact]
    public async Task GetChunks_WithARepeatedKeyAcrossFetchBatches_ReturnsTheChunkOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        store.FetchBatchSize = 1;
        await store.StoreAsync([Chunk("a", 0)], ct);

        var found = await store.GetChunksAsync([new ChunkKey("a", 0), new ChunkKey("a", 0)], ct);

        Assert.Single(found);
    }

    [Fact]
    public async Task CountChunksMissingKey_ReadsEveryPage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        store.ScanPageSize = 4;
        store.FetchBatchSize = 3;
        await store.StoreAsync([Chunk("a", 0), Chunk("a", 1), Chunk("a", 2), Chunk("a", 3), Chunk("a", 4)], ct);

        Assert.Equal(5L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_BeforeTheIndexExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var indexName = $"absent-{Guid.CreateVersion7():N}";
        using var store = CreateStore(indexName, @namespace: null);

        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.False(await store.CollectionExistsAsync(indexName, ct));
    }
}
