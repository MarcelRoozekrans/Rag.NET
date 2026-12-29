using System.Globalization;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Raptor.Store;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// <c>RaptorSummaryReembedder.ReindexCorpusAsync</c> on stores that hold unstamped data, can do less,
/// or fail (#1104). <see cref="RaptorCorpusReindexTests"/> covers the whole run.
/// </summary>
public sealed class RaptorCorpusReembedderTests : IAsyncDisposable
{
    private const string OldModel = "old-model";
    private const string NewModel = "new-model";
    private const int Width = 4;

    private static readonly SparseVector SummaryTerm = new() { Indices = new[] { 1 }, Values = new[] { 1f } };
    private static readonly ReindexCorpusMode Write = new();
    private static readonly ReindexCorpusMode Include = new() { IncludeUnstamped = true };
    private static readonly ReindexCorpusMode Report = new() { ReportOnly = true, IncludeUnstamped = true };

    private readonly TestStore _store = new();
    private readonly SqliteRaptorLeafStore _leaves = new(":memory:");
    private readonly PurposeRecordingEmbeddingGenerator _embedder;
    private Action? _onEmbed;

    public RaptorCorpusReembedderTests() =>
        _embedder = new PurposeRecordingEmbeddingGenerator
        {
            VectorFor = _ =>
            {
                _onEmbed?.Invoke();
                return [0, 0, 0, 1];
            },
        };

    public async ValueTask DisposeAsync()
    {
        _store.Dispose();
        _embedder.Dispose();
        await _leaves.DisposeAsync();
    }

    [Fact]
    public async Task DataWithoutAModel_IsListed_AndReembeddedOnlyWhenIncluded()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTreeAsync(model: null);
        await SeedLeavesAsync(2, model: null);

        Assert.Equal(Both(ReindexOutcomeKind.Unstamped), await RunAsync(Write));
        Assert.Empty(_embedder.Calls);
        Assert.Equal(Both(ReindexOutcomeKind.Unstamped), await RunAsync(Report));
        Assert.Empty(_embedder.Calls);

