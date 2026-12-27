using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Resilience.Tests;

/// <summary>
/// A replaced document's previous sparse vectors go, whichever way the resilience decorator and a
/// federation over a sparse-capable primary are stacked (#1213). A dense write does not replace a
/// sparse vector on the in-memory store, so the replacement clears them after writing first (#1215).
/// </summary>
public sealed class SparseHolderReplacementTests
{
    private static readonly SparseVector Sparse = new() { Indices = new[] { 7 }, Values = new[] { 1f } };

    private static EmbeddedChunk Embedded(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk { Text = $"{documentId}#{chunkIndex}", DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex },
        Embedding = new float[] { 0.5f },
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacingADocument_RemovesItsOldSparseVectors(bool resilienceOutside)
    {
        var ct = TestContext.Current.CancellationToken;
        using var primary = new InMemoryVectorStore();
        using var secondary = new InMemoryVectorStore();
        await primary.StoreSparseAsync([(Embedded("custom://set", 0), Sparse)], ct);
        IVectorStore store = resilienceOutside
            ? ResilientVectorStore.Create(
                new FederatedVectorStore([primary, secondary], new FederatedStoreOptions()), Polly.ResiliencePipeline.Empty)
            : new FederatedVectorStore(
                [ResilientVectorStore.Create(primary, Polly.ResiliencePipeline.Empty), secondary], new FederatedStoreOptions());
        var sut = new StorageBehavior { VectorStore = store, Bm25Index = new InMemoryBm25Index() };
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt" },
        };
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", 0));

        _ = await sut.HandleAsync(ctx, ct, (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        Assert.Empty(await primary.SearchSparseAsync(Sparse, new SearchOptions { TopK = 10 }, ct));
        Assert.Single(await primary.GetChunksAsync([new ChunkKey("custom://set", 0)], ct));
    }

    /// <summary>
    /// #1215 and #1230 through both stacks: the replaced document is written first, so a failed
    /// write keeps the standing version, where deleting first would have lost it. A store gets there
    /// by clearing sparse vectors after the write, or, without that clear, by a dense write that
    /// replaces them.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AFailedWriteKeepsTheStandingVersion(bool resilienceOutside, bool denseWriteReplacesSparse)
    {
        var ct = TestContext.Current.CancellationToken;
        using var primary = new InMemoryVectorStore();
        using var secondary = new InMemoryVectorStore();
        await primary.StoreAsync([Embedded("custom://set", 0)], ct);
        IVectorStore failing = new FailingSetWriteStore(primary, denseWriteReplacesSparse);
        IVectorStore store = resilienceOutside
            ? ResilientVectorStore.Create(
                new FederatedVectorStore([failing, secondary], new FederatedStoreOptions()), Polly.ResiliencePipeline.Empty)
            : new FederatedVectorStore(
                [ResilientVectorStore.Create(failing, Polly.ResiliencePipeline.Empty), secondary], new FederatedStoreOptions());

        var sut = new StorageBehavior { VectorStore = store, Bm25Index = new InMemoryBm25Index() };
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt" },
        };
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", 0));

        await Assert.ThrowsAsync<IOException>(async () => await sut.HandleAsync(
            ctx, ct, (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 })));

        Assert.Single(await primary.GetChunksAsync([new ChunkKey("custom://set", 0)], ct));
    }

    /// <summary>
    /// GraphRAG asks whether the document store and its own are one, and either can be wrapped
    /// (#1368). A federation's secondary takes no writes, so it does not count.
    /// </summary>
    [Fact]
    public void WritesThroughAnyStackOfWrappers_ReachTheSameStore()
    {
        using var primary = new InMemoryVectorStore();
        using var secondary = new InMemoryVectorStore();
        IVectorStore stacked = ResilientVectorStore.Create(
            new FederatedVectorStore(
                [ResilientVectorStore.Create(primary, Polly.ResiliencePipeline.Empty), secondary], new FederatedStoreOptions()),
            Polly.ResiliencePipeline.Empty);

        Assert.True(IWriteTargetLookup.SameTarget(stacked, primary));
        Assert.False(IWriteTargetLookup.SameTarget(stacked, secondary));
    }

    // Fails every write that holds a chunk of custom://set, so a delete-first replacement, which
    // deletes before that write, would lose the standing version. With denseWriteReplacesSparse it
    // cannot clear sparse vectors, and says its dense write replaces them instead.
    private sealed class FailingSetWriteStore(InMemoryVectorStore inner, bool denseWriteReplacesSparse)
        : IVectorStore, ISparseSearchable
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            chunks.Any(c => string.Equals(c.Chunk.DocumentId.Value, "custom://set", StringComparison.Ordinal))
                ? throw new IOException("write failed")
                : inner.StoreAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public bool SupportsDeleteChunkIndexRange => true;

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);

        public Task StoreSparseAsync(
            IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items, CancellationToken cancellationToken = default) =>
            inner.StoreSparseAsync(items, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
            SparseVector query, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchSparseAsync(query, options, cancellationToken);

        public bool DenseWriteReplacesSparseVectors => denseWriteReplacesSparse;

        public bool SupportsDeleteSparseVectors => !denseWriteReplacesSparse;

        public Task DeleteSparseVectorsAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
            inner.DeleteSparseVectorsAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
    }
}
