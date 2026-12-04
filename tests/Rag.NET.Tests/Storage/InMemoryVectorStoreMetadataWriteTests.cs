using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

public class InMemoryVectorStoreMetadataWriteTests
{
    private static readonly SparseVector Sparse = new() { Indices = new int[] { 1 }, Values = new float[] { 1f } };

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

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private static async Task<Dictionary<string, string?>> RolesByDocument(InMemoryVectorStore store, CancellationToken ct)
    {
        var results = await store.SearchAsync(new float[] { 1f, 0f }, new() { TopK = 100 }, ct);
        return results.ToDictionary(
            r => $"{r.Chunk.DocumentId.Value}/{r.Chunk.ChunkIndex}",
            r => r.Chunk.Metadata.TryGetValue("allowed_roles", out var v) ? v.ToString() : null,
            StringComparer.Ordinal);
    }

    [Fact]
    public async Task SetChunkMetadata_FillsOnlyChunksWithoutTheKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Chunk("a", 0), Chunk("a", 1, ("allowed_roles", "sales")), Chunk("b", 0)], ct);

        IChunkMetadataWritable writable = store;

        Assert.True(writable.SupportsMetadataWrite);
        Assert.Equal(2, await writable.SetChunkMetadataAsync("allowed_roles", "hr", filter: null, overwrite: false, ct));

        var roles = await RolesByDocument(store, ct);
        Assert.Equal("hr", roles["a/0"]);
        Assert.Equal("sales", roles["a/1"]);
        Assert.Equal("hr", roles["b/0"]);
    }

    [Fact]
    public async Task SetChunkMetadata_WithOverwrite_ReplacesADifferentValueButNotAnEqualOne()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Chunk("a", 0, ("allowed_roles", "sales")), Chunk("a", 1, ("allowed_roles", "hr")), Chunk("b", 0)], ct);

        Assert.Equal(2, await store.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));

        var roles = await RolesByDocument(store, ct);
        Assert.All(roles.Values, v => Assert.Equal("hr", v));
    }

    [Fact]
    public async Task SetChunkMetadata_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Chunk("a", 0, ("provider_id", "wiki")), Chunk("b", 0, ("provider_id", "mail"))], ct);

        Assert.Equal(1, await store.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), false, ct));

        var roles = await RolesByDocument(store, ct);
        Assert.Equal("hr", roles["a/0"]);
        Assert.Null(roles["b/0"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountChunksToSet_MatchesWhatTheWriteThenChanges_AndChangesNothing(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
        [
            Chunk("a", 0, ("provider_id", "wiki")),
            Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")),
            Chunk("a", 2, ("provider_id", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("provider_id", "mail")),
        ], ct);
        var filter = Filter("provider_id", "wiki");

        var predicted = await store.CountChunksToSetAsync("allowed_roles", "hr", filter, overwrite, ct);

        Assert.Equal(overwrite ? 2 : 1, predicted);
        Assert.Equal(2, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(predicted, await store.SetChunkMetadataAsync("allowed_roles", "hr", filter, overwrite, ct));
        Assert.Equal(0, await store.CountChunksToSetAsync("allowed_roles", "hr", filter, overwrite, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_UpdatesTheSparseCopy_AndCountsAnIdentityOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var both = Chunk("both", 0);
        await store.StoreAsync([both], ct);
        await store.StoreSparseAsync([(both, Sparse), (Chunk("sparse-only", 0), Sparse)], ct);

        Assert.Equal(2, await store.CountChunksToSetAsync("allowed_roles", "hr", null, false, ct));
        Assert.Equal(2, await store.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct));

        var sparseHits = await store.SearchSparseAsync(Sparse, new() { TopK = 10 }, ct);
        Assert.Equal(2, sparseHits.Count);
        Assert.All(sparseHits, h => Assert.Equal("hr", h.Chunk.Metadata["allowed_roles"].ToString()));
        Assert.Equal(0, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_DoesNotMutateTheChunkTheCallerStored()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var stored = Chunk("a", 0);
        await store.StoreAsync([stored], ct);

        await store.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct);

        Assert.False(stored.Chunk.Metadata.ContainsKey("allowed_roles"));
    }

    [Fact]
    public async Task SetChunkMetadata_EmptyStore_IsZero()
    {
        using var store = new InMemoryVectorStore();
        Assert.Equal(0, await store.SetChunkMetadataAsync("allowed_roles", "hr", null, false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SetChunkMetadata_RejectsAnEmptyKey()
    {
        using var store = new InMemoryVectorStore();
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.SetChunkMetadataAsync("", "hr", null, false, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.CountChunksToSetAsync("", "hr", null, false, TestContext.Current.CancellationToken));
    }
}
