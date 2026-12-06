using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.PostRetrieval;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Xunit;
using ZeroAlloc.Results;

namespace Rag.NET.Tests.Embeddings;

/// <summary>
/// Every core call site names its purpose (#888): with no hook, it passes no options and makes the
/// calls it always made; with a hook, it passes the instance the hook returns for the purpose the
/// design record's table names.
/// </summary>
public class CoreSiteEmbeddingPurposeTests
{
    private static readonly Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> NoResults =
        (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>([]);

    private static RetrievalContext Ctx(RetrievalOptions options) =>
        new() { Query = "the query", Options = options, Logger = NullLogger.Instance };

    private static SearchResult Result(string text, int index) => new()
    {
        Chunk = new TextChunk { Text = text, DocumentId = new DocumentId("doc"), ChunkIndex = index },
        Score = 0.9,
    };

    // ── Query sites ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VectorStoreBehavior_EmbedsTheQueryAsQuery(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new VectorStoreBehavior
        {
            VectorStore = Substitute.For<IVectorStore>(),
            Embedder = embedder,
            EmbeddingPurposeOptions = hooked ? PurposeHooks.Options() : null,
        };

        await sut.HandleAsync(Ctx(new RetrievalOptions()), TestContext.Current.CancellationToken, NoResults);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["the query"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Query : null, call.Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VectorStoreBehavior_EmbedsAHydeTextOverrideAsDocument(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new VectorStoreBehavior
        {
            VectorStore = Substitute.For<IVectorStore>(),
            Embedder = embedder,
            EmbeddingPurposeOptions = hooked ? PurposeHooks.Options() : null,
        };

        await sut.HandleAsync(
            Ctx(new RetrievalOptions { EmbeddingTextOverride = "a hypothetical answer" }),
            TestContext.Current.CancellationToken, NoResults);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["a hypothetical answer"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Document : null, call.Options);
    }

    [Fact]
    public async Task EnsembleBehavior_EmbedsTheQueryAsQuery()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new EnsembleBehavior
        {
            VectorStore = Substitute.For<IVectorStore>(),
            Embedder = embedder,
            Bm25Index = Substitute.For<IBm25Index>(),
            EmbeddingPurposeOptions = PurposeHooks.Options(),
        };

        await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseHybridSearch = true }),
            TestContext.Current.CancellationToken, NoResults);

        Assert.Same(PurposeHooks.Query, Assert.Single(embedder.Calls).Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TagRetriever_EmbedsTheQueryAsQuery(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var inner = Substitute.For<IRetriever>();
        inner.RetrieveAsync(Arg.Any<string>(), Arg.Any<RetrievalOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<SearchResult>, RagError>.Success([]));
        var sut = new TagRetriever(
            inner, Substitute.For<ITagIndex>(), embedder,
            hooked ? PurposeHooks.Options() : null,
            new TagRetrievalOptions(), logger: null);

        _ = await sut.RetrieveAsync(
            "the query", new RetrievalOptions { UseTagRetrieval = true }, TestContext.Current.CancellationToken);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["the query"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Query : null, call.Options);
    }

    [Fact]
    public async Task TagRetriever_TheExistingConstructor_PassesNoOptions()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var inner = Substitute.For<IRetriever>();
        inner.RetrieveAsync(Arg.Any<string>(), Arg.Any<RetrievalOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<SearchResult>, RagError>.Success([]));
        var sut = new TagRetriever(inner, Substitute.For<ITagIndex>(), embedder, new TagRetrievalOptions());

        _ = await sut.RetrieveAsync(
            "the query", new RetrievalOptions { UseTagRetrieval = true }, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(embedder.Calls).Options);
    }

    // ── HyDE ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HydeBehavior_EmbedsTheAveragedHypothesesAsDocument(bool hooked)
    {
        var generator = Substitute.For<IHypotheticalDocumentGenerator>();
        generator.GenerateManyAsync(Arg.Any<string>(), 3, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<string>>(["h1", "h2", "h3"]));
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new HydeBehavior
        {
            HydeGenerator = generator,
            Embedder = embedder,
            HydeOptions = new HydeOptions { HypothesisCount = 3 },
            EmbeddingPurposeOptions = hooked ? PurposeHooks.Options() : null,
        };

        await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseHyde = true }), TestContext.Current.CancellationToken, NoResults);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["h1", "h2", "h3"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Document : null, call.Options);
    }

    // ── MMR ──────────────────────────────────────────────────────────────────

    private static readonly SearchResult[] MmrCandidates =
        [Result("alpha", 0), Result("beta", 1), Result("gamma", 2), Result("delta", 3)];

    [Fact]
    public async Task MmrSelector_WithoutAHook_EmbedsOneBatchWithTheQueryFirst()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();

        await MmrSelector.SelectAsync(
            "the query", MmrCandidates, embedder, embeddingPurpose: null, topK: 2, lambda: 0.5f,
            TestContext.Current.CancellationToken);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["the query", "alpha", "beta", "gamma", "delta"], call.Inputs);
        Assert.Null(call.Options);
    }

    [Fact]
    public async Task MmrSelector_WithAHook_EmbedsTheQueryAsQueryAndTheCandidatesAsDocument()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();

        await MmrSelector.SelectAsync(
            "the query", MmrCandidates, embedder, PurposeHooks.Options(), topK: 2, lambda: 0.5f,
            TestContext.Current.CancellationToken);

        Assert.Collection(
            embedder.Calls,
            query =>
            {
                Assert.Equal(["the query"], query.Inputs);
                Assert.Same(PurposeHooks.Query, query.Options);
            },
            documents =>
            {
                Assert.Equal(["alpha", "beta", "gamma", "delta"], documents.Inputs);
                Assert.Same(PurposeHooks.Document, documents.Options);
            });
    }

    [Fact]
    public async Task MmrSelector_WithAHook_SelectsWhatItSelectsWithout()
    {
        var ct = TestContext.Current.CancellationToken;

        var without = await MmrSelector.SelectAsync(
            "the query", MmrCandidates, new PurposeRecordingEmbeddingGenerator(), topK: 2, lambda: 0.3f,
            cancellationToken: ct);
        var with = await MmrSelector.SelectAsync(
            "the query", MmrCandidates, new PurposeRecordingEmbeddingGenerator(), PurposeHooks.Options(),
            topK: 2, lambda: 0.3f, ct);

        Assert.Equal(without.Select(r => r.Chunk.Text).ToArray(), with.Select(r => r.Chunk.Text).ToArray());
    }

    [Fact]
    public async Task MmrBehavior_PassesItsHookToTheSelector()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new MmrBehavior { Embedder = embedder, EmbeddingPurposeOptions = PurposeHooks.Options() };

        await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseMmr = true, TopK = 2 }), TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(MmrCandidates));

        Assert.Equal([PurposeHooks.Query, PurposeHooks.Document], embedder.Calls.Select(c => c.Options));
    }

    // ── Redundancy filter ────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedundancyFilter_EmbedsTheResultsAsDocument(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();

        await RedundancyFilter.FilterAsync(
            MmrCandidates, embedder, hooked ? PurposeHooks.Options() : null, threshold: 0.95f,
            TestContext.Current.CancellationToken);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["alpha", "beta", "gamma", "delta"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Document : null, call.Options);
    }

    [Fact]
    public async Task RedundancyFilterBehavior_PassesItsHookToTheFilter()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new RedundancyFilterBehavior { Embedder = embedder, EmbeddingPurposeOptions = PurposeHooks.Options() };

        await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseRedundancyFilter = true }), TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(MmrCandidates));

        Assert.Same(PurposeHooks.Document, Assert.Single(embedder.Calls).Options);
    }

    // ── Ingestion ────────────────────────────────────────────────────────────

    private static IngestionContext IngestionCtx(int chunkCount, IngestionOptions? options = null, DocumentMetadata? metadata = null)
    {
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = metadata ?? new DocumentMetadata
            {
                DocumentId = new DocumentId("doc-1"),
                FileName = "a.txt",
                ContentType = "text/plain",
            },
            Options = options,
        };
        for (var i = 0; i < chunkCount; i++)
            ctx.Chunks.Add(new TextChunk { Text = $"c{i}", DocumentId = new DocumentId("doc-1"), ChunkIndex = i });
        return ctx;
    }

    private static readonly Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> IngestionDone =
        (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-1"), ChunksStored = 0 });

    [Theory]
    [InlineData(false, 3, 10)] // the single-batch path
    [InlineData(false, 5, 2)]  // the concurrent batching path
    [InlineData(true, 3, 10)]
    [InlineData(true, 5, 2)]
    public async Task EmbeddingBehavior_EmbedsChunksAsDocument_OnBothBatchingPaths(bool hooked, int chunks, int batchSize)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new EmbeddingBehavior
        {
            Embedder = embedder,
            EmbeddingPurposeOptions = hooked ? PurposeHooks.Options() : null,
        };

        await sut.HandleAsync(
            IngestionCtx(chunks, new IngestionOptions { EmbedBatchSize = batchSize }),
            TestContext.Current.CancellationToken, IngestionDone);

        Assert.Equal((chunks + batchSize - 1) / batchSize, embedder.Calls.Count);
        Assert.Equal(chunks, embedder.Calls.Sum(c => c.Inputs.Count));
        Assert.All(embedder.Calls, c => Assert.Same(hooked ? PurposeHooks.Document : null, c.Options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TagIngestionBehavior_EmbedsTagValuesAsDocument(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new TagIngestionBehavior
        {
            TagIndex = Substitute.For<ITagIndex>(),
            Embedder = embedder,
            EmbeddingPurposeOptions = hooked ? PurposeHooks.Options() : null,
        };
        var metadata = new DocumentMetadata
        {
            DocumentId = new DocumentId("doc-1"),
            FileName = "a.txt",
            ContentType = "text/plain",
            Tags = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["dept"] = "finance" },
        };

        await sut.HandleAsync(IngestionCtx(0, metadata: metadata), TestContext.Current.CancellationToken, IngestionDone);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["finance"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Document : null, call.Options);
    }

    // ── Reindex ──────────────────────────────────────────────────────────────

    private sealed class OneStaleDocument : IEmbeddingVersionStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetAsync(string documentId, string modelId, int dimension, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<EmbeddingVersionStamp>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EmbeddingVersionStamp>>(
            [
                new EmbeddingVersionStamp
                {
                    DocumentId = "doc-1", ModelId = "an-older-model", Dimension = 3, EmbeddedAt = DateTimeOffset.UtcNow,
                },
            ]);

        public Task RemoveAsync(string documentId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static IRagDataManager DataManagerWith(params string[] texts)
    {
        var dataManager = Substitute.For<IRagDataManager>();
        IReadOnlyList<TextChunk> chunks =
            [.. texts.Select((t, i) => new TextChunk { Text = t, DocumentId = new DocumentId("doc-1"), ChunkIndex = i })];
        dataManager.GetChunksAsync("doc-1", Arg.Any<CancellationToken>()).Returns(chunks);
        return dataManager;
    }

    private sealed class NamedEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public PurposeRecordingEmbeddingGenerator Inner { get; } = new();

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Inner.GenerateAsync(values, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata)
                ? new EmbeddingGeneratorMetadata("provider", defaultModelId: "model")
                : null;

        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReindexStale_ReEmbedsChunksAsDocument(bool hooked)
    {
        var embedder = new NamedEmbedder();

        var result = await Substitute.For<IRagPipeline>().ReindexStaleAsync(
            new OneStaleDocument(), embedder, Substitute.For<IVectorStore>(),
            hooked ? PurposeHooks.Options() : null,
            DataManagerWith("a", "b"), options: null, ingestionOptions: null, sparseGenerator: null, logger: null,
            TestContext.Current.CancellationToken);

        Assert.Equal(["doc-1"], result.Reindexed);
        var call = Assert.Single(embedder.Inner.Calls);
        Assert.Equal(["a", "b"], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Document : null, call.Options);
    }

    [Fact]
    public async Task ReindexStale_TheServiceProviderOverload_UsesTheRegisteredHook()
    {
        var embedder = new NamedEmbedder();
        var sp = new ServiceCollection()
            .AddSingleton<IEmbeddingVersionStore>(new OneStaleDocument())
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder)
            .AddSingleton(Substitute.For<IVectorStore>())
            .AddSingleton(DataManagerWith("a"))
            .AddSingleton(PurposeHooks.Options())
            .BuildServiceProvider();

        await Substitute.For<IRagPipeline>().ReindexStaleAsync(sp, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(PurposeHooks.Document, Assert.Single(embedder.Inner.Calls).Options);
    }
}
