using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Retrieval;

/// <summary>
/// <see cref="SearchResult.RelevanceScore"/> holds what the reranker said, beside the score of the search
/// (#1105).
/// </summary>
public class RelevanceScoreTests
{
    /// <summary>Gives the results the listed relevances, in the order they arrive in.</summary>
    private sealed class ScriptedReranker(params double[] relevances) : IReranker
    {
        public Task<IReadOnlyList<RerankResult>> RerankAsync(
            string query, IReadOnlyList<SearchResult> results, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RerankResult>>(
                [.. results.Select((r, i) => new RerankResult { SearchResult = r, RelevanceScore = relevances[i] })]);
    }

    private sealed class FailingReranker : IReranker
    {
        public Task<IReadOnlyList<RerankResult>> RerankAsync(
            string query, IReadOnlyList<SearchResult> results, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("reranker down");
    }

    private static SearchResult Result(string id, double score) => new()
    {
        Chunk = new TextChunk { Text = id, DocumentId = new DocumentId(id), ChunkIndex = 0 },
        Score = score,
    };

    private static ValueTask<IReadOnlyList<SearchResult>> RerankAsync(
        IReranker reranker, RetrievalOptions options, params SearchResult[] results) =>
        new RerankingBehavior { Reranker = reranker }.HandleAsync(
            new RetrievalContext { Query = "q", Options = options },
            TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(results));

    private static string Describe(IEnumerable<SearchResult> results) =>
        string.Join(", ", results.Select(r => FormattableString.Invariant(
            $"{r.Chunk.DocumentId.Value} {r.Score} {(r.RelevanceScore is { } relevance ? relevance : "none")}")));

    [Fact]
    public async Task AfterReranking_AResultHasTheRelevanceAndItsOwnScore()
    {
        var results = await RerankAsync(
            new ScriptedReranker(-3, 0, 7.5), new RetrievalOptions(), Result("a", 0.9), Result("b", 0.8), Result("c", 0.7));

        Assert.Equal("c 0.7 7.5, b 0.8 0, a 0.9 -3", Describe(results));
    }

    /// <remarks>A custom reranker may reject a result with negative infinity. JSON cannot hold the number.</remarks>
    [Fact]
    public async Task ARelevanceThatIsNotFinite_IsLeftOut_AndStillDecidesTheOrder()
    {
        var results = await RerankAsync(
            new ScriptedReranker(double.NegativeInfinity, 0.5, double.PositiveInfinity, double.NaN),
            new RetrievalOptions(),
            Result("rejected", 0.9), Result("scored", 0.8), Result("pinned", 0.7), Result("nan", 0.6));

        Assert.Equal("pinned 0.7 none, scored 0.8 0.5, rejected 0.9 none, nan 0.6 none", Describe(results));
    }

    [Fact]
    public async Task AfterAFailedRerank_ThereIsNoRelevance()
    {
        var results = await RerankAsync(new FailingReranker(), new RetrievalOptions(), Result("a", 0.9));

        Assert.Equal("a 0.9 none", Describe(results));
    }

    [Fact]
    public async Task WithRerankingOff_ThereIsNoRelevance()
    {
        var results = await RerankAsync(
            new ScriptedReranker(1), new RetrievalOptions { UseReranking = false }, Result("a", 0.9));

        Assert.Equal("a 0.9 none", Describe(results));
    }

    [Theory]
    [InlineData(typeof(ResultCacheBehavior))]
    [InlineData(typeof(EmbeddingCacheBehavior))]
    public async Task ACachedResult_KeepsItsRelevance(Type cacheType)
    {
        await using var services = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        var cache = services.GetRequiredService<HybridCache>();
        IRetrievalBehavior sut = cacheType == typeof(ResultCacheBehavior)
            ? new ResultCacheBehavior { Cache = cache, CachingOptions = new CachingOptions() }
            : new EmbeddingCacheBehavior { Cache = cache, CachingOptions = new CachingOptions() };
        var context = new RetrievalContext
        {
            Query = "q",
            Options = new RetrievalOptions { UseCacheResult = true, UseCacheEmbedding = true },
        };
        var searches = 0;

        ValueTask<IReadOnlyList<SearchResult>> SearchAsync() => sut.HandleAsync(
            context,
            TestContext.Current.CancellationToken,
            (_, _) =>
            {
                searches++;
                return ValueTask.FromResult<IReadOnlyList<SearchResult>>(
                    [Result("a", 0.1) with { RelevanceScore = 0.75 }, Result("b", 0.9)]);
            });

        await SearchAsync();
        var cached = await SearchAsync();

        Assert.Equal(1, searches);
        Assert.Equal("a 0.1 0.75, b 0.9 none", Describe(cached));
    }

    /// <summary>Every step of the default chain that runs after reranking hands the relevance on.</summary>
    [Fact]
    public async Task ThroughTheWholeChain_TheRelevanceReachesTheCaller()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryVectorStore();
        await store.StoreAsync([Embedded("a", 1f, 0f), Embedded("b", 0.9f, 0.4f), Embedded("c", 0.5f, 0.8f)], ct);
        var parents = new InMemoryParentChunkStore();
        foreach (var id in (string[])["a", "b", "c"])
            parents.Add(id, 0, $"parent {id}");

        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Embedder());
        services.AddSingleton<IVectorStore>(store);
        services.AddSingleton<IReranker>(new ScriptedReranker(0.1, 0.2, 0.3));
        services.AddRagNet(b => b.UseCaching().UseParentDocumentRetrieval());
        services.AddSingleton<IParentChunkStore>(parents);
        await using var sp = services.BuildServiceProvider();
        var retriever = sp.GetRequiredService<IRetriever>();
        var options = new RetrievalOptions
        {
            TopK = 3,
            UseMmr = true,
            UseRedundancyFilter = true,
            RedundancyThreshold = 1f,
            MaxContextTokens = 1000,
            UseLostInTheMiddleReordering = true,
        };

        var first = await retriever.RetrieveAsync("q", options, ct);
        var second = await retriever.RetrieveAsync("q", options, ct);

        const string Expected = "parent a 0.1, parent b 0.2, parent c 0.3";
        Assert.Equal(Expected, RelevanceByText(first.Value));
        Assert.Equal(Expected, RelevanceByText(second.Value));
    }

    private static string RelevanceByText(IReadOnlyList<SearchResult> results) =>
        string.Join(", ", results
            .OrderBy(r => r.Chunk.Text, StringComparer.Ordinal)
            .Select(r => FormattableString.Invariant($"{r.Chunk.Text} {r.RelevanceScore}")));

    private static EmbeddedChunk Embedded(string id, float x, float y) => new()
    {
        Chunk = new TextChunk
        {
            Text = id,
            DocumentId = new DocumentId(id),
            ChunkIndex = 0,
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
            {
                [ReservedMetadataKeys.ParentKey] = $"{id}:0",
            },
        },
        Embedding = new[] { x, y },
    };

    private static IEmbeddingGenerator<string, Embedding<float>> Embedder()
    {
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => new GeneratedEmbeddings<Embedding<float>>(
                call.Arg<IEnumerable<string>>().Select(text => new Embedding<float>((float[])(text switch
                {
                    "parent b" => [0.9f, 0.4f],
                    "parent c" => [0.5f, 0.8f],
                    _ => [1f, 0f],
                }))).ToList()));
        return embedder;
    }
}
