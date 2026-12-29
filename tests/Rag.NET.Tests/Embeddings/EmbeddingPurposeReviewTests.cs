using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.PostRetrieval;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

/// <summary>Findings from the first review of #888's PR.</summary>
public class EmbeddingPurposeReviewTests
{
    private static SearchResult Result(string text, int index) => new()
    {
        Chunk = new TextChunk { Text = text, DocumentId = new DocumentId("doc"), ChunkIndex = index },
        Score = 0.9,
    };

    private static readonly SearchResult[] Candidates = [Result("alpha", 0), Result("beta", 1), Result("gamma", 2)];

    // ── Existing calls keep binding to the existing overloads ────────────────

    [Fact]
    public async Task MmrSelector_AnExistingPositionalCall_KeepsItsTopKAndLambda()
    {
        // The overload without a purpose reads this as topK 0 and lambda 1, so it selects nothing.
        // Bound to the purpose overload it read topK 1 and lambda 0 and selected one result.
        // The trailing default is the call shape under test, so it cannot be the test's token.
#pragma warning disable xUnit1051
        var selected = await MmrSelector.SelectAsync(
            "q", Candidates, new PurposeRecordingEmbeddingGenerator(), default, 1, default);
#pragma warning restore xUnit1051

        Assert.Empty(selected);
    }

    [Fact]
    public async Task RedundancyFilter_AnExistingPositionalCall_StillCompilesAndPassesNoOptions()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();

        // The trailing default is the call shape under test, so it cannot be the test's token.
#pragma warning disable xUnit1051
        await RedundancyFilter.FilterAsync(Candidates, embedder, default, default);
#pragma warning restore xUnit1051

