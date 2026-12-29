using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Retrieval.Behaviors;

public class RetrievalBehaviorTests
{
    // ── Helpers ──────────────────────────────────────────────────────────────

    private static SearchResult MakeResult(string docId, int chunkIndex, double score) =>
        new()
        {
            Chunk = new TextChunk { Text = $"{docId}-{chunkIndex}", DocumentId = new DocumentId(docId), ChunkIndex = chunkIndex },
            Score = score
        };

    private static RetrievalContext MakeCtx(RetrievalOptions options) =>
        new() { Query = "test query", Options = options };

    private static Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>>
        NextReturning(IReadOnlyList<SearchResult> results) =>
        (_, _) => ValueTask.FromResult(results);

    // ── LostInTheMiddleBehavior ───────────────────────────────────────────────

    [Fact]
    public async Task LostInTheMiddle_WhenFlagFalse_ReturnsResultsUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
            MakeResult("doc-2", 0, 0.8),
            MakeResult("doc-3", 0, 0.7),
        };

        var sut = new LostInTheMiddleBehavior();
        var ctx = MakeCtx(new RetrievalOptions { UseLostInTheMiddleReordering = false });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    [Fact]
    public async Task LostInTheMiddle_WhenFlagTrue_ReordersResults()
    {
        var ct = TestContext.Current.CancellationToken;
        // With 4 results: even-indexed (0,2) go left, odd-indexed (1,3) go right
        // Input: doc-1(0.9), doc-2(0.8), doc-3(0.7), doc-4(0.6)
        // Expected: doc-1, doc-3, doc-4, doc-2
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
            MakeResult("doc-2", 0, 0.8),
            MakeResult("doc-3", 0, 0.7),
            MakeResult("doc-4", 0, 0.6),
        };

        var sut = new LostInTheMiddleBehavior();
        var ctx = MakeCtx(new RetrievalOptions { UseLostInTheMiddleReordering = true });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Equal(4, output.Count);
        Assert.Equal("doc-1", output[0].Chunk.DocumentId);
        Assert.Equal("doc-3", output[1].Chunk.DocumentId);
        Assert.Equal("doc-4", output[2].Chunk.DocumentId);
        Assert.Equal("doc-2", output[3].Chunk.DocumentId);
    }

    // ── MmrBehavior ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Mmr_WhenFlagFalse_PassesThroughToNext()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
            MakeResult("doc-2", 0, 0.8),
        };

        // Embedder is null! — must not be called when UseMmr = false
        var sut = new MmrBehavior { Embedder = null! };
        var ctx = MakeCtx(new RetrievalOptions { UseMmr = false });

        var nextCalled = false;
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next =
            (_, _) =>
            {
                nextCalled = true;
                return ValueTask.FromResult<IReadOnlyList<SearchResult>>(results);
            };

        var output = await sut.HandleAsync(ctx, ct, next);

        Assert.True(nextCalled);
        Assert.Same(results, output);
    }

    // ── RedundancyFilterBehavior ──────────────────────────────────────────────

    [Fact]
    public async Task RedundancyFilter_WhenFlagFalse_ReturnsNextResultsUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
            MakeResult("doc-2", 0, 0.8),
        };

        // Embedder is null! — must not be called when UseRedundancyFilter = false
        var sut = new RedundancyFilterBehavior { Embedder = null! };
        var ctx = MakeCtx(new RetrievalOptions { UseRedundancyFilter = false });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    // ── ParentDocumentRetrievalBehavior ───────────────────────────────────────

    [Fact]
    public async Task ParentDocument_WhenStoreNull_ReturnsNextResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        var sut = new ParentDocumentRetrievalBehavior { ParentStore = null };
        var ctx = MakeCtx(new RetrievalOptions { UseParentDocument = true });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    [Fact]
    public async Task ParentDocument_WhenFlagFalse_ReturnsNextResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        var store = new InMemoryParentChunkStore();
        var sut = new ParentDocumentRetrievalBehavior { ParentStore = store };
        var ctx = MakeCtx(new RetrievalOptions { UseParentDocument = false });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    /// <summary>
    /// Parent-document retrieval runs outside reranking, so the order it receives is the
    /// reranker's. Sorting by <c>Score</c>, the store's number, undid it (#1105).
    /// </summary>
    [Fact]
    public async Task ParentDocument_AfterAReranker_KeepsTheRerankersOrder()
    {
        var store = new InMemoryParentChunkStore();
        store.Add("a", 0, "parent a");
        store.Add("b", 0, "parent b");
        var children = new List<SearchResult>
        {
            WithParent(MakeResult("a", 0, 0.9), 0),
            WithParent(MakeResult("b", 0, 0.8), 0),
            MakeResult("c", 0, 0.7),
        };

        var output = await RetrieveParentsAsync(store, children, topK: 3, ReversingReranker());

        Assert.Equal("c-0, parent b, parent a", string.Join(", ", output.Select(r => r.Chunk.Text)));
        Assert.Equal([0.7, 0.8, 0.9], output.Select(r => r.Score));
    }

    /// <summary>The first child of a parent is its best one, and the parent carries that child's score.</summary>
    [Fact]
    public async Task ParentDocument_AfterAReranker_TakesTheRerankersBestChildPerParent()
    {
        var store = new InMemoryParentChunkStore();
        store.Add("a", 0, "parent a");
        var children = new List<SearchResult>
        {
            WithParent(MakeResult("a", 0, 0.9), 0),
            MakeResult("b", 0, 0.8),
            WithParent(MakeResult("a", 1, 0.7), 0),
        };

        var output = await RetrieveParentsAsync(store, children, topK: 3, ReversingReranker());

        Assert.Equal("parent a, b-0", string.Join(", ", output.Select(r => r.Chunk.Text)));
        Assert.Equal(1, output[0].Chunk.ChunkIndex);
        Assert.Equal(0.7, output[0].Score);
    }

    /// <summary>Without a reranker the store's order, best first, is the order of the parents.</summary>
    [Fact]
    public async Task ParentDocument_WithoutAReranker_ReturnsTheBestTopKByStoreScore()
    {
        var store = new InMemoryParentChunkStore();
        store.Add("a", 0, "parent a");
        store.Add("c", 0, "parent c");
        var children = new List<SearchResult>
        {
            WithParent(MakeResult("a", 0, 0.9), 0),
            MakeResult("b", 0, 0.8),
            WithParent(MakeResult("a", 1, 0.7), 0),
            WithParent(MakeResult("c", 0, 0.6), 0),
            MakeResult("d", 0, 0.5),
        };

        var output = await RetrieveParentsAsync(store, children, topK: 3, reranker: null);

        Assert.Equal("parent a, b-0, parent c", string.Join(", ", output.Select(r => r.Chunk.Text)));
        Assert.Equal([0.9, 0.8, 0.6], output.Select(r => r.Score));
    }

    /// <summary>A document id may hold colons, as every URL does; the chunk index follows the last one.</summary>
    [Fact]
    public async Task ParentDocument_WhenTheDocumentIdHasColons_StillFindsTheParent()
    {
        var store = new InMemoryParentChunkStore();
        store.Add("https://example.com/a", 2, "parent a");

        var output = await RetrieveParentsAsync(
            store, [WithParent(MakeResult("https://example.com/a", 0, 0.9), 2)], topK: 3, reranker: null);

        Assert.Equal("parent a", Assert.Single(output).Chunk.Text);
    }

    /// <summary>A child whose parent cannot be found keeps its place and its own text.</summary>
    [Theory]
    [InlineData("a:7")]
    [InlineData("no-index")]
    [InlineData("a:not-a-number")]
    public async Task ParentDocument_WhenTheParentIsUnknown_KeepsTheChild(string parentKey)
    {
        var store = new InMemoryParentChunkStore();
        store.Add("a", 0, "parent a");
        var child = MakeResult("a", 0, 0.9);
        child.Chunk.Metadata[ReservedMetadataKeys.ParentKey] = parentKey;

        var output = await RetrieveParentsAsync(store, [child], topK: 3, reranker: null);

        Assert.Same(child, Assert.Single(output));
    }

    /// <summary>A failed lookup over no more than TopK children returns them all.</summary>
    [Fact]
    public async Task ParentDocument_WhenTheStoreThrowsOverFewChildren_ReturnsThemAll()
    {
        var store = Substitute.For<IParentChunkStore>();
        store.TryGet(Arg.Any<string>(), Arg.Any<int>(), out Arg.Any<string?>())
            .Returns(_ => throw new InvalidOperationException("store down"));
        List<SearchResult> children = [WithParent(MakeResult("a", 0, 0.9), 0)];

        var output = await RetrieveParentsAsync(store, children, topK: 3, reranker: null);

        Assert.Same(children, output);
    }

    /// <summary>A failed lookup degrades to the caller's TopK, not to the over-fetched children.</summary>
    [Fact]
    public async Task ParentDocument_WhenTheStoreThrows_ReturnsAtMostTopKChildren()
    {
        var store = Substitute.For<IParentChunkStore>();
        store.TryGet(Arg.Any<string>(), Arg.Any<int>(), out Arg.Any<string?>())
            .Returns(_ => throw new InvalidOperationException("store down"));
        var children = Enumerable.Range(0, 6)
            .Select(i => WithParent(MakeResult($"doc-{i}", 0, 0.9 - (i * 0.1)), 0))
            .ToList();

        var output = await RetrieveParentsAsync(store, children, topK: 2, reranker: null);

        Assert.Equal("doc-0-0, doc-1-0", string.Join(", ", output.Select(r => r.Chunk.Text)));
    }

    /// <summary>
    /// CRAG returns its web results in their ranked place, so parent-document retrieval, which keeps the
    /// first TopK, does not always cut them (#1105).
    /// </summary>
    [Fact]
    public async Task ParentDocument_WhenCragAppendsWebResults_TheyCanStillWinAPlace()
    {
        var webSearch = Substitute.For<IWebSearch>();
        webSearch.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SearchResult>>([MakeResult("web", 0, 0.95)]));
        var crag = new CorrectiveRagBehavior { WebSearch = webSearch };
        var parents = new ParentDocumentRetrievalBehavior { ParentStore = new InMemoryParentChunkStore() };
        var local = Enumerable.Range(0, 6).Select(i => MakeResult($"doc-{i}", 0, 0.3 - (i * 0.01))).ToList();

        var output = await parents.HandleAsync(
            MakeCtx(new RetrievalOptions { TopK = 2, UseCrag = true, CragFallbackMode = CragFallbackMode.Append }),
            TestContext.Current.CancellationToken,
            (ctx, ct) => crag.HandleAsync(ctx, ct, NextReturning(local)));

        Assert.Equal("web-0, doc-0-0", string.Join(", ", output.Select(r => r.Chunk.Text)));
    }

    /// <summary>Runs the parent step around the reranking step, as the default chain does.</summary>
    private static async Task<IReadOnlyList<SearchResult>> RetrieveParentsAsync(
        IParentChunkStore store, IReadOnlyList<SearchResult> children, int topK, IReranker? reranker)
    {
        var parents = new ParentDocumentRetrievalBehavior { ParentStore = store };
        var reranking = new RerankingBehavior { Reranker = reranker };
        return await parents.HandleAsync(
            MakeCtx(new RetrievalOptions { TopK = topK }),
            TestContext.Current.CancellationToken,
            (ctx, ct) => reranking.HandleAsync(ctx, ct, NextReturning(children)));
    }

    private static IReranker ReversingReranker()
    {
        var reranker = Substitute.For<IReranker>();
        reranker.RerankAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SearchResult>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<RerankResult>>(
                [.. call.ArgAt<IReadOnlyList<SearchResult>>(1)
                    .Select((r, i) => new RerankResult { SearchResult = r, RelevanceScore = i })]));
        return reranker;
    }

    private static SearchResult WithParent(SearchResult child, int parentIndex) =>
        child with
        {
            Chunk = child.Chunk with
            {
                Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
                {
                    [ReservedMetadataKeys.ParentKey] = $"{child.Chunk.DocumentId.Value}:{parentIndex}",
                },
            },
        };

    // ── ResultCacheBehavior ───────────────────────────────────────────────────

    [Fact]
    public async Task ResultCache_WhenFlagFalse_CallsNext()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        // Cache and CachingOptions are null — flag-false short-circuits before touching them
        var sut = new ResultCacheBehavior { Cache = null, CachingOptions = null };
        var ctx = MakeCtx(new RetrievalOptions { UseCacheResult = false });

        var nextCalled = false;
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next =
            (_, _) =>
            {
                nextCalled = true;
                return ValueTask.FromResult<IReadOnlyList<SearchResult>>(results);
            };

        var output = await sut.HandleAsync(ctx, ct, next);

        Assert.True(nextCalled);
        Assert.Same(results, output);
    }

    // ── RerankingBehavior ─────────────────────────────────────────────────────

    [Fact]
    public async Task Reranking_WhenRerankerNull_ReturnsNextResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
            MakeResult("doc-2", 0, 0.8),
        };

        var sut = new RerankingBehavior { Reranker = null };
        var ctx = MakeCtx(new RetrievalOptions { UseReranking = true });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    [Fact]
    public async Task Reranking_WhenFlagFalse_ReturnsNextResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        var reranker = Substitute.For<IReranker>();
        var sut = new RerankingBehavior { Reranker = reranker };
        var ctx = MakeCtx(new RetrievalOptions { UseReranking = false });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
        await reranker.DidNotReceive().RerankAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SearchResult>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A failing reranker degrades to the caller's <c>TopK</c>, not to the candidate pool.
    /// <para>
    /// The failure path returned the candidate list untouched, and that list is
    /// <c>CandidateCount</c> long — <c>TopK * 3</c> by default. So a reranker throwing did not
    /// degrade the request, it <b>widened</b> it: asking for 5 chunks and getting 15, with only a
    /// warning about reranking to explain it (issue #94).
    /// </para>
    /// </summary>
    [Fact]
    public async Task Reranking_WhenRerankerThrows_FallsBackToTopKRatherThanTheWholeCandidatePool()
    {
        var ct = TestContext.Current.CancellationToken;
        var candidates = new List<SearchResult>();
        for (var i = 0; i < 15; i++)
            candidates.Add(MakeResult($"doc-{i}", 0, 1.0 - (i * 0.01)));

        var reranker = Substitute.For<IReranker>();
        reranker.RerankAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SearchResult>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<RerankResult>>>(_ => throw new InvalidOperationException("reranker down"));

        var sut = new RerankingBehavior { Reranker = reranker };
        var ctx = MakeCtx(new RetrievalOptions { UseReranking = true, TopK = 5 });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(candidates));

        Assert.Equal(5, output.Count);
    }

    /// <summary>
    /// A reranker returning fewer than <c>TopK</c> is reported rather than silently accepted.
    /// <para>
    /// <c>CohereRerankerOptions.TopN</c> defaulted to 5, so a caller asking for 20 got 5 chunks:
    /// the behaviour's <c>Take(TopK)</c> was a no-op over a list the reranker had already cut, and
    /// nothing said so. The ONNX reranker returns every candidate, so the same configuration gave
    /// different answer sizes depending on which reranker was registered.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Reranking_WhenRerankerReturnsFewerThanTopK_LogsRatherThanSilentlyShrinking()
    {
        var ct = TestContext.Current.CancellationToken;
        var candidates = new List<SearchResult>();
        for (var i = 0; i < 30; i++)
            candidates.Add(MakeResult($"doc-{i}", 0, 1.0 - (i * 0.01)));

        // The shape a capped reranker produces: fewer results than the caller asked for.
        var capped = new List<RerankResult>();
        for (var i = 0; i < 5; i++)
            capped.Add(new RerankResult { SearchResult = candidates[i], RelevanceScore = 1.0 - (i * 0.01) });

        var reranker = Substitute.For<IReranker>();
        reranker.RerankAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SearchResult>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RerankResult>>(capped));

        var logger = new RecordingLogger();
        var sut = new RerankingBehavior { Reranker = reranker };
        var ctx = MakeCtx(new RetrievalOptions { UseReranking = true, TopK = 10 }) with { Logger = logger };

        var output = await sut.HandleAsync(ctx, ct, NextReturning(candidates));

        Assert.Equal(5, output.Count);
        Assert.Contains(
            logger.Messages,
            message => message.Contains("returned 5 results for a TopK of 10", StringComparison.Ordinal));
    }

    /// <summary>Captures formatted log messages so a warning can be asserted on rather than assumed.</summary>
    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    // ── ContextBudgetBehavior ─────────────────────────────────────────────────

    /// <summary>No budget configured leaves the result set exactly as it was.</summary>
    [Fact]
    public async Task ContextBudget_WhenUnset_ReturnsResultsUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult> { MakeResult("doc-1", 0, 0.9) };

        var sut = new ContextBudgetBehavior();
        var ctx = MakeCtx(new RetrievalOptions());

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    /// <summary>
    /// The budget drops from the tail, so the chunks that survive are the highest-ranked ones.
    /// <para>
    /// TopK bounds how many chunks come back, never how long they are — so a corpus rechunked
    /// from 500 to 4,000 characters silently multiplied the prompt at the same TopK, with no
    /// error until the model rejected the request (issue #85).
    /// </para>
    /// </summary>
    [Fact]
    public async Task ContextBudget_WhenOverBudget_KeepsTheHighestRankedChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            WithText("doc-1", "alpha beta gamma delta", 0.9),
            WithText("doc-2", "epsilon zeta eta theta", 0.8),
            WithText("doc-3", "iota kappa lambda mu", 0.7),
        };

        // Enough for roughly the first two chunks, not all three.
        var sut = new ContextBudgetBehavior();
        var ctx = MakeCtx(new RetrievalOptions { MaxContextTokens = 8 });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.True(output.Count < results.Count, "nothing was dropped, so the budget did nothing");
        Assert.Equal("doc-1", output[0].Chunk.DocumentId);
        Assert.DoesNotContain(output, r => string.Equals(r.Chunk.DocumentId, "doc-3", StringComparison.Ordinal));
    }

    /// <summary>A set already inside the budget is returned as-is, with nothing dropped.</summary>
    [Fact]
    public async Task ContextBudget_WhenWithinBudget_DropsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult> { WithText("doc-1", "short", 0.9) };

        var sut = new ContextBudgetBehavior();
        var ctx = MakeCtx(new RetrievalOptions { MaxContextTokens = 1000 });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    /// <summary>
    /// The budget runs <b>inside</b> LostInTheMiddle in the behaviour chain, so ranking decides
    /// what survives and reordering only arranges the survivors.
    /// <para>
    /// The other order drops whichever chunk ends up last, and lost-in-the-middle deliberately
    /// puts the weakest chunk in the middle and strong ones at both ends — so the dropped chunk
    /// would be a mid-ranked one, chosen by position rather than by rank. This pins the registered
    /// order rather than the reasoning.
    /// </para>
    /// </summary>
    [Fact]
    public void ContextBudget_RunsInsideLostInTheMiddle_SoRankDecidesWhatSurvives()
    {
        var order = new RetrievalPipelineBuilder().GetBehaviorTypes();

        var reorder = IndexOfBehavior(order, typeof(LostInTheMiddleBehavior));
        var budget = IndexOfBehavior(order, typeof(ContextBudgetBehavior));

        Assert.True(reorder >= 0 && budget >= 0, "both behaviours must be registered");
        Assert.True(
            budget > reorder,
            "ContextBudgetBehavior must sit inside LostInTheMiddleBehavior — later in the list is "
            + "further in, so the budget trims a settled ranking and the reorder then applies to "
            + "the survivors. Outside it, the budget would drop by position after reordering.");
    }

    /// <summary>The position of a behaviour in the registered chain, or -1.</summary>
    /// <param name="order">The registered behaviour types, outermost first.</param>
    /// <param name="behavior">The behaviour to locate.</param>
    /// <returns>Its index, or -1 when it is not registered.</returns>
    private static int IndexOfBehavior(IReadOnlyList<Type> order, Type behavior)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == behavior)
            {
                return i;
            }
        }

        return -1;
    }

    private static SearchResult WithText(string docId, string text, double score) =>
        new()
        {
            Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(docId), ChunkIndex = 0 },
            Score = score,
        };

    // ── HydeBehavior ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Hyde_WhenGeneratorNull_ReturnsNextResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        var sut = new HydeBehavior { HydeGenerator = null };
        var ctx = MakeCtx(new RetrievalOptions { UseHyde = true });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    [Fact]
    public async Task Hyde_WhenEnabled_PassesHypotheticalDocAsEmbeddingOverride()
    {
        var ct = TestContext.Current.CancellationToken;
        const string hypotheticalDoc = "This is the hypothetical document.";
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        var generator = Substitute.For<IHypotheticalDocumentGenerator>();
        generator.GenerateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(hypotheticalDoc));

        var sut = new HydeBehavior { HydeGenerator = generator };
        var ctx = MakeCtx(new RetrievalOptions { UseHyde = true });

        string? capturedOverride = null;
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next =
            (innerCtx, _) =>
            {
                capturedOverride = innerCtx.Options.EmbeddingTextOverride;
                return ValueTask.FromResult<IReadOnlyList<SearchResult>>(results);
            };

        var output = await sut.HandleAsync(ctx, ct, next);

        Assert.Equal(hypotheticalDoc, capturedOverride);
        Assert.Same(results, output);
    }

    // ── MultiQueryBehavior ────────────────────────────────────────────────────

    [Fact]
    public async Task MultiQuery_WhenExpanderNull_ReturnsNextResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var results = new List<SearchResult>
        {
            MakeResult("doc-1", 0, 0.9),
        };

        var sut = new MultiQueryBehavior { QueryExpander = null };
        var ctx = MakeCtx(new RetrievalOptions { UseMultiQuery = true });

        var output = await sut.HandleAsync(ctx, ct, NextReturning(results));

        Assert.Same(results, output);
    }

    // ── VectorStoreBehavior ───────────────────────────────────────────────────

    [Fact]
    public async Task VectorStore_WhenDenseSearch_CallsVectorStoreAndReturnsResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();

        var queryEmbedding = new Embedding<float>(new float[] { 0.1f, 0.2f });
        var expected = MakeResult("doc-1", 0, 0.95);

        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>([queryEmbedding]));

        vectorStore.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(new List<SearchResult> { expected });

        var sut = new VectorStoreBehavior
        {
            VectorStore = vectorStore,
            Embedder = embedder,
        };

        var ctx = MakeCtx(new RetrievalOptions { UseHybridSearch = false });
        var output = await sut.HandleAsync(ctx, ct, (_, _) => throw new InvalidOperationException("Terminal behavior must not call next"));

        Assert.Single(output);
        Assert.Equal(0.95, output[0].Score);
    }

    [Fact]
    public async Task VectorStore_WhenHybridSearch_PerformsDenseOnlySearch()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();

        var queryEmbedding = new Embedding<float>(new float[] { 0.1f, 0.2f });
        var expected = MakeResult("doc-1", 0, 0.95);

        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>([queryEmbedding]));
        vectorStore.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(new List<SearchResult> { expected });

        var sut = new VectorStoreBehavior
        {
            VectorStore = vectorStore,
            Embedder = embedder,
        };
        var ctx = MakeCtx(new RetrievalOptions { UseHybridSearch = true });

        var output = await sut.HandleAsync(ctx, ct, (_, _) => throw new InvalidOperationException("must not call next"));

        Assert.Single(output);
        await vectorStore.Received(1).SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>());
    }
}
