using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

/// <summary>
/// <see cref="IVectorStore.DeleteByDocumentIdAsync(string, int, CancellationToken)"/>: its default
/// on a store that predates it, and <see cref="InMemoryVectorStore"/>'s implementation (#1211).
/// </summary>
public class DeleteFromChunkIndexTests
{
    private static EmbeddedChunk Chunk(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk
        {
            Text = $"{documentId}-{chunkIndex}",
            DocumentId = new DocumentId(documentId),
            ChunkIndex = chunkIndex,
        },
        Embedding = new float[] { 1f, 0f },
    };

    private static ChunkKey[] Keys(string documentId, int count) =>
        [.. Enumerable.Range(-4, count + 4).Select(i => new ChunkKey(documentId, i))];

    private static async Task<int[]> StoredIndicesAsync(InMemoryVectorStore store, string documentId, int upTo)
    {
        var chunks = await store.GetChunksAsync(Keys(documentId, upTo), TestContext.Current.CancellationToken);
        return [.. chunks.Select(c => c.ChunkIndex).Order()];
    }

    [Fact]
    public void AStoreThatPredatesTheOverloadReportsNoSupport()
    {
        IVectorStore store = new PlainStore();

        Assert.False(store.SupportsDeleteFromChunkIndex);
    }

    [Fact]
    public async Task AStoreThatPredatesTheOverloadThrowsNotSupported()
    {
        IVectorStore store = new PlainStore();

        await Assert.ThrowsAsync<NotSupportedException>(
            () => store.DeleteByDocumentIdAsync("doc", 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheInMemoryStoreReportsSupport()
    {
        using var store = new InMemoryVectorStore();

        Assert.True(((IVectorStore)store).SupportsDeleteFromChunkIndex);
    }

    [Fact]
    public async Task ItRemovesTheIndicesAtAndAboveTheBoundAndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
            [Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1), Chunk("doc", 2), Chunk("doc", 3), Chunk("other", 3)], ct);

        await store.DeleteByDocumentIdAsync("doc", 2, ct);

        var kept = await StoredIndicesAsync(store, "doc", 4);
        var other = await StoredIndicesAsync(store, "other", 4);
        Assert.Equal(new[] { -1, 0, 1 }, kept);
        Assert.Equal(new[] { 3 }, other);
    }

    /// <summary>
    /// Chunk indices can be negative, graph chunks' are, and the whole-document delete takes those
    /// too.
    /// </summary>
    [Fact]
    public async Task TheWholeDocumentDeleteRemovesNegativeIndicesToo()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Chunk("doc", -2), Chunk("doc", 0), Chunk("doc", 1)], ct);

        await store.DeleteByDocumentIdAsync("doc", ct);

        Assert.Empty(await StoredIndicesAsync(store, "doc", 2));
    }

    [Fact]
    public async Task ItRemovesTheTailFromSparseSearchToo()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var sparse = new SparseVector { Indices = new[] { 7 }, Values = new[] { 1f } };
        await store.StoreSparseAsync([(Chunk("doc", 0), sparse), (Chunk("doc", 1), sparse)], ct);

        await store.DeleteByDocumentIdAsync("doc", 1, ct);

        var results = await store.SearchSparseAsync(sparse, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal(0, Assert.Single(results).Chunk.ChunkIndex);
    }

    [Fact]
    public async Task ANegativeBoundRemovesTheNegativeIndicesAtOrAboveIt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Chunk("doc", -2), Chunk("doc", -1), Chunk("doc", 0)], ct);

        await store.DeleteByDocumentIdAsync("doc", -1, ct);

        var kept = await StoredIndicesAsync(store, "doc", 1);
        Assert.Equal(new[] { -2 }, kept);
    }

    [Fact]
    public async Task AnEmptyStoreDeletesNothingWithoutError()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();

        await store.DeleteByDocumentIdAsync("doc", 3, ct);
        await store.DeleteByDocumentIdAsync("doc", ct);

        Assert.Empty(await StoredIndicesAsync(store, "doc", 4));
    }

    [Fact]
    public void AStoreThatPredatesTheRangeOverloadReportsNoSupport()
    {
        IVectorStore store = new PlainStore();

        Assert.False(store.SupportsDeleteChunkIndexRange);
    }

    [Fact]
    public async Task AStoreThatPredatesTheRangeOverloadThrowsNotSupported()
    {
        IVectorStore store = new PlainStore();

        await Assert.ThrowsAsync<NotSupportedException>(
            () => store.DeleteByDocumentIdAsync("doc", -3, -2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheInMemoryStoreReportsRangeSupport()
    {
        using var store = new InMemoryVectorStore();

        Assert.True(((IVectorStore)store).SupportsDeleteChunkIndexRange);
    }

    /// <summary>
    /// The trims around a new version (#1213): below a graph chunk set's lowest index, and above a
    /// document's highest. Both bounds are included, and every other index stays.
    /// </summary>
    [Fact]
    public async Task ARangeDeleteRemovesTheIndicesBetweenTheBoundsAndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
            [Chunk("doc", -4), Chunk("doc", -3), Chunk("doc", -2), Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1),
                Chunk("doc", 2), Chunk("other", -3)], ct);

        await store.DeleteByDocumentIdAsync("doc", int.MinValue, -3, ct);
        await store.DeleteByDocumentIdAsync("doc", 2, int.MaxValue, ct);

        Assert.Equal(new[] { -2, -1, 0, 1 }, await StoredIndicesAsync(store, "doc", 4));
        Assert.Equal(new[] { -3 }, await StoredIndicesAsync(store, "other", 4));
    }

    [Fact]
    public async Task ARangeDeleteRemovesTheRangeFromSparseSearchToo()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var sparse = new SparseVector { Indices = new[] { 7 }, Values = new[] { 1f } };
        await store.StoreSparseAsync([(Chunk("doc", -2), sparse), (Chunk("doc", -1), sparse)], ct);

        await store.DeleteByDocumentIdAsync("doc", int.MinValue, -2, ct);

        var results = await store.SearchSparseAsync(sparse, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal(-1, Assert.Single(results).Chunk.ChunkIndex);
    }

    [Fact]
    public async Task ARangeWhoseBoundsAreReversedThrows()
    {
        using var store = new InMemoryVectorStore();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.DeleteByDocumentIdAsync("doc", 1, 0, TestContext.Current.CancellationToken));
    }

    private sealed class PlainStore : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>([]);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
