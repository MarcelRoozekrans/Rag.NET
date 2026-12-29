using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// <c>ReindexStaleAsync</c> on a pipeline with per-document RAPTOR trees. The summaries are stored
/// under the document's own id but never reach the data manager, so a re-index that restores only
/// the data manager's chunks loses them.
/// </summary>
public sealed class RaptorReindexTests : IDisposable
{
    private const string DocumentId = "doc-a";
    private const string OldModel = "old-model";
    private const string NewModel = "new-model";
    private const int Paragraphs = 8;

    private readonly RaptorTestContext _helpers = new();
    private readonly TestStore _store = new();
    private readonly EmbeddingVersioningOptions _versioning = new() { ModelId = OldModel };
    private readonly Dictionary<string, (string ModelId, int Dimension)> _stamps = new(StringComparer.Ordinal);
    private readonly PurposeRecordingEmbeddingGenerator _embedder;
    private IReadOnlyList<TextChunk> _tracked = [];

    public RaptorReindexTests() =>
        _embedder = new PurposeRecordingEmbeddingGenerator { VectorFor = text => VectorOf(_versioning.ModelId!, text) };

    public void Dispose()
    {
        _store.Dispose();
        _embedder.Dispose();
    }

    [Fact]
    public async Task Reindex_KeepsTheSummaries_WithNewVectors()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build();
        await IngestAsync(sp, ct);
        var before = await SummariesAsync(ct);
        Assert.NotEmpty(before);

        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.Equal([DocumentId], result.Reindexed);
        var after = await SummariesAsync(ct);
        Assert.Equal(before.Select(c => (c.ChunkIndex, c.Text)), after.Select(c => (c.ChunkIndex, c.Text)));
        Assert.Equal(
            before.Select(c => c.Metadata["raptor_child_ids"]), after.Select(c => c.Metadata["raptor_child_ids"]));
        Assert.Equal(Paragraphs, (await StoredAsync(ct)).Count(c => !IsSummary(c)));

