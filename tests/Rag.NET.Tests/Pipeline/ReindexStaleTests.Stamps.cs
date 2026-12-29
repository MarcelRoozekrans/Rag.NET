using Microsoft.Extensions.Logging;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Pipeline;

/// <summary>
/// A re-index stamps every chunk it writes with the run's model, and finds chunks without a stamp
/// when it is asked to include them (#1104).
/// </summary>
public partial class ReindexStaleTests
{
    private const string StampKey = "embedding_model";

    [Fact]
    public async Task AReindex_StampsTheDocumentsChunks_AndReplacesAParticipantsOldStamp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var dataManager = MakeDataManager(("doc-1", ["a", "b"]));
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = ("legacy-model", 3);

        var result = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, embeddingPurpose: null, [new SummaryParticipant()], dataManager,
            options: null, ingestionOptions: null, SparseOne(), logger: null, ct);

        Assert.Equal(["doc-1"], result.Reindexed);
        var stored = await StoredAsync(store, "doc-1");
        Assert.Equal([0, 1, 2], stored.Select(c => c.ChunkIndex));
        Assert.All(stored, c => Assert.Equal<MetadataValue>(CurrentModel, c.Metadata[StampKey]));
        var sparse = await store.SearchSparseAsync(OneTerm, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal(3, sparse.Count);
        Assert.All(sparse, h => Assert.Equal<MetadataValue>(CurrentModel, h.Chunk.Metadata[StampKey]));
        Assert.All(await dataManager.GetChunksAsync("doc-1", ct), c => Assert.False(c.Metadata.ContainsKey(StampKey)));
    }

    /// <remarks>Only GraphRAG's own chunks go without; the index alone does not say whose a chunk is.</remarks>
    [Fact]
    public async Task AParticipantsChunkBelowZero_GetsItsSparseVector()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = ("legacy-model", 3);

        _ = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, embeddingPurpose: null, [new SummaryParticipant(index: -5)],
            MakeDataManager(("doc-1", ["a"])), options: null, ingestionOptions: null, SparseOne(), logger: null, ct);

        var hits = await store.SearchSparseAsync(OneTerm, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal([-5, 0], hits.Select(h => h.Chunk.ChunkIndex).Order());
    }

    /// <remarks>
    /// Index 0 is the document's first chunk, 2 the first RAPTOR summary after its two chunks, and
    /// -1 the first graph chunk in a shared store.
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task ACurrentDocumentWithAnUnstampedChunk_IsReindexed_WhenIncluded(int unstamped)
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([.. new[] { -1, 0, 1, 2 }.Select(i => StoredChunk("doc-1", i, stamped: i != unstamped))], ct);
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (CurrentModel, 3);
        var dataManager = MakeDataManager(("doc-1", ["a", "b"]));

        var without = await Pipeline().ReindexStaleAsync(versions, CurrentEmbedder(), store, dataManager, cancellationToken: ct);
        var with = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, dataManager,
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, cancellationToken: ct);
        var again = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, dataManager,
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, cancellationToken: ct);

        Assert.Empty(without.Reindexed);
        Assert.Equal(["doc-1"], with.Reindexed);
        Assert.Empty(again.Reindexed);
    }

    [Fact]
    public async Task ACurrentDocumentWithStampedChunks_IsLeftAlone_WhenIncluded()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([StoredChunk("doc-1", 0, stamped: true)], ct);
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (CurrentModel, 3);

        var result = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, MakeDataManager(("doc-1", ["a"])),
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, cancellationToken: ct);

        Assert.Empty(result.Reindexed);
        Assert.Empty(result.Failed);
    }

    /// <remarks>
    /// The write stamps the chunks the next run looks at, so without another trace that run would
    /// take the half-finished document for a current one. The trace is the document's own stamp,
    /// which says unfinished from the first write on, so the retry needs no <c>IncludeUnstamped</c>.
    /// </remarks>
    [Fact]
    public async Task ACurrentDocumentWhoseReindexFailsHalfway_IsRetriedByTheNextRun()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([StoredChunk("doc-1", 0, stamped: false)], ct);
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (CurrentModel, 3);
        var dataManager = MakeDataManager(("doc-1", ["a"]));
        dataManager.GetDocumentsAsync(Arg.Any<CancellationToken>()).Returns(
            [new DocumentSummary { DocumentId = new DocumentId("doc-1"), FileName = "doc-1.txt", ChunkCount = 1, IngestedAt = DateTimeOffset.UnixEpoch }]);
        var participant = new FakeParticipant([]) { FailWrite = new IOException("write failed") };

        var failed = await RunAsync(includeUnstamped: true);
        Assert.Equal("doc-1", Assert.Single(failed.Failed).DocumentId);
        Assert.Equal((CurrentModel, 0), versions.Rows["doc-1"]);

        participant.FailWrite = null;
        var retried = await RunAsync(includeUnstamped: false);
        Assert.Equal(["doc-1"], retried.Reindexed);
        Assert.Equal((CurrentModel, 3), versions.Rows["doc-1"]);

        Task<ReindexResult> RunAsync(bool includeUnstamped) => Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, embeddingPurpose: null, [participant], dataManager,
            new EmbeddingVersioningOptions { IncludeUnstamped = includeUnstamped }, ingestionOptions: null, sparseGenerator: null, logger: null, ct);
    }

    /// <remarks>
    /// The run looks for unstamped chunks under the document's lock. Looking before it, the run would
    /// take a version ingested meanwhile for the one it saw, and re-embed it.
    /// </remarks>
    [Fact]
    public async Task ADocumentReplacedBeforeTheRunTakesItsLock_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "doc-replaced-under-lock";
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([StoredChunk(id, 0, stamped: false)], ct);
        var versions = new FakeVersionStore();
        versions.Rows[id] = (CurrentModel, 3);
        var ingest = await DocumentLocks.Shared.AcquireAsync(id, ct);

        var run = Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, MakeDataManager((id, ["a"])),
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, cancellationToken: ct);
        await store.StoreAsync([StoredChunk(id, 0, stamped: true)], ct);
        ingest.Dispose();

        Assert.Empty((await run).Reindexed);
        Assert.Equal((CurrentModel, 3), versions.Rows[id]);
    }

    /// <remarks>Nothing was written, so the recorded model is still right.</remarks>
    [Fact]
    public async Task ACurrentDocumentWhoseReindexFailsBeforeTheWrite_KeepsItsStamp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([StoredChunk("doc-1", 0, stamped: false)], ct);
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (CurrentModel, 3);
        var participant = new FakeParticipant([]) { FailPrepare = new IOException("read failed") };

        var result = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, embeddingPurpose: null, [participant], MakeDataManager(("doc-1", ["a"])),
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, ingestionOptions: null, sparseGenerator: null, logger: null, ct);

        Assert.Single(result.Failed);
        Assert.Equal((CurrentModel, 3), versions.Rows["doc-1"]);
    }

    /// <remarks>A re-index cannot tell there, and re-embedding on every run would never end.</remarks>
    [Fact]
    public async Task OnAStoreThatCannotReadChunksBack_ACurrentDocumentIsLeftAlone_WithOneWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new RecordingVectorStore();
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (CurrentModel, 3);
        versions.Rows["doc-2"] = (CurrentModel, 3);
        var logger = new MessageLogger();

        var result = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, MakeDataManager(("doc-1", ["a"]), ("doc-2", ["b"])),
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, logger: logger, cancellationToken: ct);

        Assert.Empty(result.Reindexed);
        Assert.Empty(store.Operations);
        Assert.Single(logger.Warnings, m => m.Contains(nameof(IChunkLookup), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedStampLookup_FailsThatDocument_AndTheRunGoesOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Substitute.For<IVectorStore, IChunkLookup>();
        ((IChunkLookup)store).SupportsLookupOfEveryChunk.Returns(true);
        ((IChunkLookup)store).GetChunksAsync(Arg.Any<IReadOnlyList<ChunkKey>>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<TextChunk>>(_ => throw new IOException("lookup failed"));
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = (CurrentModel, 3);
        versions.Rows["doc-2"] = ("legacy-model", 3);

        var result = await Pipeline().ReindexStaleAsync(
            versions, CurrentEmbedder(), store, MakeDataManager(("doc-1", ["a"]), ("doc-2", ["b"])),
            new EmbeddingVersioningOptions { IncludeUnstamped = true }, cancellationToken: ct);

        Assert.Equal("doc-1", Assert.Single(result.Failed).DocumentId);
        Assert.Equal(["doc-2"], result.Reindexed);
    }

    private static readonly SparseVector OneTerm = new() { Indices = new[] { 1 }, Values = new[] { 1f } };

    private static FakeSparseGenerator SparseOne() => new(_ => OneTerm);

    private static async Task<List<TextChunk>> StoredAsync(InMemoryVectorStore store, string documentId)
    {
        var found = await store.GetChunksAsync(
            [.. Enumerable.Range(-3, 10).Select(i => new ChunkKey(documentId, i))], TestContext.Current.CancellationToken);
        return [.. found.OrderBy(c => c.ChunkIndex)];
    }

    private static EmbeddedChunk StoredChunk(string documentId, int index, bool stamped)
    {
        var chunk = new TextChunk { Text = "t", DocumentId = new DocumentId(documentId), ChunkIndex = index };
        if (stamped)
            chunk.Metadata[StampKey] = CurrentModel;
        return new EmbeddedChunk { Chunk = chunk, Embedding = new float[3] };
    }

    /// <summary>Hands the run a summary read from the store, with the stamp of the model it had there.</summary>
    private sealed class SummaryParticipant(int index = 2) : IReindexParticipant, IReindexWrite
    {
        public IReadOnlyList<EmbeddedChunk> DocumentChunks { get; private set; } = [];

        public Task<IReindexWrite?> PrepareDocumentAsync(
            string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default)
        {
            var summary = new TextChunk { Text = "summary", DocumentId = new DocumentId(documentId), ChunkIndex = index };
            summary.Metadata[StampKey] = "legacy-model";
            DocumentChunks = [new EmbeddedChunk { Chunk = summary, Embedding = new float[3] }];
            return Task.FromResult<IReindexWrite?>(this);
        }

        public Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
            ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReindexOutcome>>([]);

        public Task WriteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MessageLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
