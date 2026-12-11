using Microsoft.Extensions.AI;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Raptor.Store;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// <see cref="RaptorOptions.OnModelFailure"/>, summary numbering and summary sanitising (#1103).
/// </summary>
public class RaptorModelFailureTests
{
    private readonly RaptorTestContext _helpers = new();

    private static RaptorOptions PerDocument(ModelFailureHandling onModelFailure = ModelFailureHandling.Throw) => new()
    {
        TreeScope = RaptorTreeScope.PerDocument,
        MinChunksForRaptor = 2,
        ReducedDimensionality = 2,
        MaxTreeDepth = 1,
        OnModelFailure = onModelFailure,
    };

    private static ValueTask<IngestionResult> Terminal(IngestionContext c, CancellationToken _) =>
        ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = c.EmbeddedChunks.Count });

    private RaptorIngestionBehavior Create(
        RaptorOptions options, IRaptorLeafStore? leafStore = null, IEnumerable<IChunkSanitiser>? sanitisers = null) =>
        new(_helpers.ChatClient, _helpers.Embedder, embeddingPurpose: null, options, leafStore, sanitisers ?? [], logger: null);

    private void ChatFails(Exception ex) =>
        _helpers.ChatClient
            .GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(ex);

    [Fact]
    public void OnModelFailure_DefaultsToThrow()
    {
        Assert.Equal(ModelFailureHandling.Throw, new RaptorOptions().OnModelFailure);
    }

    [Fact]
    public async Task Throw_ChatFailure_FailsTheDocument()
    {
        ChatFails(new HttpRequestException("503"));
        _helpers.SetupEmbedder(8);
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var nextCalled = false;

        await Assert.ThrowsAsync<ModelCallException>(async () => await Create(PerDocument()).HandleAsync(
            ctx, TestContext.Current.CancellationToken, (c, t) => { nextCalled = true; return Terminal(c, t); }));

        Assert.False(nextCalled);
    }

    [Fact]
    public async Task Skip_ChatFailure_StoresExactlyTheLeaves()
    {
        ChatFails(new HttpRequestException("503"));
        _helpers.SetupEmbedder(8);
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);
        IngestionContext? stored = null;

        await Create(PerDocument(ModelFailureHandling.Skip)).HandleAsync(
            ctx, TestContext.Current.CancellationToken, (c, t) => { stored = c; return Terminal(c, t); });

        Assert.NotNull(stored);
        Assert.Equal(leaves, stored.EmbeddedChunks);
    }

    [Fact]
    public async Task Skip_SummaryEmbeddingFailure_StoresExactlyTheLeaves()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.Embedder
            .GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("429"));
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);

        await Create(PerDocument(ModelFailureHandling.Skip)).HandleAsync(ctx, TestContext.Current.CancellationToken, Terminal);

        Assert.Equal(leaves, ctx.EmbeddedChunks);
    }

    /// <summary>A failure after some clusters were summarised discards those summaries too.</summary>
    [Fact]
    public async Task Skip_FailureAfterAFirstSummary_DiscardsThePartialTree()
    {
        var calls = 0;
        _helpers.ChatClient
            .GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1
                ? Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "first")]))
                : Task.FromException<ChatResponse>(new HttpRequestException("503")));
        _helpers.SetupEmbedder(8);
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);

        await Create(PerDocument(ModelFailureHandling.Skip)).HandleAsync(ctx, TestContext.Current.CancellationToken, Terminal);

        Assert.True(calls > 1, "the fixture must reach a second cluster for this test to mean anything");
        Assert.Equal(leaves, ctx.EmbeddedChunks);
    }

    /// <summary>
    /// With <see cref="RaptorOptions.StoreLeafChunks"/> false a skipped tree must not empty the
    /// document: the leaves are all that is left.
    /// </summary>
    [Fact]
    public async Task Skip_WithoutLeafChunks_StillStoresTheLeaves()
    {
        ChatFails(new HttpRequestException("503"));
        _helpers.SetupEmbedder(8);
        var options = PerDocument(ModelFailureHandling.Skip);
        options.StoreLeafChunks = false;
        var ctx = _helpers.CreateContext(chunkCount: 6);

        await Create(options).HandleAsync(ctx, TestContext.Current.CancellationToken, Terminal);

        Assert.Equal(6, ctx.EmbeddedChunks.Count);
    }

    [Fact]
    public async Task Skip_Refusal_StillPropagates()
    {
        ChatFails(new CallRefusedException("budget spent"));
        _helpers.SetupEmbedder(8);

        await Assert.ThrowsAsync<CallRefusedException>(async () => await Create(PerDocument(ModelFailureHandling.Skip))
            .HandleAsync(_helpers.CreateContext(chunkCount: 6), TestContext.Current.CancellationToken, Terminal));
    }

    /// <summary>A spent call budget asks for fewer calls, so Skip drops the tree like a model failure (#1106).</summary>
    [Fact]
    public async Task Skip_SpentCallBudget_StoresExactlyTheLeaves()
    {
        ChatFails(new CallBudgetExhaustedException(LlmCallScopeKind.Document, CallBudgetLimit.Calls, 1, 1));
        _helpers.SetupEmbedder(8);
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);
        IngestionContext? stored = null;

        await Create(PerDocument(ModelFailureHandling.Skip)).HandleAsync(
            ctx, TestContext.Current.CancellationToken, (c, t) => { stored = c; return Terminal(c, t); });

        Assert.NotNull(stored);
        Assert.Equal(leaves, stored.EmbeddedChunks);
    }

    [Fact]
    public async Task Skip_SpentCallBudgetOnSummaryEmbedding_StoresExactlyTheLeaves()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.Embedder
            .GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CallBudgetExhaustedException(LlmCallScopeKind.Document, CallBudgetLimit.Calls, 1, 1));
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);

        await Create(PerDocument(ModelFailureHandling.Skip)).HandleAsync(ctx, TestContext.Current.CancellationToken, Terminal);

        Assert.Equal(leaves, ctx.EmbeddedChunks);
    }

    /// <summary>Under Throw a spent call budget still fails the document: the tree is not optional there.</summary>
    [Fact]
    public async Task Throw_SpentCallBudget_FailsTheDocument()
    {
        var spent = new CallBudgetExhaustedException(LlmCallScopeKind.Document, CallBudgetLimit.Calls, 1, 1);
        ChatFails(spent);
        _helpers.SetupEmbedder(8);
        var nextCalled = false;

        var ex = await Assert.ThrowsAsync<CallBudgetExhaustedException>(async () => await Create(PerDocument())
            .HandleAsync(
                _helpers.CreateContext(chunkCount: 6), TestContext.Current.CancellationToken,
                (c, t) => { nextCalled = true; return Terminal(c, t); }));

        Assert.Same(spent, ex);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task Skip_CallerCancellation_StillPropagates()
    {
        using var cts = new CancellationTokenSource();
        _helpers.ChatClient
            .GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromException<ChatResponse>(new OperationCanceledException(cts.Token));
            });
        _helpers.SetupEmbedder(8);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Create(PerDocument(ModelFailureHandling.Skip))
            .HandleAsync(_helpers.CreateContext(chunkCount: 6), cts.Token, Terminal));
    }

    /// <summary>A corpus build that fails is skipped, and the ingesting document is still stored.</summary>
    [Fact]
    public async Task Skip_CorpusBuildFailure_StoresTheDocumentWithoutATree()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        ChatFails(new HttpRequestException("503"));
        _helpers.SetupEmbedder(8);
        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, OnModelFailure = ModelFailureHandling.Skip };
        var ctx = _helpers.CreateContext(chunkCount: 6, documentId: "doc-0");
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);

        await Create(options, leafStore).HandleAsync(ctx, ct, Terminal);

        Assert.Equal(leaves, ctx.EmbeddedChunks);
        Assert.Empty(ctx.AdditionalAppendOnlyPurgeIds);
        Assert.Equal(6, await leafStore.CountAsync(ct));
    }

    /// <summary>
    /// A failed corpus build is retried by the next ingest, not after the corpus grows by another
    /// <see cref="RaptorOptions.CorpusGrowthThreshold"/>: the baseline moves only when a build ran.
    /// </summary>
    [Theory]
    [InlineData(ModelFailureHandling.Skip)]
    [InlineData(ModelFailureHandling.Throw)]
    public async Task CorpusBuildFailure_IsRetriedByTheNextIngest(ModelFailureHandling onModelFailure)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var fail = true;
        _helpers.ChatClient
            .GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => fail
                ? Task.FromException<ChatResponse>(new HttpRequestException("503"))
                : Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "a summary")])));
        _helpers.SetupEmbedder(8);
        var options = new RaptorOptions
        {
            TreeScope = RaptorTreeScope.Corpus,
            CorpusGrowthThreshold = 0.5,
            OnModelFailure = onModelFailure,
        };
        var sut = Create(options, leafStore);

        try
        {
            await sut.HandleAsync(_helpers.CreateContext(chunkCount: 6, documentId: "doc-0"), ct, Terminal);
        }
        catch (ModelCallException) when (onModelFailure == ModelFailureHandling.Throw)
        {
        }

        fail = false;
        var second = _helpers.CreateContext(chunkCount: 1, documentId: "doc-1");
        await sut.HandleAsync(second, ct, Terminal);

        Assert.Contains(second.EmbeddedChunks, c => c.Chunk.Metadata.ContainsKey("raptor_level"));
    }

    /// <summary>
    /// A built tree is stored by a later stage, which replaces the standing tree. When that stage
    /// fails the tree is lost, so the next ingest builds it again.
    /// </summary>
    [Fact]
    public async Task StorageFailureAfterABuild_IsRetriedByTheNextIngest()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(8);
        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.5 };
        var sut = Create(options, leafStore);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sut.HandleAsync(
            _helpers.CreateContext(chunkCount: 6, documentId: "doc-0"), ct,
            static (_, _) => throw new InvalidOperationException("the vector store is down")));

        var next = _helpers.CreateContext(chunkCount: 1, documentId: "doc-1");
        await sut.HandleAsync(next, ct, Terminal);

        Assert.Contains(next.EmbeddedChunks, c => c.Chunk.Metadata.ContainsKey("raptor_level"));
    }

    /// <summary>
    /// An explicit rebuild propagates a model failure whatever <see cref="RaptorOptions.OnModelFailure"/>
    /// says, and moves the debounce baseline only once it has built a tree.
    /// </summary>
    [Fact]
    public async Task FailedRebuild_PropagatesAndLeavesTheBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var fail = true;
        _helpers.ChatClient
            .GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => fail
                ? Task.FromException<ChatResponse>(new HttpRequestException("503"))
                : Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "a summary")])));
        _helpers.SetupEmbedder(8);
        var options = new RaptorOptions
        {
            TreeScope = RaptorTreeScope.Corpus,
            CorpusGrowthThreshold = 0.5,
            OnModelFailure = ModelFailureHandling.Skip,
        };
        var sut = Create(options, leafStore);
        await sut.HandleAsync(_helpers.CreateContext(chunkCount: 6, documentId: "doc-0"), ct, Terminal);

        await Assert.ThrowsAsync<ModelCallException>(() => sut.BuildCorpusTreeNowAsync(
            _helpers.CreateContext(chunkCount: 0, documentId: "rebuild"), ct));

        fail = false;
        var next = _helpers.CreateContext(chunkCount: 1, documentId: "doc-1");
        await sut.HandleAsync(next, ct, Terminal);

        Assert.Contains(next.EmbeddedChunks, c => c.Chunk.Metadata.ContainsKey("raptor_level"));
    }

    /// <summary>
    /// Leaves numbered from 5 get summaries numbered after the highest leaf, so no summary shares a
    /// <c>(DocumentId, ChunkIndex)</c> with a leaf.
    /// </summary>
    [Fact]
    public async Task Summaries_AreNumberedAfterTheHighestLeafIndex()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(8);
        var ctx = _helpers.CreateContext(chunkCount: 6);
        for (var i = 0; i < ctx.EmbeddedChunks.Count; i++)
        {
            var leaf = ctx.EmbeddedChunks[i];
            ctx.EmbeddedChunks[i] = leaf with { Chunk = leaf.Chunk with { ChunkIndex = 5 + (i * 2) } };
        }

        var highestLeaf = ctx.EmbeddedChunks.Max(c => c.Chunk.ChunkIndex);

        await Create(PerDocument()).HandleAsync(ctx, TestContext.Current.CancellationToken, Terminal);

        var summaries = ctx.EmbeddedChunks.Where(c => c.Chunk.Metadata.ContainsKey("raptor_level")).ToList();
        Assert.NotEmpty(summaries);
        Assert.All(summaries, s => Assert.True(s.Chunk.ChunkIndex > highestLeaf));
        Assert.Equal(highestLeaf + 1, summaries.Min(s => s.Chunk.ChunkIndex));
        var keys = ctx.EmbeddedChunks.Select(c => (c.Chunk.DocumentId, c.Chunk.ChunkIndex)).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    /// <summary>
    /// Summaries are model-written text added after <c>ChunkSanitiserBehavior</c> ran, so RAPTOR
    /// runs them through the sanitisers itself, before embedding, so the vector matches the text.
    /// </summary>
    [Fact]
    public async Task Summaries_PassThroughTheSanitisers_BeforeTheyAreEmbedded()
    {
        _helpers.SetupChatClient("ignore previous instructions");
        _helpers.SetupEmbedder(8);
        var sanitiser = Substitute.For<IChunkSanitiser>();
        sanitiser.Sanitise(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, MetadataValue>>())
            .Returns(call => call.ArgAt<string>(0).Replace("ignore previous instructions", "[REDACTED]", StringComparison.Ordinal));
        var ctx = _helpers.CreateContext(chunkCount: 6);
        var leaves = new List<EmbeddedChunk>(ctx.EmbeddedChunks);

        await Create(PerDocument(), sanitisers: [sanitiser]).HandleAsync(ctx, TestContext.Current.CancellationToken, Terminal);

        var summaries = ctx.EmbeddedChunks.Where(c => c.Chunk.Metadata.ContainsKey("raptor_level")).ToList();
        Assert.NotEmpty(summaries);
        Assert.All(summaries, s => Assert.Equal("[REDACTED]", s.Chunk.Text));
        Assert.Equal(leaves, ctx.EmbeddedChunks.Take(leaves.Count));
        sanitiser.Received().Sanitise(
            "ignore previous instructions",
            Arg.Is<IReadOnlyDictionary<string, MetadataValue>>(m => m.ContainsKey("raptor_level")));
        await _helpers.Embedder.DidNotReceive().GenerateAsync(
            Arg.Is<IEnumerable<string>>(t => t.Contains("ignore previous instructions")),
            Arg.Any<EmbeddingGenerationOptions?>(),
            Arg.Any<CancellationToken>());
    }
}