        Assert.Equal(Both(ReindexOutcomeKind.Reindexed), await RunAsync(Include));
        Assert.All(await _leaves.GetAllLeavesAsync(ct), l => Assert.Equal(NewModel, l.EmbeddingModel));
        Assert.All(await TreeAsync(), c => Assert.Equal<MetadataValue>(NewModel, c.Metadata["embedding_model"]));
        Assert.Empty(await RunAsync(Include));
    }

    /// <remarks>
    /// After an upgrade, leaves without a model sit beside newer ones that name it. The ones known to
    /// be stale are re-embedded; the id stays listed as unstamped because the others were not.
    /// </remarks>
    [Fact]
    public async Task StaleLeavesBesideUnstampedOnes_AreReembedded_AndTheIdStaysUnstamped()
    {
        var ct = TestContext.Current.CancellationToken;
        await _leaves.AddLeavesAsync(
            [new RaptorLeaf("doc-a", 0, "a", new float[Width]), new RaptorLeaf("doc-a", 1, "b", new float[Width]) { EmbeddingModel = OldModel }], ct);

        var outcome = Assert.Single(await RunAsync(Write));

        Assert.Equal((RaptorCorpusDocumentId.Leaves, ReindexOutcomeKind.Unstamped), outcome);
        var models = (await _leaves.GetAllLeavesAsync(ct)).OrderBy(l => l.ChunkIndex).Select(l => l.EmbeddingModel);
        Assert.Equal([null, NewModel], models, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ReportOnly_ListsStaleData_AndWritesNothing()
    {
        await SeedTreeAsync(OldModel);
        await SeedLeavesAsync(2, OldModel);
        _store.Writes = 0;

        Assert.Equal(Both(ReindexOutcomeKind.ReportedStale), await RunAsync(Report));

        Assert.Empty(_embedder.Calls);
        Assert.Equal(0, _store.Writes);
    }

    /// <remarks>One model name can cover two widths, as when its <c>dimensions</c> setting changes.</remarks>
    [Fact]
    public async Task AnotherWidthUnderTheSameModel_IsStale()
    {
        await SeedTreeAsync(NewModel, dimension: Width * 2);
        await SeedLeavesAsync(2, NewModel, width: Width * 2);

        Assert.Equal(Both(ReindexOutcomeKind.Reindexed), await RunAsync(Write));

        Assert.All(await TreeAsync(), c => Assert.Equal<MetadataValue>("4", c.Metadata["raptor_embedding_dimension"]));
        Assert.Empty(await RunAsync(Write));
    }

    [Fact]
    public async Task ATreeWithoutARecordedWidth_IsJudgedByItsModel()
    {
        await SeedTreeAsync(NewModel, dimension: null);

        Assert.Empty(await RunAsync(Write));
    }

    [Theory]
    [InlineData(RaptorTreeScope.Corpus, true)]
    [InlineData(RaptorTreeScope.PerDocument, false)]
    public async Task OnAStoreThatCannotReadChunksBack_TheTreeFailsUnderCorpusScope_AndTheLeavesAreReembedded(
        RaptorTreeScope scope, bool fails)
    {
        await SeedTreeAsync(OldModel);
        await SeedLeavesAsync(2, OldModel);
        _store.CanLookUp = false;

        var outcomes = await Participant(scope: scope).ReindexCorpusAsync(Embedding(), Write, TestContext.Current.CancellationToken);

        Assert.Equal((RaptorCorpusDocumentId.Leaves, ReindexOutcomeKind.Reindexed), (outcomes[0].DocumentId, outcomes[0].Kind));
        Assert.Equal(fails ? 2 : 1, outcomes.Count);
        if (fails)
        {
            Assert.Equal(ReindexOutcomeKind.Failed, outcomes[1].Kind);
            Assert.Contains(nameof(IChunkLookup), outcomes[1].Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ATreeBuiltBeforeASwitchToPerDocumentScope_IsStillReembedded()
    {
        await SeedTreeAsync(OldModel);

        var outcomes = await Participant(scope: RaptorTreeScope.PerDocument)
            .ReindexCorpusAsync(Embedding(), Write, TestContext.Current.CancellationToken);

        Assert.Equal(ReindexOutcomeKind.Reindexed, Assert.Single(outcomes).Kind);
    }

    /// <remarks>A leaf store written before <c>UpdateEmbeddingsAsync</c> existed inherits the default.</remarks>
    [Fact]
    public async Task ALeafStoreThatCannotUpdate_FailsBeforeAnythingIsEmbedded_AndTheTreeIsReembedded()
    {
        await SeedTreeAsync(OldModel);
        await SeedLeavesAsync(2, OldModel);

        var outcomes = await Participant(new GatedLeafStore(_leaves))
            .ReindexCorpusAsync(Embedding(), Write, TestContext.Current.CancellationToken);

        Assert.Equal((RaptorCorpusDocumentId.Leaves, ReindexOutcomeKind.Failed), (outcomes[0].DocumentId, outcomes[0].Kind));
        Assert.Contains(nameof(IRaptorLeafStore.UpdateEmbeddingsAsync), outcomes[0].Error, StringComparison.Ordinal);
        Assert.Equal((RaptorCorpusDocumentId.Value, ReindexOutcomeKind.Reindexed), (outcomes[1].DocumentId, outcomes[1].Kind));
        Assert.DoesNotContain(_embedder.Calls, c => c.Inputs.Any(i => i.StartsWith("leaf", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WhenTheTreeWriteFails_TheOldTreeStays_AndTheNextRunFinishes()
    {
        await SeedTreeAsync(OldModel);
        _store.FailWrites = true;

        Assert.Equal((RaptorCorpusDocumentId.Value, ReindexOutcomeKind.Failed), Assert.Single(await RunAsync(Write)));
        Assert.All(await TreeAsync(), c => Assert.Equal<MetadataValue>(OldModel, c.Metadata["embedding_model"]));

        _store.FailWrites = false;
        Assert.Equal((RaptorCorpusDocumentId.Value, ReindexOutcomeKind.Reindexed), Assert.Single(await RunAsync(Write)));
    }

    [Fact]
    public async Task OnAStoreThatCannotWriteInPlace_TheTreeFails_BeforeAnythingIsEmbeddedOrDeleted()
    {
        await SeedTreeAsync(OldModel);
        _store.CanDeleteRange = false;
        _store.FailWrites = true;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal((RaptorCorpusDocumentId.Value, ReindexOutcomeKind.Failed), Assert.Single(await RunAsync(Write)));
            Assert.Equal(3, (await TreeAsync()).Count);
        }

        Assert.Empty(_embedder.Calls);
    }

    /// <remarks>
    /// The text is the same, so the standing sparse vectors stay right. Clearing them first would lose
    /// them for good when the clear or the new write fails: the tree already names the new model. A store
    /// whose dense write replaces the whole record drops them itself; the loss is logged.
    /// </remarks>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    public async Task WhenTheNewSparseVectorsCannotBeStored_TheOldOnesStay_UnlessTheDenseWriteReplacesThem(
        bool denseWriteReplaces, int kept)
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTreeAsync(OldModel);
        await _store.Inner.StoreSparseAsync(
            [.. (await TreeAsync()).Select(c => (new EmbeddedChunk { Chunk = c, Embedding = new float[Width] }, SummaryTerm))], ct);
        _store.SparseWriteTimesOut = true;
        _store.DenseWriteReplacesSparseVectors = denseWriteReplaces;
        var logger = new WarningCounter();

        var outcomes = await Participant(sparse: SparseGenerator(), logger: logger).ReindexCorpusAsync(Embedding(), Write, ct);

        Assert.Equal(ReindexOutcomeKind.Reindexed, Assert.Single(outcomes).Kind);
        Assert.Equal(1, logger.Warnings);
        Assert.Equal(kept, (await _store.Inner.SearchSparseAsync(SummaryTerm, new SearchOptions { TopK = 10 }, ct)).Count);
    }

    /// <remarks>
    /// The first dense write names the new model on the tree, so no later run comes back for what a
    /// cancellation after it would leave out.
    /// </remarks>
    [Fact]
    public async Task CancelledDuringTheTreeWrite_TheWholeTreeIsWritten_SparseVectorsIncluded()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTreeAsync(OldModel);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _store.OnWrite = cts.Cancel;

        await Participant(sparse: SparseGenerator()).ReindexCorpusAsync(Embedding(), Write, cts.Token);

        var tree = await TreeAsync();
        Assert.Equal(3, tree.Count);
        Assert.All(tree, c => Assert.Equal<MetadataValue>(NewModel, c.Metadata["embedding_model"]));
        Assert.Equal(3, (await _store.Inner.SearchSparseAsync(SummaryTerm, new SearchOptions { TopK = 10 }, ct)).Count);
    }

    [Fact]
    public async Task ASparseWriteThatTimesOut_LeavesTheDenseTree_AndIsNoFailure()
    {
        await SeedTreeAsync(OldModel);
        _store.SparseWriteTimesOut = true;

        var outcomes = await Participant(sparse: SparseGenerator())
            .ReindexCorpusAsync(Embedding(), Write, TestContext.Current.CancellationToken);

        Assert.Equal(ReindexOutcomeKind.Reindexed, Assert.Single(outcomes).Kind);
    }

    [Fact]
    public async Task ARefusedSparseCall_FailsTheTree_BeforeAnythingIsWritten()
    {
        await SeedTreeAsync(OldModel);
        _store.Writes = 0;
        var sparse = Substitute.For<ISparseEmbeddingGenerator>();
        sparse.GenerateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<SparseVector>(new CallRefusedException("refused")));

        var outcomes = await Participant(sparse: sparse).ReindexCorpusAsync(Embedding(), Write, TestContext.Current.CancellationToken);

        Assert.Equal(ReindexOutcomeKind.Failed, Assert.Single(outcomes).Kind);
        Assert.Equal(0, _store.Writes);
    }

    /// <remarks>300 leaves are two pages: the first is written before the second is embedded.</remarks>
    [Fact]
    public async Task CancelledBetweenPagesOfLeaves_TheNextRunEmbedsOnlyTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedLeavesAsync(300, OldModel);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var embedded = 0;
        _onEmbed = () =>
        {
            if (++embedded > 256)
                cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Participant().ReindexCorpusAsync(Embedding(), Write, cts.Token));
        _onEmbed = null;
        var before = LeavesEmbedded();
        Assert.Equal((RaptorCorpusDocumentId.Leaves, ReindexOutcomeKind.Reindexed), Assert.Single(await RunAsync(Write)));

        Assert.Equal(44, LeavesEmbedded() - before);
        Assert.All(await _leaves.GetAllLeavesAsync(ct), l => Assert.Equal(NewModel, l.EmbeddingModel));

        int LeavesEmbedded() => _embedder.Calls.Sum(c => c.Inputs.Count(i => i.StartsWith("leaf", StringComparison.Ordinal)));
    }

    /// <remarks>
    /// The tree is read and written under the lock a rebuild stores its tree with, so a second run
    /// waits for the first and then finds the tree current instead of writing over it.
    /// </remarks>
    [Fact]
    public async Task TwoRunsAtOnce_ReembedTheTreeOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTreeAsync(OldModel);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.NextLookupWaitsFor = release.Task;

        var first = Participant().ReindexCorpusAsync(Embedding(), Write, ct);
        var second = Participant().ReindexCorpusAsync(Embedding(), Write, ct);
        release.SetResult();

        Assert.Equal(ReindexOutcomeKind.Reindexed, Assert.Single(await first).Kind);
        Assert.Empty(await second);
    }

    [Fact]
    public async Task OnAFederation_ATreeOnlyASecondaryHolds_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTreeAsync(OldModel);
        using var primary = new InMemoryVectorStore();
        var federation = new FederatedVectorStore([primary, _store], new FederatedStoreOptions());

        Assert.Empty(await Participant(store: federation).ReindexCorpusAsync(Embedding(), Write, ct));

        Assert.All(await TreeAsync(), c => Assert.Equal<MetadataValue>(OldModel, c.Metadata["embedding_model"]));
    }

    private static List<(string, ReindexOutcomeKind)> Both(ReindexOutcomeKind kind) =>
        [(RaptorCorpusDocumentId.Leaves, kind), (RaptorCorpusDocumentId.Value, kind)];

    private async Task<List<(string DocumentId, ReindexOutcomeKind Kind)>> RunAsync(ReindexCorpusMode mode) =>
        [.. (await Participant().ReindexCorpusAsync(Embedding(), mode, TestContext.Current.CancellationToken))
            .Select(o => (o.DocumentId, o.Kind))];

    private RaptorSummaryReembedder Participant(
        IRaptorLeafStore? leaves = null, IVectorStore? store = null, ISparseEmbeddingGenerator? sparse = null,
        RaptorTreeScope scope = RaptorTreeScope.Corpus, ILogger<RaptorSummaryReembedder>? logger = null) =>
        new(new RaptorOptions { TreeScope = scope }, store ?? _store, dataManager: null, leaves ?? _leaves, sparse, logger);

    private ReindexEmbedding Embedding() => new(_embedder, NewModel, purposes: null, batchSize: 100);

    private static ISparseEmbeddingGenerator SparseGenerator()
    {
        var sparse = Substitute.For<ISparseEmbeddingGenerator>();
        sparse.GenerateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(SummaryTerm));
        return sparse;
    }

    private Task SeedLeavesAsync(int count, string? model, int width = Width) =>
        _leaves.AddLeavesAsync(
            [.. Enumerable.Range(0, count).Select(i => new RaptorLeaf("doc-a", i, $"leaf {i}", new float[width]) { EmbeddingModel = model })],
            TestContext.Current.CancellationToken);

    private Task SeedTreeAsync(string? model, int? dimension = Width, string text = "summary")
    {
        var chunks = Enumerable.Range(0, 3).Select(i =>
        {
            var chunk = new TextChunk
            {
                Text = $"{text} {i}",
                DocumentId = new DocumentId(RaptorCorpusDocumentId.Value),
                ChunkIndex = i,
            };
            chunk.Metadata["raptor_level"] = "1";
            if (model is not null)
                chunk.Metadata["embedding_model"] = model;
            if (dimension is { } width)
                chunk.Metadata["raptor_embedding_dimension"] = width.ToString(CultureInfo.InvariantCulture);
            return new EmbeddedChunk { Chunk = chunk, Embedding = new float[] { 1, 0, 0, 0 } };
        });
        return _store.Inner.StoreAsync([.. chunks], TestContext.Current.CancellationToken);
    }

    private async Task<IReadOnlyList<TextChunk>> TreeAsync()
    {
        var tree = await _store.Inner.GetChunksAsync(
            [.. Enumerable.Range(0, 10).Select(i => new ChunkKey(RaptorCorpusDocumentId.Value, i))], TestContext.Current.CancellationToken);
        Assert.NotEmpty(tree);
        return tree;
    }

    private sealed class WarningCounter : ILogger<RaptorSummaryReembedder>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings++;
        }
    }

    /// <summary>An in-memory store whose capabilities and writes a test can change; it honours cancellation.</summary>
    private sealed class TestStore : IVectorStore, IChunkLookup, ISparseSearchable, IDisposable
    {
        public InMemoryVectorStore Inner { get; } = new();

        public bool CanLookUp { get; set; } = true;

        public bool CanDeleteRange { get; set; } = true;

        public bool FailWrites { get; set; }

        public bool SparseWriteTimesOut { get; set; }

        public Action? OnWrite { get; set; }

        public Task? NextLookupWaitsFor { get; set; }

        public int Writes { get; set; }

        public bool SupportsChunkLookup => CanLookUp;

        public bool SupportsDeleteChunkIndexRange => CanDeleteRange;

        public bool SupportsDeleteSparseVectors => true;

        public bool DenseWriteReplacesSparseVectors { get; set; }

        public async Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailWrites)
                throw new InvalidOperationException("the store is down");
            Writes++;
            await Inner.StoreAsync(chunks, cancellationToken);
            if (DenseWriteReplacesSparseVectors)
            {
                foreach (var chunk in chunks)
                    await Inner.DeleteSparseVectorsAsync(chunk.Chunk.DocumentId.Value, chunk.Chunk.ChunkIndex, chunk.Chunk.ChunkIndex, cancellationToken);
            }

            OnWrite?.Invoke();
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public async Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Inner.DeleteByDocumentIdAsync(documentId, cancellationToken);
            OnWrite?.Invoke();
        }

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
        }

        public Task DeleteSparseVectorsAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Inner.DeleteSparseVectorsAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
        }

        public Task StoreSparseAsync(
            IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> chunks, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SparseWriteTimesOut
                ? Task.FromException(new TaskCanceledException("the request timed out"))
                : Inner.StoreSparseAsync(chunks, cancellationToken);
        }

        public Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
            SparseVector query, SearchOptions options, CancellationToken cancellationToken = default) =>
            Inner.SearchSparseAsync(query, options, cancellationToken);

        public async Task<IReadOnlyList<TextChunk>> GetChunksAsync(
            IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
        {
            var wait = NextLookupWaitsFor;
            NextLookupWaitsFor = null;
            var chunks = await Inner.GetChunksAsync(keys, cancellationToken);
            if (wait is not null)
                await wait;
            return chunks;
        }

        public void Dispose() => Inner.Dispose();
    }
}