        // The two models' vectors are orthogonal, so a match means the new model made the vector.
        var hits = await _store.SearchAsync(
            VectorOf(NewModel, after[0].Text), new SearchOptions { TopK = 100, MinScore = 0.99 }, ct);
        Assert.Contains(hits, h => h.Chunk.ChunkIndex == after[0].ChunkIndex);
    }

    [Fact]
    public async Task Reindex_WithoutStoredLeaves_NeverWritesALeaf()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build(o => o.StoreLeafChunks = false);
        await IngestAsync(sp, ct);
        var before = await StoredAsync(ct);
        Assert.NotEmpty(before);
        Assert.All(before, c => Assert.True(IsSummary(c), "ingestion should store summaries only"));
        _store.Written.Clear();

        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.All(_store.Written, c => Assert.True(IsSummary(c), "the re-index should write summaries only"));

        Assert.Equal([DocumentId], result.Reindexed);
        Assert.Equal(before.Select(c => c.ChunkIndex), (await StoredAsync(ct)).Select(c => c.ChunkIndex));
    }

    /// <remarks>Without summaries a store that deletes first has nothing to lose that the data manager lacks.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reindex_WithoutATree_StoresTheLeaves(bool canDeleteRange)
    {
        var ct = TestContext.Current.CancellationToken;
        _store.CanDeleteRange = canDeleteRange;
        await using var sp = Build(o =>
        {
            o.StoreLeafChunks = false;
            o.MinChunksForRaptor = 100;
        });
        await IngestAsync(sp, ct);

        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.Equal([DocumentId], result.Reindexed);
        Assert.Equal(Paragraphs, (await StoredAsync(ct)).Count);
    }

    [Fact]
    public async Task Reindex_OnAStoreThatCannotReadChunksBack_FailsBeforeDeletingAnything()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build();
        await IngestAsync(sp, ct);
        var before = await StoredAsync(ct);
        _store.CanLookUp = false;

        var result = await SwitchModelAndReindexAsync(sp, ct);

        var (documentId, error) = Assert.Single(result.Failed);
        Assert.Equal(DocumentId, documentId);
        Assert.Contains(nameof(IChunkLookup), error, StringComparison.Ordinal);
        Assert.Equal(before.Count, (await StoredAsync(ct)).Count);
        Assert.Equal(OldModel, _stamps[DocumentId].ModelId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reindex_WhenTheWriteFails_KeepsTheSummaries_AndARestartedHostFinishesTheRun(bool storeLeaves)
    {
        var ct = TestContext.Current.CancellationToken;
        List<TextChunk> before;
        await using (var sp = Build(o => o.StoreLeafChunks = storeLeaves))
        {
            await IngestAsync(sp, ct);
            before = await StoredAsync(ct);
            _store.FailSummaryWrites = true;

            var failed = await SwitchModelAndReindexAsync(sp, ct);

            Assert.Equal(DocumentId, Assert.Single(failed.Failed).DocumentId);
            Assert.Equal(before.Select(c => c.ChunkIndex), (await StoredAsync(ct)).Select(c => c.ChunkIndex));
            Assert.Equal(0, _stamps[DocumentId].Dimension);
        }

        _store.FailSummaryWrites = false;
        await using var restarted = Build(o => o.StoreLeafChunks = storeLeaves);
        var retried = await SwitchModelAndReindexAsync(restarted, ct);

        Assert.Equal([DocumentId], retried.Reindexed);
        Assert.Equal(before.Select(c => (c.ChunkIndex, c.Text)), (await StoredAsync(ct)).Select(c => (c.ChunkIndex, c.Text)));
    }

    /// <remarks>
    /// The document would be deleted before its summaries are written again, and a failed write would
    /// lose them. The retry would then find none and report the document as re-indexed (#1386).
    /// </remarks>
    [Theory]
    [InlineData("no range delete", true)]
    [InlineData("no range delete", false)]
    [InlineData("sparse vectors it cannot clear", true)]
    [InlineData("a federation over one", true)]
    public async Task Reindex_OnAStoreThatDeletesFirst_LeavesADocumentWithSummariesAlone(string kind, bool storeLeaves)
    {
        var ct = TestContext.Current.CancellationToken;
        using var secondary = new InMemoryVectorStore();
        using var sparse = new SparseTestStore(_store.Inner);
        var target = kind.StartsWith("sparse", StringComparison.Ordinal) ? sparse : _store;
        target.CanDeleteRange = ReferenceEquals(target, sparse);
        IVectorStore store = kind.StartsWith("a federation", StringComparison.Ordinal)
            ? new FederatedVectorStore([target, secondary], new FederatedStoreOptions())
            : target;
        await using var sp = Build(o => o.StoreLeafChunks = storeLeaves, store);
        await IngestAsync(sp, ct);
        var before = await StoredAsync(ct);
        Assert.Contains(before, IsSummary);

        target.FailSummaryWrites = true;
        var first = await SwitchModelAndReindexAsync(sp, ct);
        target.FailSummaryWrites = false;
        var retried = await SwitchModelAndReindexAsync(sp, ct);

        Assert.All([first, retried], result =>
        {
            Assert.Empty(result.Reindexed);
            var (documentId, error) = Assert.Single(result.Failed);
            Assert.Equal(DocumentId, documentId);
            Assert.Contains("Re-ingest", error, StringComparison.Ordinal);
        });
        Assert.Equal(before.Select(c => (c.ChunkIndex, c.Text)), (await StoredAsync(ct)).Select(c => (c.ChunkIndex, c.Text)));
        Assert.Equal((OldModel, 8), _stamps[DocumentId]);

        // The way out that the message names.
        await IngestAsync(sp, ct);
        Assert.Equal((NewModel, 8), _stamps[DocumentId]);
        Assert.All(await SummariesAsync(ct), c => Assert.Equal<MetadataValue>(NewModel, c.Metadata["embedding_model"]));
        Assert.Equal(before.Count, (await StoredAsync(ct)).Count);
    }

    /// <remarks>A run meets such a document every time, so it should not pay for the embeddings first.</remarks>
    [Fact]
    public async Task Prepare_OnAStoreThatDeletesFirst_EmbedsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.CanDeleteRange = false;
        _tracked = [Chunk(0, summary: false)];
        await _store.StoreAsync([new EmbeddedChunk { Chunk = Chunk(1, summary: true), Embedding = new float[8] }], ct);
        var before = _embedder.Calls.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Participant(new RaptorOptions()).PrepareDocumentAsync(DocumentId, Embedding(), ct));

        Assert.Equal(before, _embedder.Calls.Count);
    }

    [Fact]
    public async Task Prepare_OnAFederation_IgnoresASummaryOnlyASecondaryHolds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var secondary = new InMemoryVectorStore();
        await secondary.StoreAsync([new EmbeddedChunk { Chunk = Chunk(1, summary: true), Embedding = new float[8] }], ct);
        _tracked = [Chunk(0, summary: false)];
        var federation = new FederatedVectorStore([_store, secondary], new FederatedStoreOptions());
        var participant = new RaptorSummaryReembedder(
            new RaptorOptions { TreeScope = RaptorTreeScope.PerDocument }, federation, DataManager());

        Assert.Null(await participant.PrepareDocumentAsync(DocumentId, Embedding(), ct));
    }

    [Fact]
    public async Task Reindex_AfterAFailedWriteAndANewVersion_DoesNotRestoreTheOldSummaries()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build();
        await IngestAsync(sp, ct);
        _store.FailSummaryWrites = true;
        _ = await SwitchModelAndReindexAsync(sp, ct);
        _store.FailSummaryWrites = false;

        // One paragraph is below MinChunksForRaptor, so the new version has no tree.
        _versioning.ModelId = OldModel;
        await IngestAsync(sp, ct, paragraphs: 1);
        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.Equal([DocumentId], result.Reindexed);
        Assert.Empty(await SummariesAsync(ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reindex_AfterAFailedWriteAndANewIngestOfTheSameText_KeepsWhatThatIngestStored(bool smallerTree)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build(o => o.MaxClusters = 4);
        await IngestAsync(sp, ct);
        var old = await SummariesAsync(ct);
        _store.FailSummaryWrites = true;
        _ = await SwitchModelAndReindexAsync(sp, ct);
        _store.FailSummaryWrites = false;

        // The same leaves and the same summary text, with fewer summaries or none.
        var options = sp.GetRequiredService<RaptorOptions>();
        if (smallerTree)
            options.MaxClusters = 2;
        else
            options.Enabled = false;
        _versioning.ModelId = OldModel;
        await IngestAsync(sp, ct);
        var current = await SummariesAsync(ct);
        Assert.True(current.Count < old.Count, "the new ingest should store fewer summaries");
        Assert.Equal(smallerTree, current.Count > 0);

        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.Equal([DocumentId], result.Reindexed);
        Assert.Equal(current.Select(c => c.ChunkIndex), (await SummariesAsync(ct)).Select(c => c.ChunkIndex));
    }

    [Fact]
    public async Task Reindex_RegeneratesTheSummariesSparseVectors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sparseStore = new InMemoryVectorStore();
        var sparse = Substitute.For<ISparseEmbeddingGenerator>();
        sparse.GenerateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new SparseVector { Indices = new[] { 1 }, Values = new[] { 1f } }));
        await using var sp = Build(store: sparseStore, configureServices: s => s.AddSingleton(sparse));
        await IngestAsync(sp, ct);

        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.Equal([DocumentId], result.Reindexed);
        var hits = await sparseStore.SearchSparseAsync(new SparseVector { Indices = new[] { 1 }, Values = new[] { 1f } }, new SearchOptions { TopK = 100 }, ct);
        Assert.Contains(hits, h => IsSummary(h.Chunk));
    }

    /// <remarks>
    /// The summaries are read back from the store with the stamp of their old model in the metadata,
    /// so the re-index has to replace it.
    /// </remarks>
    [Fact]
    public async Task IngestAndReindex_StampEveryStoredChunkWithTheModelThatEmbeddedIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build();
        await IngestAsync(sp, ct);
        Assert.NotEmpty(await SummariesAsync(ct));
        Assert.All(await StoredAsync(ct), c => Assert.Equal<MetadataValue>(OldModel, c.Metadata["embedding_model"]));

        await SwitchModelAndReindexAsync(sp, ct);

        Assert.NotEmpty(await SummariesAsync(ct));
        Assert.All(await StoredAsync(ct), c => Assert.Equal<MetadataValue>(NewModel, c.Metadata["embedding_model"]));
        Assert.All(_tracked, c => Assert.False(c.Metadata.ContainsKey("embedding_model")));
    }

    [Fact]
    public async Task UseRaptorTwice_RegistersOneParticipant()
    {
        await using var sp = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embedder)
            .AddSingleton<IVectorStore>(_store)
            .AddRagNet(rag => rag
                .UseRaptor(o => o.TreeScope = RaptorTreeScope.PerDocument)
                .UseRaptor(o => o.TreeScope = RaptorTreeScope.PerDocument))
            .BuildServiceProvider();

        Assert.Single(sp.GetServices<IReindexParticipant>());
    }

    [Fact]
    public async Task Prepare_ReadsMoreThanOnePageOfSummaries_AndStopsAtTheFirstGap()
    {
        var ct = TestContext.Current.CancellationToken;
        _tracked = [Chunk(0, summary: false)];
        await _store.StoreAsync(
            [.. Enumerable.Range(1, 300).Append(302).Select(i => new EmbeddedChunk { Chunk = Chunk(i, summary: true), Embedding = new float[8] })], ct);
        var before = _embedder.Calls.Count;

        var write = await Participant(new RaptorOptions()).PrepareDocumentAsync(DocumentId, Embedding(), ct);

        Assert.NotNull(write);
        Assert.Equal(300, _embedder.Calls.Skip(before).Sum(c => c.Inputs.Count));
    }

    /// <summary>
    /// Four leaves, 0 to 3. Each case lists the summaries from index 4 as "level:children", and how
    /// many of them belong to the current tree; the rest is the tail of an older one.
    /// </summary>
    [Theory]
    [InlineData("1:0,1|1:2,3", 2)]
    [InlineData("1:0,1|1:2,3|2:4,5", 3)]
    [InlineData("1:0,1,2,3|1:2,3", 1)]
    [InlineData("1:0,1|1:2,3|1:3|2:4,5,6", 2)]
    [InlineData("1:0,1|1:2,3|2:4,5|2:6,7", 3)]
    [InlineData("1:0,1|1:9", 2)]
    [InlineData("1:|1:", 2)]
    public async Task Prepare_LeavesOutTheTailOfAnOlderTree(string stored, int current)
    {
        var ct = TestContext.Current.CancellationToken;
        _tracked = [.. Enumerable.Range(0, 4).Select(i => Chunk(i, summary: false))];
        var summaries = stored.Split('|').Select((entry, i) =>
        {
            var chunk = Chunk(4 + i, summary: true);
            var parts = entry.Split(':');
            chunk.Metadata["raptor_level"] = parts[0];
            chunk.Metadata["raptor_child_ids"] = parts[1];
            return new EmbeddedChunk { Chunk = chunk, Embedding = new float[8] };
        });
        await _store.StoreAsync([.. summaries], ct);

        var write = await Participant(new RaptorOptions()).PrepareDocumentAsync(DocumentId, Embedding(), ct);

        Assert.NotNull(write);
        Assert.Equal(Enumerable.Range(4, current), write.DocumentChunks.Select(c => c.Chunk.ChunkIndex));
    }

    [Fact]
    public async Task Prepare_WithoutADataManager_FailsUnderPerDocumentScopeOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var perDocument = new RaptorSummaryReembedder(
            new RaptorOptions { TreeScope = RaptorTreeScope.PerDocument }, _store, dataManager: null);
        var corpus = new RaptorSummaryReembedder(
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus }, _store, dataManager: null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => perDocument.PrepareDocumentAsync(DocumentId, Embedding(), ct));

        Assert.Contains(nameof(IRagDataManager), error.Message, StringComparison.Ordinal);
        Assert.Null(await corpus.PrepareDocumentAsync(DocumentId, Embedding(), ct));
    }

    [Fact]
    public async Task Prepare_WhenItsDataManagerDoesNotHoldTheDocument_Fails()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync([new EmbeddedChunk { Chunk = Chunk(1, summary: true), Embedding = new float[8] }], ct);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Participant(new RaptorOptions()).PrepareDocumentAsync(DocumentId, Embedding(), ct));

        Assert.Contains(nameof(IRagDataManager), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheParticipant_NamesTheStoreItsSummariesAreIn() =>
        Assert.Same(_store, ((IReindexParticipant)Participant(new RaptorOptions())).DocumentStore);

    private RaptorSummaryReembedder Participant(RaptorOptions options)
    {
        options.TreeScope = RaptorTreeScope.PerDocument;
        return new RaptorSummaryReembedder(options, _store, DataManager());
    }

    private ReindexEmbedding Embedding() => new(_embedder, NewModel, purposes: null, batchSize: 100);

    private static TextChunk Chunk(int index, bool summary)
    {
        var chunk = new TextChunk { Text = $"text {index}", DocumentId = new DocumentId(DocumentId), ChunkIndex = index };
        if (summary)
            chunk.Metadata["raptor_level"] = "1";
        return chunk;
    }

    private ServiceProvider Build(
        Action<RaptorOptions>? configure = null,
        IVectorStore? store = null,
        Action<IServiceCollection>? configureServices = null)
    {
        _helpers.SetupChatClient("a summary");
        var services = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embedder)
            .AddSingleton(store ?? _store)
            .AddSingleton(DataManager())
            .AddSingleton(VersionStore())
            .AddSingleton(_versioning);
        configureServices?.Invoke(services);
        return services
            .AddRagNet(rag => rag.UseRaptor(o =>
            {
                o.TreeScope = RaptorTreeScope.PerDocument;
                o.MinChunksForRaptor = 2;
                o.MaxClusters = 2;
                o.MaxTreeDepth = 1;
                configure?.Invoke(o);
            }))
            .BuildServiceProvider();
    }

    private IRagDataManager DataManager()
    {
        var dataManager = Substitute.For<IRagDataManager>();
        dataManager.When(d => d.Add(Arg.Any<DocumentMetadata>(), Arg.Any<IReadOnlyList<TextChunk>>()))
            .Do(call => _tracked = [.. call.Arg<IReadOnlyList<TextChunk>>()]);
        dataManager.GetChunksAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(_ => _tracked);
        return dataManager;
    }

    private IEmbeddingVersionStore VersionStore()
    {
        var versions = Substitute.For<IEmbeddingVersionStore>();
        versions.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _stamps[call.ArgAt<string>(0)] = (call.ArgAt<string>(1), call.ArgAt<int>(2));
                return Task.CompletedTask;
            });
        versions.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            _stamps.Select(s => new EmbeddingVersionStamp
            {
                DocumentId = s.Key,
                ModelId = s.Value.ModelId,
                Dimension = s.Value.Dimension,
                EmbeddedAt = DateTimeOffset.UnixEpoch,
            }).ToList());
        return versions;
    }

    private static async Task IngestAsync(IServiceProvider sp, CancellationToken ct, int paragraphs = Paragraphs)
    {
        var text = string.Join("\n\n", Enumerable.Range(0, paragraphs).Select(i =>
            $"paragraph {i}. " + string.Join(" ", Enumerable.Repeat("telemetry ingestion pipeline text", 12))));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        var result = await sp.GetRequiredService<IIngestor>().IngestAsync(
            stream,
            new DocumentMetadata { DocumentId = new DocumentId(DocumentId), FileName = "a.txt", ContentType = "text/plain" },
            new IngestionOptions { Overwrite = true },
            cancellationToken: ct);
        Assert.True(result.IsSuccess, "ingestion should succeed");
    }

    private async Task<ReindexResult> SwitchModelAndReindexAsync(IServiceProvider sp, CancellationToken ct)
    {
        _versioning.ModelId = NewModel;
        return await sp.GetRequiredService<IRagPipeline>().ReindexStaleAsync(sp, cancellationToken: ct);
    }

    private async Task<List<TextChunk>> SummariesAsync(CancellationToken ct) =>
        [.. (await StoredAsync(ct)).Where(IsSummary)];

    private async Task<List<TextChunk>> StoredAsync(CancellationToken ct)
    {
        var keys = Enumerable.Range(0, 100).Select(i => new ChunkKey(DocumentId, i)).ToList();
        var chunks = await _store.Inner.GetChunksAsync(keys, ct);
        return [.. chunks.OrderBy(c => c.ChunkIndex)];
    }

    private static bool IsSummary(TextChunk chunk) => chunk.Metadata.ContainsKey("raptor_level");

    /// <summary>A vector per text, in a half of the space the other model never uses.</summary>
    private static float[] VectorOf(string modelId, string text)
    {
        var offset = string.Equals(modelId, OldModel, StringComparison.Ordinal) ? 0 : 4;
        var vector = new float[8];
        for (var i = 0; i < text.Length; i++)
            vector[offset + (i % 4)] += text[i];

        // Paragraph numbers pull the leaves apart into four groups, so a tree can have four summaries.
        var digit = text.FirstOrDefault(char.IsAsciiDigit);
        if (digit != default)
            vector[offset + (digit % 4)] += 50_000;
        return vector;
    }

    /// <summary>An in-memory store whose chunk lookup and summary writes a test can switch off.</summary>
    private class TestStore(InMemoryVectorStore? inner = null) : IVectorStore, IChunkLookup, IDisposable
    {
        public InMemoryVectorStore Inner { get; } = inner ?? new();

        public bool CanLookUp { get; set; } = true;

        public bool FailSummaryWrites { get; set; }

        public List<TextChunk> Written { get; } = [];

        public bool SupportsChunkLookup => CanLookUp;

        public bool CanDeleteRange { get; set; } = true;

        public bool SupportsDeleteChunkIndexRange => CanDeleteRange;

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            if (FailSummaryWrites && chunks.Any(c => IsSummary(c.Chunk)))
                throw new InvalidOperationException("the store is down");
            Written.AddRange(chunks.Select(c => c.Chunk));
            return Inner.StoreAsync(chunks, cancellationToken);
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
            Inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);

        public Task<IReadOnlyList<TextChunk>> GetChunksAsync(
            IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default) =>
            Inner.GetChunksAsync(keys, cancellationToken);

        public void Dispose() => Inner.Dispose();
    }

    /// <summary>A store that holds sparse vectors, and can neither clear nor replace them.</summary>
    private sealed class SparseTestStore(InMemoryVectorStore inner) : TestStore(inner), ISparseSearchable
    {
        public Task StoreSparseAsync(
            IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items, CancellationToken cancellationToken = default) =>
            Inner.StoreSparseAsync(items, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
            SparseVector query, SearchOptions options, CancellationToken cancellationToken = default) =>
            Inner.SearchSparseAsync(query, options, cancellationToken);
    }
}
