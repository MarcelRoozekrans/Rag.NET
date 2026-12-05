using Rag.NET.Abstractions;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Chroma.Tests;

/// <summary>
/// <see cref="ChromaVectorStore"/>'s count of chunks missing a metadata key (#1162), against a
/// real Chroma, because the work is paging the collection with <c>get</c> and an offset.
/// </summary>
[Collection("Chroma")]
public class ChromaMetadataCountTests
{
    private readonly ChromaContainerFixture _fixture;

    public ChromaMetadataCountTests(ChromaContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private ChromaVectorStore CreateStore(string collectionName) =>
        new(new ChromaOptions
        {
            Endpoint = _fixture.Endpoint,
            CollectionName = collectionName,
        });

    private static string UniqueClassName() => $"count-{Guid.CreateVersion7():N}";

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
        using var store = CreateStore(UniqueClassName());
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
        using var store = CreateStore(UniqueClassName());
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
        using var store = CreateStore(UniqueClassName());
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
        using var store = CreateStore(UniqueClassName());
        await store.StoreAsync([Chunk(documentId, 0, ("document_id", documentId))], ct);

        var found = Assert.Single(await store.GetChunksAsync([new ChunkKey(documentId, 0)], ct));

        Assert.Equal(MetadataValueKind.String, found.Metadata["document_id"].Kind);
        Assert.Equal((MetadataValue)documentId, found.Metadata["document_id"]);
    }

    [Fact]
    public async Task CountChunksMissingKey_ReadsEveryPage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore(UniqueClassName());
        store.ScanPageSize = 2;
        await store.StoreAsync([Chunk("a", 0), Chunk("a", 1), Chunk("a", 2), Chunk("a", 3), Chunk("a", 4)], ct);

        Assert.Equal(5L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_BeforeTheCollectionExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var className = UniqueClassName();
        using var store = CreateStore(className);

        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.False(await store.CollectionExistsAsync(className, ct));
    }
}
