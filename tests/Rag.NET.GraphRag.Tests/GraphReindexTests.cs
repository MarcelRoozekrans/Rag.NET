using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// <c>ReindexStaleAsync</c> re-embeds GraphRAG's chunk store with the documents (#1189): entity and
/// relationship chunks with their document, community report sets by the stamp in their metadata,
/// and <see cref="GraphChunkReembedder.ReembedAllAsync"/> everything, once.
/// </summary>
/// <remarks>
/// Model "a" embeds every text as (1, 0, 0) and model "b" as (0, 1, 0), so a search for (0, 1, 0)
/// with a minimum score near 1 returns exactly the chunks embedded by "b".
/// </remarks>
public sealed class GraphReindexTests
{
    private const string DocumentId = "doc-1";
    private const string ModelA = "provider/a";
    private const string ModelB = "provider/b";

    private static readonly float[] VectorB = [0f, 1f, 0f];

    private const string TwoEntitiesAndARelationship = """
        {"entities":[{"name":"Acme","type":"Organization","description":"Makes anvils"},
        {"name":"Beta","type":"Organization","description":"Buys anvils"}],
        "relationships":[{"source":"Acme","target":"Beta","description":"supplies","weight":1.0}]}
        """;

    // ── Fakes ────────────────────────────────────────────────────────────────

    /// <summary>An embedder whose model can be switched, recording each call and its options.</summary>
    private sealed class SwitchableEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly Lock _gate = new();
        private readonly List<(IReadOnlyList<string> Inputs, EmbeddingGenerationOptions? Options)> _calls = [];

        public string Model { get; set; } = "a";

        public IReadOnlyList<(IReadOnlyList<string> Inputs, EmbeddingGenerationOptions? Options)> Calls
        {
            get { lock (_gate) return [.. _calls]; }
        }

        public void ClearCalls()
        {
            lock (_gate) _calls.Clear();
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var inputs = values.ToList();
            lock (_gate) _calls.Add((inputs, options));
            float[] vector = string.Equals(Model, "a", StringComparison.Ordinal) ? [1f, 0f, 0f] : [0f, 1f, 0f];
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                inputs.Select(_ => new Embedding<float>((float[])vector.Clone()))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata)
                ? new EmbeddingGeneratorMetadata("provider", defaultModelId: Model)
                : null;