        Assert.Null(Assert.Single(embedder.Calls).Options);
    }

    // ── The embedding cache keys on the purpose ──────────────────────────────

    private static HybridCache Cache() =>
        new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();

    private static async Task<int> InnerCallsForAQueryAndAnOverrideOfTheSameText(EmbeddingPurposeOptions? hook)
    {
        var sut = new EmbeddingCacheBehavior
        {
            Cache = Cache(),
            CachingOptions = new CachingOptions(),
            EmbeddingPurposeOptions = hook,
        };
        var calls = 0;
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next = (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IReadOnlyList<SearchResult>>([Result("x", 0)]);
        };
        var ct = TestContext.Current.CancellationToken;

        await sut.HandleAsync(
            new RetrievalContext
            {
                Query = "q", Options = new RetrievalOptions { UseCacheEmbedding = true, EmbeddingTextOverride = "Paris" },
            },
            ct, next);
        await sut.HandleAsync(
            new RetrievalContext { Query = "Paris", Options = new RetrievalOptions { UseCacheEmbedding = true } },
            ct, next);
        return calls;
    }

    [Fact]
    public async Task EmbeddingCache_WithAHook_KeepsAQueryApartFromAHydeOverrideOfTheSameText()
    {
        Assert.Equal(2, await InnerCallsForAQueryAndAnOverrideOfTheSameText(PurposeHooks.Options()));
    }

    [Fact]
    public async Task EmbeddingCache_WithoutAHook_KeepsItsExistingKey()
    {
        Assert.Equal(1, await InnerCallsForAQueryAndAnOverrideOfTheSameText(null));
    }

    private static string EmbeddingKey(string text, EmbeddingPurpose purpose, EmbeddingPurposeOptions? hook) =>
        Rag.NET.Caching.CacheKeyGenerator.ForEmbedding(
            purpose == EmbeddingPurpose.Query ? text : "q",
            new RetrievalOptions { EmbeddingTextOverride = purpose == EmbeddingPurpose.Document ? text : null },
            hook);

    [Fact]
    public void CacheKey_WithoutAHook_IgnoresThePurpose_AndWithOneDependsOnPurposeAndProfile()
    {
        var plain = EmbeddingKey("Paris", EmbeddingPurpose.Query, hook: null);

        Assert.Equal(plain, EmbeddingKey("Paris", EmbeddingPurpose.Document, hook: null));
        var query = EmbeddingKey("Paris", EmbeddingPurpose.Query, PurposeHooks.Options("a"));
        Assert.NotEqual(plain, query, StringComparer.Ordinal);
        Assert.NotEqual(query, EmbeddingKey("Paris", EmbeddingPurpose.Document, PurposeHooks.Options("a")), StringComparer.Ordinal);
        Assert.NotEqual(query, EmbeddingKey("Paris", EmbeddingPurpose.Query, PurposeHooks.Options("b")), StringComparer.Ordinal);
    }

    // ── Precomputed vectors cannot carry a purpose ───────────────────────────

    private static IngestionContext ContextWithAPrecomputedChunk()
    {
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "a.txt", ContentType = "text/plain" },
        };
        ctx.Chunks.Add(new TextChunk
        {
            Text = "late", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0, Embedding = new float[] { 1f, 2f },
        });
        ctx.Chunks.Add(new TextChunk { Text = "plain", DocumentId = new DocumentId("doc-1"), ChunkIndex = 1 });
        return ctx;
    }

    private static readonly Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> Done =
        (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });

    [Fact]
    public async Task EmbeddingBehavior_WithAHook_FailsADocumentWithPrecomputedVectors()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new EmbeddingBehavior { Embedder = embedder, EmbeddingPurposeOptions = PurposeHooks.Options("e5") };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.HandleAsync(ContextWithAPrecomputedChunk(), TestContext.Current.CancellationToken, Done).AsTask());

        Assert.Contains("doc-1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("e5", ex.Message, StringComparison.Ordinal);
        Assert.Empty(embedder.Calls);
    }

    [Fact]
    public async Task EmbeddingBehavior_WithoutAHook_KeepsPrecomputedVectors()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new EmbeddingBehavior { Embedder = embedder };
        var ctx = ContextWithAPrecomputedChunk();

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, Done);

        Assert.Equal(["plain"], Assert.Single(embedder.Calls).Inputs);
        Assert.Equal([1f, 2f], ctx.EmbeddedChunks[0].Embedding.ToArray());
    }

    // ── Second review round ──────────────────────────────────────────────────

    [Fact]
    public void CacheKey_APurposedKey_HasItsOwnPrefix()
    {
        // Without it, a text that spells out the profile and the purpose could share a key with a
        // purposed one, and an entry without a purpose could answer a purposed query.
        Assert.StartsWith(
            "rag:embed:purpose:", EmbeddingKey("Paris", EmbeddingPurpose.Query, PurposeHooks.Options("e5")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChunkingBehavior_WithAHook_RejectsPrecomputedVectors_BeforeAnyLaterBehaviourRuns()
    {
        var sut = new ChunkingBehavior { EmbeddingPurposeOptions = PurposeHooks.Options("e5") };
        var nextRan = false;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.HandleAsync(
            ContextWithAPrecomputedChunk(), TestContext.Current.CancellationToken,
            (c, _) =>
            {
                nextRan = true;
                return Done(c, CancellationToken.None);
            }).AsTask());

        Assert.False(nextRan);
        Assert.Contains("doc-1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChunkingBehavior_WithoutAHook_PassesPrecomputedVectorsOn()
    {
        var sut = new ChunkingBehavior();
        var nextRan = false;

        await sut.HandleAsync(
            ContextWithAPrecomputedChunk(), TestContext.Current.CancellationToken,
            (c, _) =>
            {
                nextRan = true;
                return Done(c, CancellationToken.None);
            });

        Assert.True(nextRan);
    }

    [Fact]
    public void TheDefaultIngestionPipeline_RunsTheCheck_BeforeTheBehavioursThatWrite()
    {
        var order = new Rag.NET.DependencyInjection.IngestionPipelineBuilder().GetBehaviorTypes().ToList();

        Assert.True(order.IndexOf(typeof(ChunkingBehavior)) < order.IndexOf(typeof(TagIngestionBehavior)));
        Assert.True(order.IndexOf(typeof(ChunkingBehavior)) < order.IndexOf(typeof(ParentDocumentIngestionBehavior)));
    }
}
