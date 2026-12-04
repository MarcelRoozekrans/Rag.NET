using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

public class InMemoryVectorStoreMetadataCountTests
{
    private static EmbeddedChunk Chunk(string docId, int index, params (string Key, string Value)[] metadata)
    {
        var dict = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            dict[key] = value;
        return new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "t", DocumentId = new DocumentId(docId), ChunkIndex = index, Metadata = dict },
            Embedding = new float[] { 1f, 0f },
        };
    }

    [Fact]
    public async Task CountChunksMissingKey_CountsOnlyChunksWithoutTheKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
        [
            Chunk("a", 0),
            Chunk("a", 1, ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "wiki")),
        ], ct);

        IChunkMetadataCountable countable = store;

        Assert.True(countable.SupportsMetadataCount);
        Assert.Equal(2, await countable.CountChunksMissingKeyAsync("allowed_roles", filter: null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
        [
            Chunk("a", 0, ("source", "wiki")),
            Chunk("a", 1, ("source", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "mail")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["source"] = "wiki" };

        Assert.Equal(1, await store.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_EmptyStore_IsZero()
    {
        using var store = new InMemoryVectorStore();
        Assert.Equal(0, await store.CountChunksMissingKeyAsync("allowed_roles", null, TestContext.Current.CancellationToken));
    }
}
