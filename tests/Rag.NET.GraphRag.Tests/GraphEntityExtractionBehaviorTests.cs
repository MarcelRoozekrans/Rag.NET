using Microsoft.Extensions.AI;
using NSubstitute;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

public class GraphEntityExtractionBehaviorTests : IAsyncDisposable
{
    private const string ValidJson = """
        {"entities":[{"name":"Microsoft","type":"Organization","description":"Tech company"}],"relationships":[{"source":"Microsoft","target":"GraphRAG","description":"developed","weight":1.0}]}
        """;

    private const string GleanedJson = """
        {"entities":[{"name":"OpenAI","type":"Organization","description":"AI research lab"}],"relationships":[]}
        """;

    private readonly IChatClient _chatClient = Substitute.For<IChatClient>();
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
    private readonly SqliteGraphStore _graphStore = new(":memory:");

    public ValueTask DisposeAsync() => _graphStore.DisposeAsync();

    [Fact]
    public async Task HandleAsync_WhenDisabled_SkipsExtraction()
    {
        var options = new GraphRagOptions { Enabled = false };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();
        var nextCalled = false;

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => { nextCalled = true; return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }); });

        Assert.True(nextCalled);
        await _chatClient.DidNotReceive().GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());

        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Empty(snapshot.Entities);
        Assert.Empty(snapshot.Relationships);
    }

    [Fact]
    public async Task HandleAsync_ExtractsEntitiesAndStoresInGraphStore()
    {
        var options = new GraphRagOptions { GleaningPasses = 0 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Single(snapshot.Entities);
        Assert.Equal("Microsoft", snapshot.Entities[0].Name);
        Assert.Equal("Organization", snapshot.Entities[0].Type);
        Assert.Equal("Tech company", snapshot.Entities[0].Description);
        Assert.Equal("test-doc", snapshot.Entities[0].SourceDocumentId);
    }

    [Fact]
    public async Task HandleAsync_ExtractsRelationshipsAndStoresInGraphStore()
    {
        var options = new GraphRagOptions { GleaningPasses = 0 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Single(snapshot.Relationships);
        Assert.Equal("Microsoft", snapshot.Relationships[0].SourceEntity);
        Assert.Equal("GraphRAG", snapshot.Relationships[0].TargetEntity);
        Assert.Equal("developed", snapshot.Relationships[0].Description);
        Assert.Equal("test-doc", snapshot.Relationships[0].SourceDocumentId);
    }

    [Fact]
    public async Task HandleAsync_PerformsGleaningPass()
    {
        var options = new GraphRagOptions { GleaningPasses = 1 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        // First call: initial extraction. Second call: gleaning pass.
        _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse([new ChatMessage(ChatRole.Assistant, ValidJson)]),
                new ChatResponse([new ChatMessage(ChatRole.Assistant, GleanedJson)]));
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        // Verify LLM was called twice (once for extraction, once for gleaning)
        await _chatClient.Received(2).GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());

        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, snapshot.Entities.Count); // Microsoft + OpenAI
    }

    [Fact]
    public async Task HandleAsync_GleaningPassZero_NoFollowUp()
    {
        var options = new GraphRagOptions { GleaningPasses = 0 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        // Only one call per chunk — no gleaning
        await _chatClient.Received(1).GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_UsesCustomExtractionClient()
    {
        var customClient = Substitute.For<IChatClient>();
        var options = new GraphRagOptions { GleaningPasses = 0, ExtractionChatClient = customClient };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        customClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, ValidJson)]));
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        await customClient.Received().GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
        await _chatClient.DidNotReceive().GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_AppendsEntityChunksToContext()
    {
        var options = new GraphRagOptions { GleaningPasses = 0 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var entityChunks = ctx.EmbeddedChunks.Where(ec => ec.Chunk.Metadata.TryGetValue("graph_type", out var t) && t == "entity").ToList();
        Assert.Single(entityChunks);
        Assert.Equal<MetadataValue>("Microsoft", entityChunks[0].Chunk.Metadata["graph_entity_name"]);
        Assert.Equal<MetadataValue>("Organization", entityChunks[0].Chunk.Metadata["graph_entity_type"]);

        var relChunks = ctx.EmbeddedChunks.Where(ec => ec.Chunk.Metadata.TryGetValue("graph_type", out var t) && t == "relationship").ToList();
        Assert.Single(relChunks);
        Assert.Equal<MetadataValue>("Microsoft", relChunks[0].Chunk.Metadata["graph_source_entity"]);
        Assert.Equal<MetadataValue>("GraphRAG", relChunks[0].Chunk.Metadata["graph_target_entity"]);
    }

    [Fact]
    public async Task HandleAsync_MalformedJsonFromLLM_ContinuesGracefully()
    {
        // Setup LLM to return non-JSON text
        var options = new GraphRagOptions { GleaningPasses = 0 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = CreateContext();

        SetupChatClient("This is not valid JSON at all!");
        SetupEmbedder(4);

        var nextCalled = false;
        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => { nextCalled = true; return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }); });

        // The behavior should log a warning and continue without crashing
        Assert.True(nextCalled);
        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Empty(snapshot.Entities);
    }

    [Fact]
    public async Task HandleAsync_EmptyChunks_SkipsWithoutError()
    {
        // Setup context with zero chunks
        var options = new GraphRagOptions { GleaningPasses = 0 };
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, options);
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("empty-doc"), FileName = "empty.txt" },
        };
        // No chunks added to ctx

        var nextCalled = false;
        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => { nextCalled = true; return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }); });

        // Verify: next() is called, no LLM calls made
        Assert.True(nextCalled);
        await _chatClient.DidNotReceive().GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    // ── Failure classification (#930) ────────────────────────────────────────

    /// <summary>
    /// Extracts one entity ("Tech company") and one relationship ("developed"), with an embedder
    /// that throws <paramref name="thrown"/> for the batch containing <paramref name="failingText"/>
    /// and embeds everything else.
    /// </summary>
    private async Task RunWithEmbedderFailingOnAsync(string failingText, Exception thrown, CancellationToken? ct = null)
    {
        SetupChatClient(ValidJson);
        _embedder
            .GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var texts = callInfo.Arg<IEnumerable<string>>()!.ToList();
                if (texts.Contains(failingText))
                    throw thrown;
                return Task.FromResult<GeneratedEmbeddings<Embedding<float>>>(
                    new(texts.Select(_ => new Embedding<float>(new[] { 1f, 0f })).ToList()));
            });
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });

        await sut.HandleAsync(CreateContext(), ct ?? TestContext.Current.CancellationToken,
            (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));
    }

    /// <summary>
    /// Extracts one entity and one relationship, with an embedder that answers the batch containing
    /// <paramref name="shortText"/> with no vectors at all.
    /// </summary>
    private async Task RunWithEmbedderShortOnAsync(string shortText)
    {
        SetupChatClient(ValidJson);
        _embedder
            .GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var texts = callInfo.Arg<IEnumerable<string>>()!.ToList();
                return Task.FromResult<GeneratedEmbeddings<Embedding<float>>>(texts.Contains(shortText)
                    ? new()
                    : new(texts.Select(_ => new Embedding<float>(new[] { 1f, 0f })).ToList()));
            });
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });

        await sut.HandleAsync(CreateContext(), TestContext.Current.CancellationToken,
            (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));
    }

    /// <summary>
    /// The extraction chat call degrades locally, but the embedding calls after it propagated, and a
    /// failing embedder was reported as <c>StorageFailed</c>.
    /// </summary>
    [Theory]
    [InlineData("Tech company", "entities")]
    [InlineData("developed", "relationships")]
    public async Task EmbeddingFailure_SurfacesAsModelCallException(string failingText, string stage)
    {
        var provider = new HttpRequestException("HTTP 429 (Too Many Requests)");

        var ex = await Assert.ThrowsAsync<ModelCallException>(
            () => RunWithEmbedderFailingOnAsync(failingText, provider));

        Assert.Same(provider, ex.InnerException);
        Assert.Contains(stage, ex.Message, StringComparison.Ordinal);
        Assert.Contains("test-doc", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Tech company")]
    [InlineData("developed")]
    public async Task EmbeddingRefusal_PassesThroughUnwrapped(string failingText)
    {
        var refusal = new BudgetExceededException(CostWindow.Day, 1m, 1m);

        var ex = await Assert.ThrowsAsync<BudgetExceededException>(
            () => RunWithEmbedderFailingOnAsync(failingText, refusal));

        Assert.Same(refusal, ex);
    }

    [Theory]
    [InlineData("Tech company")]
    [InlineData("developed")]
    public async Task EmbeddingTimeout_SurfacesAsModelCallException(string failingText)
    {
        var timeout = new TaskCanceledException("HttpClient.Timeout");

        var ex = await Assert.ThrowsAsync<ModelCallException>(
            () => RunWithEmbedderFailingOnAsync(failingText, timeout));

        Assert.Same(timeout, ex.InnerException);
    }

    [Theory]
    [InlineData("Tech company")]
    [InlineData("developed")]
    public async Task EmbeddingCallerCancellation_PassesThrough(string failingText)
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunWithEmbedderFailingOnAsync(failingText, new OperationCanceledException(cts.Token), cts.Token));
    }

    [Theory]
    [InlineData("Tech company")]
    [InlineData("developed")]
    public async Task EmbeddingExistingModelCallException_IsNotWrappedTwice(string failingText)
    {
        var inner = new ModelCallException("inner", new IOException("provider"));

        var ex = await Assert.ThrowsAsync<ModelCallException>(
            () => RunWithEmbedderFailingOnAsync(failingText, inner));

        Assert.Same(inner, ex);
    }

    /// <summary>A short result is a model failure, not an index error from reading past it.</summary>
    [Theory]
    [InlineData("Tech company")]
    [InlineData("developed")]
    public async Task EmbeddingWrongVectorCount_SurfacesAsModelCallException(string shortText)
    {
        var ex = await Assert.ThrowsAsync<ModelCallException>(() => RunWithEmbedderShortOnAsync(shortText));

        var count = Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Contains("0 embeddings for 1 input", count.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The extraction chat call degrades only on an unparseable reply, so a deliberate refusal
    /// already fails the document. Pinned so a broader catch added later cannot swallow it (#938).
    /// </summary>
    [Fact]
    public async Task HandleAsync_ChatCallRefusal_PropagatesUnwrapped()
    {
        var refusal = new BudgetExceededException(CostWindow.Day, 1m, 1m);
        _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<ChatResponse>>(_ => throw refusal);
        SetupEmbedder(4);
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });

        var ex = await Assert.ThrowsAsync<BudgetExceededException>(() => sut.HandleAsync(
            CreateContext(), TestContext.Current.CancellationToken,
            (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 })).AsTask());

        Assert.Same(refusal, ex);
    }

    /// <remarks>
    /// #1111: descriptions are model output written from document text, so an injection in the
    /// document can survive into them. They go through the registered sanitisers before the graph
    /// store and the embedder see them, with the source chunk's metadata as context.
    /// </remarks>
    [Fact]
    public async Task HandleAsync_SanitisesDescriptionsBeforeStoringAndEmbeddingThem()
    {
        var sanitiser = new RedactingSanitiser("company");
        var relationshipSanitiser = new RedactingSanitiser("developed");
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 },
            [sanitiser, relationshipSanitiser],
            null);
        var ctx = CreateContext();
        ctx.Chunks[0] = ctx.Chunks[0] with
        {
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["trust_level"] = "external" },
        };

        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Tech [REDACTED]", Assert.Single(snapshot.Entities).Description);
        Assert.Equal("[REDACTED]", Assert.Single(snapshot.Relationships).Description);

        Assert.DoesNotContain(ctx.EmbeddedChunks, c => c.Chunk.Text.Contains("company", StringComparison.Ordinal));
        Assert.DoesNotContain(ctx.EmbeddedChunks, c => c.Chunk.Text.Contains("developed", StringComparison.Ordinal));

        Assert.All(sanitiser.Seen, seen => Assert.Equal("external", seen.Metadata["trust_level"].ToString()));
        Assert.Contains(sanitiser.Seen, seen => string.Equals(seen.Text, "Tech company", StringComparison.Ordinal));
    }

    /// <remarks>
    /// A positional <see langword="null"/> logger bound to this overload before the sanitiser
    /// overload existed, and must still: the call compiling is the assertion.
    /// </remarks>
    [Fact]
    public void APositionalNullLoggerStillBindsToTheOverloadWithoutSanitisers()
    {
        var sut = new GraphEntityExtractionBehavior(_chatClient, _embedder, _graphStore, new GraphRagOptions(), null);

        Assert.Empty(sut.Sanitisers);
    }

    /// <remarks>
    /// <see cref="GraphRagOptions.RelationshipTypes"/> promises that only listed descriptions are
    /// stored, so a description a sanitiser rewrote out of the list is dropped rather than stored.
    /// </remarks>
    [Fact]
    public async Task HandleAsync_DropsARelationshipASanitiserRewroteOutOfTheAllowedTypes()
    {
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore,
            new GraphRagOptions { GleaningPasses = 0, RelationshipTypes = ["developed"] },
            [new RedactingSanitiser("developed")],
            null);
        var ctx = CreateContext();

        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var snapshot = await _graphStore.GetFullGraphAsync(TestContext.Current.CancellationToken);
        Assert.Empty(snapshot.Relationships);
        Assert.DoesNotContain(ctx.EmbeddedChunks, c => c.Chunk.Text.Contains("[REDACTED]", StringComparison.Ordinal));
    }

    private static ValueTask<IngestionResult> Next(IngestionContext c, CancellationToken ct) =>
        ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });

    /// <remarks>
    /// Before #1112 a re-ingest appended: the description doubled and every edge was stored twice.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReIngestingADocumentLeavesItsGraphAsOneIngestWrote(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });
        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(CreateContext(overwrite), ct, Next);
        await sut.HandleAsync(CreateContext(overwrite), ct, Next);

        var snapshot = await _graphStore.GetFullGraphAsync(ct);
        Assert.Equal("Tech company", Assert.Single(snapshot.Entities).Description);
        Assert.Single(snapshot.Relationships);
    }

    /// <remarks>
    /// The case from the #1123 review: a new version of the document reuses chunk key
    /// <c>test-doc_0</c>, so text from the old version would be judged by the new chunk's metadata.
    /// It must be gone before anything reads the graph again.
    /// </remarks>
    [Fact]
    public async Task ANewVersionReusingAChunkKeyLeavesNoTextFromTheOldVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });
        SetupEmbedder(4);

        SetupChatClient(ValidJson);
        await sut.HandleAsync(CreateContext(), ct, Next);

        SetupChatClient("""
            {"entities":[{"name":"Contoso","type":"Organization","description":"Retailer"}],"relationships":[]}
            """);
        await sut.HandleAsync(CreateContext(), ct, Next);

        var snapshot = await _graphStore.GetFullGraphAsync(ct);
        var entity = Assert.Single(snapshot.Entities);
        Assert.Equal("Contoso", entity.Name);
        Assert.Equal(["test-doc_0"], entity.SourceChunkIds);
        Assert.Empty(snapshot.Relationships);
    }

    [Fact]
    public async Task ReIngestingKeepsWhatOtherDocumentsWrote()
    {
        var ct = TestContext.Current.CancellationToken;
        await _graphStore.AddEntitiesAsync(
            [new GraphEntity("Microsoft", "Organization", "From another document")
            {
                SourceDocumentId = "other-doc",
                SourceChunkIds = ["other-doc_0"],
            }], ct);
        var sut = new GraphEntityExtractionBehavior(
            _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 });
        SetupChatClient(ValidJson);
        SetupEmbedder(4);

        await sut.HandleAsync(CreateContext(), ct, Next);
        await sut.HandleAsync(CreateContext(), ct, Next);

        var microsoft = Assert.Single(await _graphStore.GetEntitiesAsync(["Microsoft"], ct));
        Assert.Equal("From another document\nTech company", microsoft.Description);
        Assert.Equal(["other-doc_0", "test-doc_0"], microsoft.SourceChunkIds);
    }

    /// <remarks>
    /// Disabled extraction still removes the document's earlier graph, so a re-ingest never leaves
    /// an older version's graph data behind.
    /// </remarks>
    [Fact]
    public async Task ReIngestingWithExtractionDisabledStillRemovesTheOldGraph()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupChatClient(ValidJson);
        SetupEmbedder(4);
        await new GraphEntityExtractionBehavior(
                _chatClient, _embedder, _graphStore, new GraphRagOptions { GleaningPasses = 0 })
            .HandleAsync(CreateContext(), ct, Next);

        await new GraphEntityExtractionBehavior(
                _chatClient, _embedder, _graphStore, new GraphRagOptions { Enabled = false })
            .HandleAsync(CreateContext(), ct, Next);

        var snapshot = await _graphStore.GetFullGraphAsync(ct);
        Assert.Empty(snapshot.Entities);
        Assert.Empty(snapshot.Relationships);
    }

    private static IngestionContext CreateContext(bool overwrite)
    {
        var ctx = CreateContext();
        return new IngestionContext
        {
            Stream = ctx.Stream,
            Metadata = ctx.Metadata,
            Options = new Rag.NET.Models.Options.IngestionOptions { Overwrite = overwrite },
            Chunks = { ctx.Chunks[0] },
        };
    }

    private static IngestionContext CreateContext()
    {
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("test-doc"), FileName = "test.txt" },
        };

        ctx.Chunks.Add(new TextChunk
        {
            Text = "Microsoft developed GraphRAG for knowledge graph construction.",
            DocumentId = new DocumentId("test-doc"),
            ChunkIndex = 0,
        });

        return ctx;
    }

    private void SetupChatClient(string response)
    {
        _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, response)]));
    }

    private void SetupEmbedder(int dims)
    {
        _embedder.GenerateAsync(
                Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var texts = callInfo.Arg<IEnumerable<string>>()!.ToList();
                var rng = new Random(123);
                return Task.FromResult<GeneratedEmbeddings<Embedding<float>>>(
                    new(texts.Select(_ => new Embedding<float>(
                        Enumerable.Range(0, dims).Select(_ => (float)rng.NextDouble()).ToArray())).ToList()));
            });
    }
}
