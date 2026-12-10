using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

/// <summary>
/// <see cref="ISparseSearchable.DeleteSparseVectorsAsync(string, int, int, CancellationToken)"/>: its
/// default on a store that predates it, and <see cref="InMemoryVectorStore"/>'s implementation (#1215).
/// </summary>
public class DeleteSparseVectorsTests
{
    private static readonly SparseVector Sparse = new() { Indices = new[] { 7 }, Values = new[] { 1f } };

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

    private static async Task<string[]> SparseHitsAsync(InMemoryVectorStore store) =>
        [.. (await store.SearchSparseAsync(Sparse, new SearchOptions { TopK = 20 }, TestContext.Current.CancellationToken))
            .Select(r => $"{r.Chunk.DocumentId.Value}#{r.Chunk.ChunkIndex}")
            .Order(StringComparer.Ordinal)];

    [Fact]
    public void AStoreThatPredatesTheMemberReportsNoSupport()
    {
        ISparseSearchable store = new PlainSparseStore();

        Assert.False(store.SupportsDeleteSparseVectors);
    }

    [Fact]
    public void AStoreThatPredatesTheMemberDoesNotClaimItsDenseWriteReplacesSparseVectors()
    {
        ISparseSearchable store = new PlainSparseStore();

        Assert.False(store.DenseWriteReplacesSparseVectors);
    }

    /// <summary>The in-memory store keeps sparse entries apart from dense ones.</summary>
    [Fact]
    public void TheInMemoryStoresDenseWriteKeepsSparseVectors()
    {
        using var store = new InMemoryVectorStore();

        Assert.False(((ISparseSearchable)store).DenseWriteReplacesSparseVectors);
    }

    /// <summary>
    /// The replacement helper asks a store that holds sparse vectors, but a decorator forwards the
    /// question to whatever it wraps: a dense-only store has no sparse vector for a write to replace.
    /// </summary>
    [Fact]
    public void ADenseOnlyStoreHasNoSparseVectorForAWriteToReplace()
    {
        var federation = new FederatedVectorStore(
            [new DenseOnlyStore(), new DenseOnlyStore()], new FederatedStoreOptions());

        Assert.False(DocumentReplacement.DenseWriteReplacesSparseVectors(new DenseOnlyStore()));
        Assert.False(DocumentReplacement.DenseWriteReplacesSparseVectors(federation));
    }

    [Fact]
    public async Task AStoreThatPredatesTheMemberThrowsNotSupported()
    {
        ISparseSearchable store = new PlainSparseStore();

        await Assert.ThrowsAsync<NotSupportedException>(
            () => store.DeleteSparseVectorsAsync("doc", 0, 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheInMemoryStoreReportsSupport()
    {
        using var store = new InMemoryVectorStore();

        Assert.True(((ISparseSearchable)store).SupportsDeleteSparseVectors);
    }

    /// <summary>
    /// The range's sparse vectors go, both bounds included, and its dense vectors stay: the
    /// replacement has just written them.
    /// </summary>
    [Fact]
    public async Task TheRangesSparseVectorsGoAndItsDenseVectorsStay()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var all = new[] { Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1), Chunk("doc", 2), Chunk("other", 0) };
        await store.StoreAsync(all, ct);
        await store.StoreSparseAsync([.. all.Select(c => (c, Sparse))], ct);

        await store.DeleteSparseVectorsAsync("doc", 0, 1, ct);

        Assert.Equal(["doc#-1", "doc#2", "other#0"], await SparseHitsAsync(store));
        var dense = await store.GetChunksAsync(
            [new ChunkKey("doc", -1), new ChunkKey("doc", 0), new ChunkKey("doc", 1), new ChunkKey("doc", 2)], ct);
        Assert.Equal(4, dense.Count);
    }

    /// <summary>A chunk held only as a sparse vector has nothing left, and is gone.</summary>
    [Fact]
    public async Task AChunkHeldOnlyAsASparseVectorIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreSparseAsync([(Chunk("doc", 0), Sparse)], ct);

        await store.DeleteSparseVectorsAsync("doc", 0, 0, ct);

        Assert.Empty(await store.GetChunksAsync([new ChunkKey("doc", 0)], ct));
        Assert.Empty(await SparseHitsAsync(store));
    }

    [Fact]
    public async Task AnEmptyStoreClearsNothingWithoutError()
    {
        using var store = new InMemoryVectorStore();

        await store.DeleteSparseVectorsAsync("doc", int.MinValue, int.MaxValue, TestContext.Current.CancellationToken);

        Assert.Empty(await SparseHitsAsync(store));
    }

    [Fact]
    public async Task ARangeWhoseBoundsAreReversedThrows()
    {
        using var store = new InMemoryVectorStore();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.DeleteSparseVectorsAsync("doc", 1, 0, TestContext.Current.CancellationToken));
    }

    private sealed class DenseOnlyStore : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>([]);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class PlainSparseStore : ISparseSearchable
    {
        public Task StoreSparseAsync(
            IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
            SparseVector query, SearchOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>([]);
    }
}