        public void Dispose() { }
    }

    private sealed class VersionStore : IEmbeddingVersionStore
    {
        public Dictionary<string, (string ModelId, int Dimension)> Rows { get; } = new(StringComparer.Ordinal);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetAsync(string documentId, string modelId, int dimension, CancellationToken cancellationToken = default)
        {
            lock (Rows) Rows[documentId] = (modelId, dimension);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<EmbeddingVersionStamp>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            lock (Rows)
            {
                return Task.FromResult<IReadOnlyList<EmbeddingVersionStamp>>(
                [
                    .. Rows.Select(kv => new EmbeddingVersionStamp
                    {
                        DocumentId = kv.Key, ModelId = kv.Value.ModelId, Dimension = kv.Value.Dimension,
                        EmbeddedAt = DateTimeOffset.UtcNow,
                    }),
                ]);
            }
        }

        public Task RemoveAsync(string documentId, CancellationToken cancellationToken = default)
        {
            lock (Rows) Rows.Remove(documentId);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A store that never replaces a chunk by its key, as dense Qdrant did not before #1196: every
    /// write adds a record. It can fail writes of graph chunks, which have negative indices, on request.
    /// </summary>
    private sealed class AppendingVectorStore : IVectorStore, IChunkLookup
    {
        private readonly List<EmbeddedChunk> _records = [];

        public bool FailGraphWrites { get; set; }

        /// <summary>Says the lookup cannot reach every chunk, as a federation with a partial member does.</summary>
        public bool PartialLookup { get; init; }

        bool IChunkLookup.SupportsLookupOfEveryChunk => !PartialLookup;

        public int Count(string documentId, Func<int, bool> index)
        {
            lock (_records)
                return _records.Count(r => string.Equals(r.Chunk.DocumentId.Value, documentId, StringComparison.Ordinal) && index(r.Chunk.ChunkIndex));
        }

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            if (FailGraphWrites && chunks.Any(c => c.Chunk.ChunkIndex < 0))
                throw new InvalidOperationException("graph write boom");
            lock (_records) _records.AddRange(chunks);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default)
        {
            lock (_records)
            {
                return Task.FromResult<IReadOnlyList<SearchResult>>(
                [
                    .. _records.Select(r => new SearchResult { Chunk = r.Chunk, Score = Cosine(queryEmbedding.Span, r.Embedding.Span) })
                        .Where(r => r.Score >= options.MinScore)
                        .Take(options.TopK),
                ]);
            }
        }

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
        {
            lock (_records) _records.RemoveAll(r => string.Equals(r.Chunk.DocumentId.Value, documentId, StringComparison.Ordinal));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TextChunk>> GetChunksAsync(IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
        {
            var wanted = keys.ToHashSet();
            lock (_records)
            {
                return Task.FromResult<IReadOnlyList<TextChunk>>(
                    [.. _records.Select(r => r.Chunk).Where(c => wanted.Contains(new ChunkKey(c.DocumentId.Value, c.ChunkIndex)))]);
            }
        }

        private static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            double dot = 0, na = 0, nb = 0;
            for (var i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                na += a[i] * a[i];
                nb += b[i] * b[i];
            }

            return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
        }
    }

    /// <summary>One ingested document, the stores it went to, and the services to re-index with.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required SwitchableEmbedder Embedder { get; init; }
        public required VersionStore Versions { get; init; }
        public required IVectorStore Chunks { get; init; }

        public IRagPipeline Pipeline { get; } = Substitute.For<IRagPipeline>();

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static async Task<Fixture> IngestAsync(
        bool withPurpose = false,
        bool sharedStore = false,
        bool withDataManager = true,
        IVectorStore? chunkStore = null,
        string extraction = TwoEntitiesAndARelationship,
        string[]? documentIds = null)
    {
        var ct = TestContext.Current.CancellationToken;
        documentIds ??= [DocumentId];
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, extraction)]));
        var embedder = new SwitchableEmbedder();
        var versions = new VersionStore();
        IVectorStore documents = sharedStore && chunkStore is not null ? chunkStore : new InMemoryVectorStore();
        var chunks = chunkStore ?? (sharedStore ? documents : new InMemoryVectorStore());

        var services = new ServiceCollection();
        services.AddSingleton(chat);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder);
        services.AddSingleton<IVectorStore>(documents);
        services.AddSingleton<IEmbeddingVersionStore>(versions);
        if (withDataManager)
        {
            var dataManager = Substitute.For<IRagDataManager>();
            foreach (var id in documentIds)
            {
                dataManager.GetChunksAsync(id, Arg.Any<CancellationToken>()).Returns(
                    (IReadOnlyList<TextChunk>)[new TextChunk { Text = "Acme supplies anvils to Beta.", DocumentId = new DocumentId(id), ChunkIndex = 0 }]);
            }

            dataManager.GetDocumentsAsync(Arg.Any<CancellationToken>()).Returns((IReadOnlyList<DocumentSummary>)[]);
            services.AddSingleton(dataManager);
        }

        services.AddRagNet(rag =>
        {
            rag.UseGraphRag(o => o.GleaningPasses = 0, chunks: c => c.Use(chunks));
            if (withPurpose)
                rag.UseEmbeddingPurpose("e5", PurposeHooks.Options().Hook);
        });
        var provider = services.BuildServiceProvider();

        foreach (var id in documentIds)
        {
            using var stream = new MemoryStream("Acme supplies anvils to Beta."u8.ToArray());
            var result = await provider.GetRequiredService<IIngestor>().IngestAsync(
                stream,
                new DocumentMetadata { DocumentId = new DocumentId(id), FileName = id + ".txt", ContentType = "text/plain" },
                new IngestionOptions(),
                progress: null,
                cancellationToken: ct);
            Assert.True(result.IsSuccess);
        }

        return new Fixture { Provider = provider, Embedder = embedder, Versions = versions, Chunks = chunks };
    }

    private static async Task<IReadOnlyList<TextChunk>> ReadAsync(IVectorStore store, string id, int count)
    {
        var keys = Enumerable.Range(1, count).Select(i => new ChunkKey(id, -i)).ToList();
        return await ((IChunkLookup)store).GetChunksAsync(keys, TestContext.Current.CancellationToken);
    }

    /// <summary>The (id, index) of every chunk under <paramref name="id"/> embedded by model "b".</summary>
    private static async Task<HashSet<int>> EmbeddedByBAsync(IVectorStore store, string id)
    {
        var hits = await store.SearchAsync(
            VectorB, new SearchOptions { TopK = 1000, MinScore = 0.99 }, TestContext.Current.CancellationToken);
        return [.. hits.Where(h => string.Equals(h.Chunk.DocumentId.Value, id, StringComparison.Ordinal)).Select(h => h.Chunk.ChunkIndex)];
    }

    private static async Task<string> ReportSetIdAsync(Fixture fixture)
    {
        var state = await fixture.Provider.GetRequiredService<IGraphStore>()
            .GetReportPublicationAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(state);
        return ReportPublication.DocumentIdFor(state.Generation);
    }

    private static async Task<int> ReportCountAsync(Fixture fixture) =>
        (await fixture.Provider.GetRequiredService<IGraphStore>().GetFullGraphAsync(TestContext.Current.CancellationToken))
            .Communities.Count;

    // ── Entity and relationship chunks follow their document ─────────────────

    [Fact]
    public async Task AModelSwitch_ReembedsTheDocumentsEntityAndRelationshipChunks_KeepingTextAndMetadata()
    {
        await using var fixture = await IngestAsync();
        var before = await ReadAsync(fixture.Chunks, DocumentId, 3);
        Assert.Equal(3, before.Count);
        Assert.Equal(ModelA, fixture.Versions.Rows[DocumentId].ModelId);

        fixture.Embedder.Model = "b";
        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        Assert.Empty(result.Failed);
        Assert.Equal([-3, -2, -1], (await EmbeddedByBAsync(fixture.Chunks, DocumentId)).Order());
        var after = await ReadAsync(fixture.Chunks, DocumentId, 3);
        foreach (var chunk in before)
        {
            var same = Assert.Single(after, c => c.ChunkIndex == chunk.ChunkIndex);
            Assert.Equal(chunk.Text, same.Text);
            Assert.Equal(chunk.Metadata.Count, same.Metadata.Count);
            foreach (var (key, value) in chunk.Metadata)
            {
                // The one key that has to change: it names the model of the new vector (#1104).
                Assert.Equal(
                    string.Equals(key, ReservedMetadataKeys.EmbeddingModel, StringComparison.Ordinal) ? ModelB : value,
                    same.Metadata[key]);
            }
        }

        Assert.Equal(ModelB, fixture.Versions.Rows[DocumentId].ModelId);
    }

    [Fact]
    public async Task WithAPurposeHook_TheGraphChunksAreReembeddedThroughIt_AsDocument()
    {
        await using var fixture = await IngestAsync(withPurpose: true);
        fixture.Embedder.Model = "b";
        fixture.Embedder.ClearCalls();

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        var graphCall = Assert.Single(fixture.Embedder.Calls, c => c.Inputs.Contains("Makes anvils", StringComparer.Ordinal));
        Assert.Same(PurposeHooks.Document, graphCall.Options);
        Assert.Equal(ModelB + "#purpose=e5", fixture.Versions.Rows[DocumentId].ModelId);
    }

    [Fact]
    public async Task WhenTheGraphChunkStoreIsTheDocumentStore_TheGraphChunksSurviveTheReindex_Reembedded()
    {
        await using var fixture = await IngestAsync(sharedStore: true);
        Assert.Equal(3, (await ReadAsync(fixture.Chunks, DocumentId, 3)).Count);

        fixture.Embedder.Model = "b";
        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        Assert.Equal(3, (await ReadAsync(fixture.Chunks, DocumentId, 3)).Count);
        Assert.Equal([-3, -2, -1, 0], (await EmbeddedByBAsync(fixture.Chunks, DocumentId)).Order());
    }

    /// <remarks>
    /// Storage deletes the whole document there, so the router has to know it shares the store
    /// (#1368).
    /// </remarks>
    [Fact]
    public async Task WhenTheSharedStoreCanOnlyDeleteADocument_AnIngestKeepsBothKindsOfChunk()
    {
        using var inner = new InMemoryVectorStore();
        await using var fixture = await IngestAsync(sharedStore: true, chunkStore: new DenseStoreView(inner));

        Assert.Equal(3, (await ReadAsync(fixture.Chunks, DocumentId, 3)).Count);
        Assert.Single(await inner.GetChunksAsync([new ChunkKey(DocumentId, 0)], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AGraphChunkStoreWithoutChunkLookup_FailsTheDocument_NamingIChunkLookup()
    {
        var store = Substitute.For<IVectorStore>();
        await using var fixture = await IngestAsync(chunkStore: store);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        var failure = Assert.Single(result.Failed, f => string.Equals(f.DocumentId, DocumentId, StringComparison.Ordinal));
        Assert.Contains(nameof(IChunkLookup), failure.Error, StringComparison.Ordinal);
        Assert.Equal(ModelA, fixture.Versions.Rows[DocumentId].ModelId);
    }

    // ── Report sets ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Detection_StampsEveryReportChunkWithTheModelAndDimension()
    {
        await using var fixture = await IngestAsync();
        var setId = await ReportSetIdAsync(fixture);

        var reports = await ReadAsync(fixture.Chunks, setId, await ReportCountAsync(fixture));

        Assert.NotEmpty(reports);
        Assert.All(reports, r =>
        {
            Assert.Equal(ModelA, r.Metadata["graph_embedding_model"].ToString());
            Assert.Equal("3", r.Metadata["graph_embedding_dimension"].ToString());
        });
    }

    [Fact]
    public async Task AStaleReportSet_IsReembeddedAndRestamped_UnderItsGenerationId()
    {
        await using var fixture = await IngestAsync();
        var setId = await ReportSetIdAsync(fixture);
        var count = await ReportCountAsync(fixture);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(setId, result.Reindexed, StringComparer.Ordinal);
        Assert.Equal(count, (await EmbeddedByBAsync(fixture.Chunks, setId)).Count);
        Assert.All(await ReadAsync(fixture.Chunks, setId, count), r =>
            Assert.Equal(ModelB, r.Metadata["graph_embedding_model"].ToString()));
    }

    [Fact]
    public async Task AFreshReportSet_IsLeftAlone()
    {
        await using var fixture = await IngestAsync();
        fixture.Embedder.ClearCalls();

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result.Reindexed);
        Assert.Empty(result.Unstamped);
        Assert.Single(fixture.Embedder.Calls); // the dimension probe
    }

    [Fact]
    public async Task AnUnstampedReportSet_IsListedUnstamped_AndReembeddedWhenIncluded()
    {
        await using var fixture = await IngestAsync();
        var ct = TestContext.Current.CancellationToken;
        var setId = await ReportSetIdAsync(fixture);
        var count = await ReportCountAsync(fixture);
        var unstamped = (await ReadAsync(fixture.Chunks, setId, count)).Select(c => new EmbeddedChunk
        {
            Chunk = c with
            {
                Metadata = new Dictionary<string, MetadataValue>(
                    c.Metadata.Where(kv => !kv.Key.StartsWith("graph_embedding_", StringComparison.Ordinal)), StringComparer.Ordinal),
            },
            Embedding = new float[] { 1f, 0f, 0f },
        }).ToList();
        await fixture.Chunks.StoreAsync(unstamped, ct);

        var listed = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);

        Assert.Equal([setId], listed.Unstamped);
        Assert.Empty(await EmbeddedByBAsync(fixture.Chunks, setId));

        fixture.Embedder.Model = "b";
        var included = await fixture.Pipeline.ReindexStaleAsync(
            fixture.Versions,
            fixture.Embedder,
            fixture.Provider.GetRequiredService<IVectorStore>(),
            embeddingPurpose: null,
            fixture.Provider.GetServices<IReindexParticipant>(),
            fixture.Provider.GetRequiredService<IRagDataManager>(),
            new EmbeddingVersioningOptions { IncludeUnstamped = true },
            ingestionOptions: null,
            sparseGenerator: null,
            logger: null,
            ct);

        Assert.Contains(setId, included.Reindexed, StringComparer.Ordinal);
        Assert.Equal(count, (await EmbeddedByBAsync(fixture.Chunks, setId)).Count);
    }

    [Fact]
    public async Task WithoutADataManager_AStaleReportSetIsOnlyReported()
    {
        await using var fixture = await IngestAsync(withDataManager: false);
        var setId = await ReportSetIdAsync(fixture);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(setId, result.ReportedStale, StringComparer.Ordinal);
        Assert.DoesNotContain(setId, result.Reindexed, StringComparer.Ordinal);
        Assert.Empty(await EmbeddedByBAsync(fixture.Chunks, setId));
        Assert.All(await ReadAsync(fixture.Chunks, setId, await ReportCountAsync(fixture)), r =>
            Assert.Equal(ModelA, r.Metadata["graph_embedding_model"].ToString()));
    }

    [Fact]
    public async Task ANewerGenerationPublishedDuringTheReembed_LeavesNoChunksOfTheRetiredGeneration()
    {
        await using var fixture = await IngestAsync();
        var ct = TestContext.Current.CancellationToken;
        var setId = await ReportSetIdAsync(fixture);
        fixture.Embedder.Model = "b";
        var reembedder = fixture.Provider.GetRequiredService<GraphChunkReembedder>();
        reembedder.ReportSetEmbeddedForTesting = async token =>
        {
            reembedder.ReportSetEmbeddedForTesting = null;
            _ = await fixture.Provider.GetRequiredService<GraphProjectionRebuilder>().RebuildAsync(token);
        };

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);

        var newer = await ReportSetIdAsync(fixture);
        Assert.NotEqual(setId, newer, StringComparer.Ordinal);
        Assert.DoesNotContain(setId, result.Reindexed, StringComparer.Ordinal);
        Assert.Empty(await ReadAsync(fixture.Chunks, setId, 16));
        Assert.NotEmpty(await ReadAsync(fixture.Chunks, newer, 16));
    }

    [Fact]
    public async Task TheSharedReportSetOfAnUnversionedGraphStore_IsReembeddedUnderItsLock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await chunks.StoreAsync(
        [
            ReportChunk(GraphProjectionRebuilder.ReportDocumentId, -1, ModelA),
            ReportChunk(GraphProjectionRebuilder.ReportDocumentId, -2, ModelA),
        ], ct);
        var embedder = new SwitchableEmbedder { Model = "b" };
        var sut = new GraphChunkReembedder(
            new GraphChunkStore(chunks), Substitute.For<IGraphStore>(), embedder, embeddingPurpose: null, versioning: null);
        var embedding = new ReindexEmbedding(embedder, ModelB, purposes: null, batchSize: 100);

        Task<IReadOnlyList<ReindexOutcome>> run;
        using (await DocumentLocks.Shared.AcquireAsync(GraphProjectionRebuilder.ReportDocumentId, ct))
        {
            run = sut.ReindexCorpusAsync(embedding, new ReindexCorpusMode(), ct);
            await Task.Delay(100, ct);
            Assert.False(run.IsCompleted);
            Assert.Empty(embedder.Calls);
        }

        var outcome = Assert.Single(await run);
        Assert.Equal(new ReindexOutcome(GraphProjectionRebuilder.ReportDocumentId, ReindexOutcomeKind.Reindexed), outcome);
        Assert.Equal([-2, -1], (await EmbeddedByBAsync(chunks, GraphProjectionRebuilder.ReportDocumentId)).Order());
    }

    // ── The one-time catch-up ────────────────────────────────────────────────

    [Fact]
    public async Task ReembedAll_ReembedsTheGraphChunksOfACurrentlyStampedDocument_AndTheReportSetWhateverItsStamp()
    {
        await using var fixture = await IngestAsync();
        var ct = TestContext.Current.CancellationToken;
        var setId = await ReportSetIdAsync(fixture);
        fixture.Embedder.Model = "b";

        // An install that re-indexed before this release: the document is stamped current, its graph
        // chunks still hold model "a"'s vectors, and the report set is stamped "b".
        await fixture.Versions.SetAsync(DocumentId, ModelB, 3, ct);
        var reports = await ReadAsync(fixture.Chunks, setId, await ReportCountAsync(fixture));
        await fixture.Chunks.StoreAsync(
            [.. reports.Select(r => new EmbeddedChunk
            {
                Chunk = r with { Metadata = new Dictionary<string, MetadataValue>(r.Metadata, StringComparer.Ordinal) { ["graph_embedding_model"] = ModelB } },
                Embedding = new float[] { 1f, 0f, 0f },
            })],
            ct);
        var stale = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);
        Assert.Empty(stale.Reindexed);

        var result = await fixture.Provider.GetRequiredService<GraphChunkReembedder>().ReembedAllAsync(cancellationToken: ct);

        Assert.Equal([DocumentId, setId], result.Reindexed);
        Assert.Empty(result.Failed);
        Assert.Equal([-3, -2, -1], (await EmbeddedByBAsync(fixture.Chunks, DocumentId)).Order());
        Assert.Equal(reports.Count, (await EmbeddedByBAsync(fixture.Chunks, setId)).Count);
    }

    // ── Stores that do not replace by key, and lost graph chunks ─────────────

    [Fact]
    public async Task OnAStoreThatDoesNotReplaceByKey_TheReindexLeavesOneCopyOfEachGraphChunk()
    {
        var store = new AppendingVectorStore();
        await using var fixture = await IngestAsync(chunkStore: store);
        var setId = await ReportSetIdAsync(fixture);
        var reports = store.Count(setId, i => i < 0);
        Assert.True(reports > 0);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        Assert.Contains(setId, result.Reindexed, StringComparer.Ordinal);
        Assert.Equal(3, store.Count(DocumentId, i => i < 0));
        Assert.Equal(reports, store.Count(setId, i => i < 0));
        Assert.Equal([-3, -2, -1], (await EmbeddedByBAsync(store, DocumentId)).Order());
    }

    [Fact]
    public async Task ReembedAll_OnAStoreThatDoesNotReplaceByKey_LeavesOneCopyOfEachGraphChunk()
    {
        var store = new AppendingVectorStore();
        await using var fixture = await IngestAsync(chunkStore: store);
        var setId = await ReportSetIdAsync(fixture);
        var reports = store.Count(setId, i => i < 0);
        fixture.Embedder.Model = "b";

        var result = await fixture.Provider.GetRequiredService<GraphChunkReembedder>()
            .ReembedAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([DocumentId, setId], result.Reindexed);
        Assert.Equal(3, store.Count(DocumentId, i => i < 0));
        Assert.Equal(reports, store.Count(setId, i => i < 0));
    }

    /// <remarks>
    /// On a store that can delete a range of chunk indices, the re-embedded chunks are written
    /// before anything is deleted, so a failed write leaves the old vectors searchable (#1213).
    /// </remarks>
    [Fact]
    public async Task AFailedWriteOnAStoreThatCanTrim_LeavesTheGraphChunksAndTheReportSet()
    {
        using var store = new RangeTrimmingVectorStore();
        await using var fixture = await IngestAsync(chunkStore: store);
        var setId = await ReportSetIdAsync(fixture);
        var reports = await ReportCountAsync(fixture);
        Assert.True(reports > 0);
        fixture.Embedder.Model = "b";
        store.FailWrites = true;

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(result.Failed, f => string.Equals(f.DocumentId, DocumentId, StringComparison.Ordinal));
        Assert.Contains(result.Failed, f => string.Equals(f.DocumentId, setId, StringComparison.Ordinal));
        Assert.Equal(3, (await ReadAsync(store, DocumentId, 3)).Count);
        Assert.Equal(reports, (await ReadAsync(store, setId, reports)).Count);
    }

    [Fact]
    public async Task OnAStoreThatCanTrim_TheReindexReembedsEveryGraphChunkInPlace()
    {
        using var store = new RangeTrimmingVectorStore();
        await using var fixture = await IngestAsync(chunkStore: store);
        var setId = await ReportSetIdAsync(fixture);
        var reports = await ReportCountAsync(fixture);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        Assert.Contains(setId, result.Reindexed, StringComparer.Ordinal);
        Assert.Equal([-3, -2, -1], (await EmbeddedByBAsync(store, DocumentId)).Order());
        Assert.Equal(reports, (await EmbeddedByBAsync(store, setId)).Count);
    }

    /// <remarks>
    /// In a shared store the run replaces the graph chunks together with the document's own, so a
    /// failed write removes neither and the next run has them to read (#1104).
    /// </remarks>
    [Fact]
    public async Task AFailedGraphWriteInASharedStoreThatCanTrim_KeepsTheGraphChunks_AndTheNextRunFinishes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new InMemoryVectorStore();
        var store = new DenseStoreView(inner) { Trims = true };
        await using var fixture = await IngestAsync(sharedStore: true, chunkStore: store);
        fixture.Embedder.Model = "b";
        store.FailGraphWrites = true;

        var first = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);

        Assert.Contains(first.Failed, f => string.Equals(f.DocumentId, DocumentId, StringComparison.Ordinal));
        Assert.Equal(3, (await ReadAsync(store, DocumentId, 3)).Count);
        store.FailGraphWrites = false;

        var second = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);

        Assert.Contains(DocumentId, second.Reindexed, StringComparer.Ordinal);
        Assert.Equal([-3, -2, -1, 0], (await EmbeddedByBAsync(store, DocumentId)).Order());
    }

    /// <remarks>Nothing searches graph chunks by sparse vector, and ingestion makes none (#1229).</remarks>
    [Fact]
    public async Task InASharedStore_TheReindexMakesNoSparseVectorsForGraphChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IngestAsync(sharedStore: true);
        fixture.Embedder.Model = "b";
        var term = new SparseVector { Indices = new[] { 1 }, Values = new[] { 1f } };
        var sparse = Substitute.For<ISparseEmbeddingGenerator>();
        sparse.GenerateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(term));
        var services = fixture.Provider;

        var result = await fixture.Pipeline.ReindexStaleAsync(
            fixture.Versions, fixture.Embedder, services.GetRequiredService<IVectorStore>(), embeddingPurpose: null,
            services.GetServices<IReindexParticipant>(), services.GetRequiredService<IRagDataManager>(),
            options: null, ingestionOptions: null, sparse, logger: null, ct);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        var hits = await ((ISparseSearchable)fixture.Chunks).SearchSparseAsync(term, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal(0, Assert.Single(hits).Chunk.ChunkIndex);
    }

    /// <remarks>
    /// The run writes to the primary, so a chunk that only a secondary holds must not be read and
    /// copied into it.
    /// </remarks>
    [Fact]
    public async Task OnAFederation_TheReindexIgnoresAGraphChunkOnlyASecondaryHolds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var primary = new InMemoryVectorStore();
        using var secondary = new InMemoryVectorStore();
        var store = new FederatedVectorStore([primary, secondary], new FederatedStoreOptions());
        await using var fixture = await IngestAsync(sharedStore: true, chunkStore: store);
        var foreign = new TextChunk { Text = "secondary", DocumentId = new DocumentId(DocumentId), ChunkIndex = -4 };
        foreign.Metadata["graph_type"] = "entity";
        await secondary.StoreAsync([new EmbeddedChunk { Chunk = foreign, Embedding = new float[3] }], ct);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);

        Assert.Contains(DocumentId, result.Reindexed, StringComparer.Ordinal);
        Assert.Equal([-3, -2, -1], (await ReadAsync(primary, DocumentId, 10)).Select(c => c.ChunkIndex).Order());
    }

    [Fact]
    public async Task GraphChunksLostToAFailedWriteInASharedStore_FailTheDocumentOnTheNextRun()
    {
        var store = new AppendingVectorStore();
        await using var fixture = await IngestAsync(sharedStore: true, chunkStore: store);
        Assert.Equal(3, store.Count(DocumentId, i => i < 0));
        fixture.Embedder.Model = "b";
        store.FailGraphWrites = true;

        var first = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(first.Failed, f => string.Equals(f.DocumentId, DocumentId, StringComparison.Ordinal));
        Assert.Equal(0, store.Count(DocumentId, i => i < 0));
        store.FailGraphWrites = false;

        var second = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        var failure = Assert.Single(second.Failed, f => string.Equals(f.DocumentId, DocumentId, StringComparison.Ordinal));
        Assert.Contains("Re-ingest", failure.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(DocumentId, second.Reindexed, StringComparer.Ordinal);
        Assert.Equal(ModelA, fixture.Versions.Rows[DocumentId].ModelId);
    }

    /// <remarks>
    /// A merged entity keeps every contributor's chunk ids but takes its type and source document
    /// from its last write. "Acme" was written by extraction last, and a mind map of "maponly" also
    /// named it; "Topic" was extracted from "hidden" and then written by a mind map of "mapped".
    /// Each document's own contributions decide, so "hidden" fails although no row names it (#1197).
    /// </remarks>
    [Fact]
    public async Task MissingGraphChunksFailOnlyADocumentKnownToHaveThem()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        var sut = new GraphChunkReembedder(
            new GraphChunkStore(chunks), MergedGraph(), new SwitchableEmbedder { Model = "b" }, embeddingPurpose: null, versioning: null);
        var embedding = new ReindexEmbedding(new SwitchableEmbedder { Model = "b" }, ModelB, purposes: null, batchSize: 100);

        Assert.Null(await sut.PrepareDocumentAsync("mapped", embedding, ct));
        Assert.Null(await sut.PrepareDocumentAsync("maponly", embedding, ct));
        Assert.Null(await sut.PrepareDocumentAsync("unknown", embedding, ct));
        Assert.Null(await sut.PrepareDocumentAsync("untyped", embedding, ct));
        foreach (var documentId in new[] { "extracted", "hidden" })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.PrepareDocumentAsync(documentId, embedding, ct));
            Assert.Contains("Re-ingest", ex.Message, StringComparison.Ordinal);
        }
    }

    /// <remarks>
    /// #1197: "doc-a" and "doc-b" both extract "Acme", and the merged row names "doc-b" as its
    /// source. "doc-a" still contributed an extracted entity, so once its graph chunks are gone the
    /// re-index has to fail it, not stamp it current without them.
    /// </remarks>
    [Fact]
    public async Task MissingGraphChunksFailADocumentWhoseEntitiesWereAllMergedIntoAnothersRow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IngestAsync(
            extraction: """{"entities":[{"name":"Acme","type":"Organization","description":"Makes anvils"}],"relationships":[]}""",
            documentIds: ["doc-a", "doc-b"]);
        var acme = Assert.Single((await fixture.Provider.GetRequiredService<IGraphStore>().GetFullGraphAsync(ct)).Entities);
        Assert.Equal("doc-b", acme.SourceDocumentId);
        await fixture.Chunks.DeleteByDocumentIdAsync("doc-a", ct);
        fixture.Embedder.Model = "b";
        var embedding = new ReindexEmbedding(fixture.Embedder, ModelB, purposes: null, batchSize: 100);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Provider.GetRequiredService<GraphChunkReembedder>().PrepareDocumentAsync("doc-a", embedding, ct));

        Assert.Contains("Re-ingest", ex.Message, StringComparison.Ordinal);
    }

    /// <remarks>
    /// A store that keeps the default contribution lookup answers it with a full graph read. A run
    /// meets many documents without graph chunks, every mind-map-only one among them, so it reads
    /// the graph once and answers each from that read, as the default would.
    /// </remarks>
    [Fact]
    public async Task OnAStoreWithTheDefaultContributionLookup_ARunReadsTheGraphOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        var graph = new DefaultContributionsGraphStore(MergedGraph());
        var sut = new GraphChunkReembedder(
            new GraphChunkStore(chunks), graph, new SwitchableEmbedder { Model = "b" }, embeddingPurpose: null, versioning: null);
        var embedding = new ReindexEmbedding(new SwitchableEmbedder { Model = "b" }, ModelB, purposes: null, batchSize: 100);

        Assert.Null(await sut.PrepareDocumentAsync("mapped", embedding, ct));
        Assert.Null(await sut.PrepareDocumentAsync("maponly", embedding, ct));
        Assert.Null(await sut.PrepareDocumentAsync("unknown", embedding, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.PrepareDocumentAsync("extracted", embedding, ct));

        Assert.Equal(1, graph.FullGraphLoads);

        var next = new ReindexEmbedding(new SwitchableEmbedder { Model = "b" }, ModelB, purposes: null, batchSize: 100);
        Assert.Null(await sut.PrepareDocumentAsync("mapped", next, ct));
        Assert.Equal(2, graph.FullGraphLoads);
    }

    /// <summary>Forwards only the required members, so every default on the interface runs; counts full reads.</summary>
    private sealed class DefaultContributionsGraphStore(IGraphStore inner) : IGraphStore
    {
        public int FullGraphLoads { get; private set; }

        public Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default)
        {
            FullGraphLoads++;
            return inner.GetFullGraphAsync(ct);
        }

        public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default) =>
            inner.AddEntitiesAsync(entities, ct);

        public Task SetPageRankScoresAsync(IReadOnlyDictionary<string, double> scores, CancellationToken ct = default) =>
            inner.SetPageRankScoresAsync(scores, ct);

        public Task AddRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default) =>
            inner.AddRelationshipsAsync(relationships, ct);

        public Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(string entityName, int depth, CancellationToken ct = default) =>
            inner.GetNeighborsAsync(entityName, depth, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(string entityName, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(entityName, ct);

        public Task SetCommunitiesAsync(IReadOnlyList<Community> communities, CancellationToken ct = default) =>
            inner.SetCommunitiesAsync(communities, ct);

        public Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(string entityName, CancellationToken ct = default) =>
            inner.GetCommunitiesForEntityAsync(entityName, ct);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default) =>
            inner.DeleteByDocumentIdAsync(documentId, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ReembedAll_ReachesAnExtractedDocumentBehindAMindMapWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await chunks.StoreAsync(
        [
            new EmbeddedChunk
            {
                Chunk = new TextChunk
                {
                    Text = "a topic", DocumentId = new DocumentId("hidden"), ChunkIndex = -1,
                    Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["graph_type"] = "entity" },
                },
                Embedding = new float[] { 1f, 0f, 0f },
            },
            new EmbeddedChunk
            {
                Chunk = new TextChunk
                {
                    Text = "makes anvils", DocumentId = new DocumentId("extracted"), ChunkIndex = -1,
                    Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["graph_type"] = "entity" },
                },
                Embedding = new float[] { 1f, 0f, 0f },
            },
        ], ct);
        var sut = new GraphChunkReembedder(
            new GraphChunkStore(chunks), MergedGraph(), new SwitchableEmbedder { Model = "b" }, embeddingPurpose: null, versioning: null);

        var result = await sut.ReembedAllAsync(cancellationToken: ct);

        Assert.Equal(["extracted", "hidden"], result.Reindexed);
        Assert.Empty(result.Failed);
        Assert.Equal([-1], (await EmbeddedByBAsync(chunks, "hidden")).Order());
    }

    private static IGraphStore MergedGraph()
    {
        var graph = Substitute.For<IGraphStore>();
        graph.GetFullGraphAsync(Arg.Any<CancellationToken>()).Returns(new GraphSnapshot(
            [
                new GraphEntity("Topic", "mind_map_node", "a topic") { SourceDocumentId = "mapped", SourceChunkIds = ["hidden_0", "mapped_0"] },
                new GraphEntity("Acme", "Organization", "makes anvils") { SourceDocumentId = "extracted", SourceChunkIds = ["maponly_0", "extracted_0"] },
            ],
            [],
            []));
        graph.GetDocumentContributionsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            (IReadOnlyList<GraphContribution>)(call.Arg<string>() switch
            {
                "mapped" => [new GraphContribution("Topic", "mind_map_node")],
                "hidden" => [new GraphContribution("Topic", "Concept")],
                "extracted" => [new GraphContribution("Acme", "Organization")],
                "maponly" => [new GraphContribution("Acme", "mind_map_node")],
                "untyped" => [new GraphContribution("Acme", null)],
                _ => [],
            }));
        return graph;
    }

    [Fact]
    public async Task AChunkStoreThatCannotReadEveryChunk_FailsTheDocument_AndDeletesNothing()
    {
        var store = new AppendingVectorStore { PartialLookup = true };
        await using var fixture = await IngestAsync(chunkStore: store);
        fixture.Embedder.Model = "b";

        var result = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: TestContext.Current.CancellationToken);

        var failure = Assert.Single(result.Failed, f => string.Equals(f.DocumentId, DocumentId, StringComparison.Ordinal));
        Assert.Contains(nameof(IChunkLookup.SupportsLookupOfEveryChunk), failure.Error, StringComparison.Ordinal);
        Assert.Equal(3, store.Count(DocumentId, i => i < 0));
        Assert.Equal(ModelA, fixture.Versions.Rows[DocumentId].ModelId);
    }

    [Fact]
    public async Task AGenerationZeroSetReembeddedWhileANewerGenerationPublishes_IsDeletedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await using var graph = new SqliteGraphStore(":memory:");
        Assert.Equal(0, (await graph.GetReportPublicationAsync(ct))!.Generation);
        await chunks.StoreAsync(
        [
            ReportChunk(GraphProjectionRebuilder.ReportDocumentId, -1, ModelA),
            ReportChunk(GraphProjectionRebuilder.ReportDocumentId, -2, ModelA),
        ], ct);
        var embedder = new SwitchableEmbedder { Model = "b" };
        var sut = new GraphChunkReembedder(new GraphChunkStore(chunks), graph, embedder, embeddingPurpose: null, versioning: null);
        long published = 0;
        sut.ReportSetEmbeddedForTesting = async token =>
        {
            // A versioned publisher of generation 1: commit, then publish, which deletes the shared id.
            var version = (await graph.GetGraphVersionAsync(token))!.Value;
            var commit = await graph.CommitCommunitiesAsync([], version, version, token);
            published = commit.Generation;
            Assert.True(await ReportPublication.PublishAsync(graph, chunks, commit.Generation, [], token));
        };

        var outcomes = await sut.ReindexCorpusAsync(
            new ReindexEmbedding(embedder, ModelB, purposes: null, batchSize: 100), new ReindexCorpusMode(), ct);

        Assert.True(published > 0);
        Assert.Empty(outcomes);
        Assert.Empty(await ReadAsync(chunks, GraphProjectionRebuilder.ReportDocumentId, 4));
    }

    [Fact]
    public async Task ReembedAll_ReachesEveryDocumentOfAMergedEntity()
    {
        await using var fixture = await IngestAsync(
            extraction: """{"entities":[{"name":"Acme","type":"Organization","description":"Makes anvils"}],"relationships":[]}""",
            documentIds: ["doc-a", "doc-b"]);
        var acme = Assert.Single((await fixture.Provider.GetRequiredService<IGraphStore>().GetFullGraphAsync(TestContext.Current.CancellationToken)).Entities);
        Assert.Equal("doc-b", acme.SourceDocumentId);
        fixture.Embedder.Model = "b";

        var result = await fixture.Provider.GetRequiredService<GraphChunkReembedder>()
            .ReembedAllAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("doc-a", result.Reindexed, StringComparer.Ordinal);
        Assert.Contains("doc-b", result.Reindexed, StringComparer.Ordinal);
        Assert.Equal([-1], (await EmbeddedByBAsync(fixture.Chunks, "doc-a")).Order());
    }

    /// <remarks>
    /// Graph chunks are read back with their metadata and stored again, so the re-index has to
    /// replace the stamp, in a shared store and in one of the graph's own (#1104).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IngestAndReindex_StampEveryGraphChunkWithTheModelThatEmbeddedIt(bool sharedStore)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IngestAsync(sharedStore: sharedStore);
        var setId = await ReportSetIdAsync(fixture);
        var reports = await ReportCountAsync(fixture);
        Assert.True(reports > 0);

        await AssertStampAsync(ModelA);

        fixture.Embedder.Model = "b";
        _ = await fixture.Pipeline.ReindexStaleAsync(fixture.Provider, cancellationToken: ct);

        await AssertStampAsync(ModelB);

        async Task AssertStampAsync(string model)
        {
            var document = await ReadAsync(fixture.Chunks, DocumentId, 10);
            Assert.Equal(3, document.Count);
            var set = await ReadAsync(fixture.Chunks, setId, reports);
            Assert.Equal(reports, set.Count);
            Assert.All([.. document, .. set], c => Assert.Equal<MetadataValue>(model, c.Metadata["embedding_model"]));
        }
    }

    [Fact]
    public async Task ARebuiltReportSet_CarriesTheModel()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IngestAsync();

        _ = await fixture.Provider.GetRequiredService<GraphProjectionRebuilder>().RebuildAsync(ct);

        var set = await ReadAsync(fixture.Chunks, await ReportSetIdAsync(fixture), await ReportCountAsync(fixture));
        Assert.NotEmpty(set);
        Assert.All(set, c => Assert.Equal<MetadataValue>(ModelA, c.Metadata["embedding_model"]));
    }

    [Fact]
    public async Task UseGraphRag_RegistersTheReembedderAsAReindexParticipant()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
        services.AddRagNet(rag => rag.UseGraphRag());
        await using var provider = services.BuildServiceProvider();

        Assert.Same(
            provider.GetRequiredService<GraphChunkReembedder>(),
            Assert.Single(provider.GetServices<IReindexParticipant>()));
    }

    private static EmbeddedChunk ReportChunk(string setId, int index, string model) => new()
    {
        Chunk = new TextChunk
        {
            Text = $"report {index}",
            DocumentId = new DocumentId(setId),
            ChunkIndex = index,
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
            {
                ["graph_type"] = "community_report",
                ["graph_embedding_model"] = model,
                ["graph_embedding_dimension"] = "3",
            },
        },
        Embedding = new float[] { 1f, 0f, 0f },
    };
}
