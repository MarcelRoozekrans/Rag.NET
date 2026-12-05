using Rag.NET.Abstractions;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Weaviate.Tests;

/// <summary>
/// <see cref="WeaviateVectorStore"/>'s count of chunks missing a metadata key (#1162), against a
/// real Weaviate, because the work is paging the class with its cursor.
/// </summary>
[Collection("Weaviate")]
public class WeaviateMetadataCountTests
{
    private readonly WeaviateContainerFixture _fixture;

    public WeaviateMetadataCountTests(WeaviateContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private WeaviateVectorStore CreateStore(string className) =>
        new(new WeaviateOptions
        {
            Endpoint = _fixture.Endpoint,
            ClassName = className,
            VectorDimensions = 3,
        });

    private static string UniqueClassName() => $"Count{Guid.CreateVersion7():N}";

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
    public async Task CountChunksMissingKey_BeforeTheClassExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var className = UniqueClassName();
        using var store = CreateStore(className);

        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.False(await store.CollectionExistsAsync(className, ct));
    }
}
