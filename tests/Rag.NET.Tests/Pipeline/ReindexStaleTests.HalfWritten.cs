using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Pipeline;

/// <summary>
/// A document that a failed re-index left with vectors of two models is not taken for a fresh one,
/// also not by a run that is back on the model it had before (#1367).
/// </summary>
public partial class ReindexStaleTests
{
    private const string OldModel = "openai/old-model";

    [Fact]
    public async Task ADocumentLeftHalfWritten_IsReindexed_AfterASwitchBackToTheOldModel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new InMemoryVectorStore();
        var store = new BatchingStore(inner);
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = ("openai/older-model", 3);
        var dataManager = MakeDataManager(("doc-1", ["a", "b"]));
        using var oldEmbedder = new FakeEmbedder("openai", "old-model", 3);
        using var newEmbedder = CurrentEmbedder();
        _ = await Pipeline().ReindexStaleAsync(versions, oldEmbedder, store, dataManager, cancellationToken: ct);
        Assert.Equal((OldModel, 3), versions.Rows["doc-1"]);

        store.FailAfterFirstBatch = true;
        var failed = await Pipeline().ReindexStaleAsync(versions, newEmbedder, store, dataManager, cancellationToken: ct);
        store.FailAfterFirstBatch = false;
        Assert.Equal("doc-1", Assert.Single(failed.Failed).DocumentId);
        Assert.Equal<MetadataValue>([CurrentModel, OldModel], (await StoredAsync(inner, "doc-1")).Select(c => c.Metadata[StampKey]));

        var back = await Pipeline().ReindexStaleAsync(versions, oldEmbedder, store, dataManager, cancellationToken: ct);

        Assert.Equal(["doc-1"], back.Reindexed);
        Assert.All(await StoredAsync(inner, "doc-1"), c => Assert.Equal<MetadataValue>(OldModel, c.Metadata[StampKey]));
        Assert.Equal((OldModel, 3), versions.Rows["doc-1"]);
    }

    /// <remarks>A document with no stamp has nothing else that would send a later run back to it.</remarks>
    [Theory]
    [InlineData(OldModel)]
    [InlineData(null)]
    public async Task ADocumentLeftHalfWritten_IsReindexedByTheNextRun_WithoutIncludeUnstamped(string? recorded)
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new InMemoryVectorStore();
        var store = new BatchingStore(inner) { FailAfterFirstBatch = true };
        var versions = new FakeVersionStore();
        if (recorded is not null)
            versions.Rows["doc-1"] = (recorded, 3);
        var dataManager = MakeDataManager(("doc-1", ["a", "b"]));
        dataManager.GetDocumentsAsync(Arg.Any<CancellationToken>()).Returns(
            [new DocumentSummary { DocumentId = new DocumentId("doc-1"), FileName = "doc-1.txt", ChunkCount = 2, IngestedAt = DateTimeOffset.UnixEpoch }]);
        using var embedder = CurrentEmbedder();
        var failed = await Pipeline().ReindexStaleAsync(
            versions, embedder, store, dataManager, new EmbeddingVersioningOptions { IncludeUnstamped = true }, cancellationToken: ct);
        store.FailAfterFirstBatch = false;

        var retried = await Pipeline().ReindexStaleAsync(versions, embedder, store, dataManager, cancellationToken: ct);

        Assert.Single(failed.Failed);
        Assert.Equal(["doc-1"], retried.Reindexed);
        Assert.Equal((CurrentModel, 3), versions.Rows["doc-1"]);
    }

    [Fact]
    public async Task ARunCancelledDuringTheWrite_LeavesTheDocumentStaleForBothModels()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new InMemoryVectorStore();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var store = new BatchingStore(inner) { AfterFirstBatch = cancel.Cancel };
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (OldModel, 3);
        using var oldEmbedder = new FakeEmbedder("openai", "old-model", 3);
        using var newEmbedder = CurrentEmbedder();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pipeline().ReindexStaleAsync(
            versions, newEmbedder, store, MakeDataManager(("doc-1", ["a", "b"])), cancellationToken: cancel.Token));

        var onTheOld = await Pipeline().ReindexStaleAsync(versions, oldEmbedder, store, cancellationToken: ct);
        var onTheNew = await Pipeline().ReindexStaleAsync(versions, newEmbedder, store, cancellationToken: ct);
        Assert.Equal(["doc-1"], onTheOld.ReportedStale);
        Assert.Equal(["doc-1"], onTheNew.ReportedStale);
    }

    /// <remarks>
    /// The embedder returns its vectors all the same, and a version store need not look at the token,
    /// so the run has to look before it writes the unfinished stamp.
    /// </remarks>
    [Fact]
    public async Task ARunCancelledDuringTheEmbedding_KeepsTheStamp()
    {
        using var store = new InMemoryVectorStore();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (OldModel, 3);
        using var embedder = new FakeEmbedder("openai", "text-embedding-3-small", 3) { OnCall = cancel.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pipeline().ReindexStaleAsync(
            versions, embedder, store, MakeDataManager(("doc-1", ["a"])), cancellationToken: cancel.Token));

        Assert.Equal((OldModel, 3), versions.Rows["doc-1"]);
    }

    /// <remarks>Nothing was written, so after a switch back the document is as fresh as it was.</remarks>
    [Fact]
    public async Task AStaleDocumentWhoseReindexFailsBeforeTheWrite_KeepsItsStamp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (OldModel, 3);
        var participant = new FakeParticipant([]) { FailPrepare = new IOException("read failed") };
        using var embedder = CurrentEmbedder();

        var result = await Pipeline().ReindexStaleAsync(
            versions, embedder, store, embeddingPurpose: null, [participant], MakeDataManager(("doc-1", ["a"])),
            options: null, ingestionOptions: null, sparseGenerator: null, logger: null, ct);

        Assert.Single(result.Failed);
        Assert.Equal((OldModel, 3), versions.Rows["doc-1"]);
    }

    /// <summary>Writes one chunk per request, as a store that batches its upserts does, and can fail after the first.</summary>
    private sealed class BatchingStore(InMemoryVectorStore inner) : IVectorStore
    {
        public bool FailAfterFirstBatch { get; set; }

        public Action? AfterFirstBatch { get; init; }

        public bool SupportsDeleteChunkIndexRange => true;

        public async Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await inner.StoreAsync([chunk], cancellationToken);
                AfterFirstBatch?.Invoke();
                if (FailAfterFirstBatch)
                    throw new IOException("second batch failed");
            }
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
    }
}
