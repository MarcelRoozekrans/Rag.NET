using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Graph;
using Rag.NET.GraphRag.LocalSearch;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// The GraphRAG embedding sites name their purpose (#888): entity descriptions and community
/// reports embed as documents, searches embed the query as a query and a HyDE override as a
/// document. Without a hook, every call passes no options.
/// </summary>
public sealed class EmbeddingPurposeTests : IAsyncDisposable
{
    private const string ExtractionJson = """
        {"entities":[{"name":"Microsoft","type":"Organization","description":"Tech company"}],"relationships":[]}
        """;

    private readonly IChatClient _chatClient = Substitute.For<IChatClient>();
    private readonly SqliteGraphStore _graphStore = new(":memory:");
    private readonly PurposeRecordingEmbeddingGenerator _embedder = new();

    public EmbeddingPurposeTests() =>
        _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, ExtractionJson)]));

    public ValueTask DisposeAsync() => _graphStore.DisposeAsync();

    private static EmbeddingPurposeOptions? Hook(bool hooked) => hooked ? PurposeHooks.Options() : null;

    private static EmbeddingGenerationOptions? Expected(bool hooked, EmbeddingPurpose purpose) =>
        !hooked ? null : purpose == EmbeddingPurpose.Query ? PurposeHooks.Query : PurposeHooks.Document;

    private static IngestionContext IngestionCtx()
    {
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("test-doc"), FileName = "test.txt" },
        };
        ctx.Chunks.Add(new TextChunk { Text = "Microsoft builds software.", DocumentId = new DocumentId("test-doc"), ChunkIndex = 0 });
        return ctx;
    }

    private static ValueTask<IngestionResult> Done(IngestionContext c, CancellationToken _) =>
        ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });

    private static RetrievalContext RetrievalCtx(RetrievalOptions? options = null) => new()
    {
        Query = "the query",
        Options = options ?? new RetrievalOptions(),
        Logger = NullLogger.Instance,
    };

    /// <summary>
    /// The options HyDE hands on. <see cref="RetrievalOptions"/> keeps the override internal to the
    /// packages that read it, so the test sets it the way only reflection can from here.
    /// </summary>
    private static RetrievalOptions WithTextOverride(string text)
    {
        var options = new RetrievalOptions();
        typeof(RetrievalOptions)
            .GetProperty("EmbeddingTextOverride", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(options, text);
        return options;
    }

    // ── Entity extraction ────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntityExtraction_EmbedsDescriptionsAsDocument(bool hooked)
    {
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, Hook(hooked), _graphStore, new GraphRagOptions { GleaningPasses = 0 },
            [], logger: null);

        await sut.HandleAsync(IngestionCtx(), TestContext.Current.CancellationToken, Done);

        Assert.NotEmpty(_embedder.Calls);
        Assert.All(_embedder.Calls, c => Assert.Same(Expected(hooked, EmbeddingPurpose.Document), c.Options));
    }

    [Fact]
    public async Task EntityExtraction_TheExistingConstructor_PassesNoOptions()
    {
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });

        await sut.HandleAsync(IngestionCtx(), TestContext.Current.CancellationToken, Done);

        Assert.NotEmpty(_embedder.Calls);
        Assert.All(_embedder.Calls, c => Assert.Null(c.Options));
    }

    // ── Community detection ──────────────────────────────────────────────────

    private async Task PopulateGraphStoreAsync()
    {
        string[] a = ["A1", "A2", "A3", "A4"];
        string[] b = ["B1", "B2", "B3", "B4"];
        await _graphStore.AddEntitiesAsync([.. a.Concat(b).Select(n => new GraphEntity(n, "Org", $"Company {n}"))]);
        var rels = new List<GraphRelationship>();
        for (var i = 0; i < 4; i++)
            for (var j = i + 1; j < 4; j++)
            {
                rels.Add(new GraphRelationship(a[i], a[j], "works with"));
                rels.Add(new GraphRelationship(b[i], b[j], "works with"));
            }

        await _graphStore.AddRelationshipsAsync(rels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommunityDetection_EmbedsReportsAsDocument(bool hooked)
    {
        await PopulateGraphStoreAsync();
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, Hook(hooked), _graphStore, new GraphRagOptions { Enabled = true },
            [], new GraphChunkStore(new InMemoryVectorStore()));

        await sut.HandleAsync(IngestionCtx(), TestContext.Current.CancellationToken, Done);

        var call = Assert.Single(_embedder.Calls);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Document), call.Options);
    }

    [Fact]
    public async Task CommunityDetection_TheExistingConstructor_PassesNoOptions()
    {
        await PopulateGraphStoreAsync();
        var sut = new CommunityDetectionBehavior(_chatClient, _embedder, _graphStore, new GraphRagOptions { Enabled = true });

        await sut.HandleAsync(IngestionCtx(), TestContext.Current.CancellationToken, Done);

        Assert.Null(Assert.Single(_embedder.Calls).Options);
    }

    // ── Global search ────────────────────────────────────────────────────────

    private GraphGlobalSearchBehavior GlobalSearch(bool hooked) =>
        new(
            _chatClient, new GraphRagGlobalSearchOptions(), new GraphChunkStore(new InMemoryVectorStore()),
            _embedder, Hook(hooked), _graphStore, new InMemoryVectorStore(), [], logger: null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobalSearch_EmbedsTheQueryAsQuery(bool hooked)
    {
        await GlobalSearch(hooked).HandleAsync(
            RetrievalCtx(), TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>([]));

        var call = Assert.Single(_embedder.Calls);
        Assert.Equal(["the query"], call.Inputs);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Query), call.Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobalSearch_EmbedsAHydeTextOverrideAsDocument(bool hooked)
    {
        await GlobalSearch(hooked).HandleAsync(
            RetrievalCtx(WithTextOverride("a hypothetical answer")),
            TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>([]));

        var call = Assert.Single(_embedder.Calls);
        Assert.Equal(["a hypothetical answer"], call.Inputs);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Document), call.Options);
    }

    // ── Local search ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalSearch_EmbedsTheQueryAsQuery(bool hooked)
    {
        var sut = new GraphRagSearch(
            _graphStore, new GraphChunkStore(new InMemoryVectorStore()), new InMemoryVectorStore(),
            _embedder, Hook(hooked), _chatClient, new LocalSearchContextOptions(), [], logger: null);

        await sut.BuildLocalContextAsync("the query", TestContext.Current.CancellationToken);

        var call = Assert.Single(_embedder.Calls);
        Assert.Equal(["the query"], call.Inputs);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Query), call.Options);
    }

    // ── DI ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UseEmbeddingPurpose_ReachesTheBuilderConstructedSearches()
    {
        var sp = new ServiceCollection()
            .AddSingleton<IChatClient>(_chatClient)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embedder)
            .AddSingleton<IVectorStore>(new InMemoryVectorStore())
            .AddRagNet(rag => rag.UseGraphRag().UseEmbeddingPurpose("test", PurposeHooks.Options().Hook))
            .BuildServiceProvider();
        var ct = TestContext.Current.CancellationToken;

        await sp.GetRequiredService<IGraphRagSearch>().BuildLocalContextAsync("local", ct);
        await sp.GetRequiredService<GraphGlobalSearchBehavior>().HandleAsync(
            RetrievalCtx(), ct, (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>([]));

        Assert.Equal(2, _embedder.Calls.Count);
        Assert.All(_embedder.Calls, c => Assert.Same(PurposeHooks.Query, c.Options));
        Assert.NotNull(sp.GetRequiredService<GraphEntityExtractionBehavior>());
        Assert.NotNull(sp.GetRequiredService<CommunityDetectionBehavior>());
    }
}
