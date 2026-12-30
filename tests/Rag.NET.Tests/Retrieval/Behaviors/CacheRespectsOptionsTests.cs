using System.Reflection;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.Retrieval.Specifications;
using Xunit;

namespace Rag.NET.Tests.Retrieval.Behaviors;

/// <summary>
/// Both retrieval caches hold search results, so a request must never be answered with results that
/// were computed for other options, least of all for another <c>MetadataFilter</c>.
/// </summary>
public class CacheRespectsOptionsTests
{
    private static readonly EnsembleOptions Weights = new() { DenseWeight = 0.7f, Bm25Weight = 0.2f, SparseWeight = 0.1f, K = 10 };

    /// <summary>One changed value for every option that changes what the search below the embedding cache returns.</summary>
    private static readonly Dictionary<string, RetrievalOptions> SearchVariants = new(StringComparer.Ordinal)
    {
        [nameof(RetrievalOptions.TopK)] = new() { TopK = 9 },
        [nameof(RetrievalOptions.MinScore)] = new() { MinScore = 0.4 },
        [nameof(RetrievalOptions.MetadataFilter)] = new() { MetadataFilter = Filter(("tenant", "b")) },
        [nameof(RetrievalOptions.UseHybridSearch)] = new() { UseHybridSearch = true },
        [nameof(RetrievalOptions.UseSparseSearch)] = new() { UseSparseSearch = false },
        [nameof(RetrievalOptions.EnsembleOptions)] = new() { EnsembleOptions = Weights },
    };

    /// <summary>The same for the options that only the behaviours between the two caches read.</summary>
    private static readonly Dictionary<string, RetrievalOptions> PipelineVariants = new(StringComparer.Ordinal)
    {
        [nameof(RetrievalOptions.UseLostInTheMiddleReordering)] = new() { UseLostInTheMiddleReordering = true },
        [nameof(RetrievalOptions.UseRedundancyFilter)] = new() { UseRedundancyFilter = true },
        [nameof(RetrievalOptions.RedundancyThreshold)] = new() { RedundancyThreshold = 0.5f },
        [nameof(RetrievalOptions.MaxContextTokens)] = new() { MaxContextTokens = 100 },
        [nameof(RetrievalOptions.UseMmr)] = new() { UseMmr = true },
        [nameof(RetrievalOptions.MmrLambda)] = new() { MmrLambda = 0.9f },
        [nameof(RetrievalOptions.MmrCandidateCount)] = new() { MmrCandidateCount = 40 },
        [nameof(RetrievalOptions.UseMultiQuery)] = new() { UseMultiQuery = false },
        [nameof(RetrievalOptions.UseReranking)] = new() { UseReranking = false },
        [nameof(RetrievalOptions.CandidateCount)] = new() { CandidateCount = 40 },
        [nameof(RetrievalOptions.UseHyde)] = new() { UseHyde = false },
        [nameof(RetrievalOptions.UseAdaptiveRetrieval)] = new() { UseAdaptiveRetrieval = true },
        [nameof(RetrievalOptions.UseCrag)] = new() { UseCrag = true },
        [nameof(RetrievalOptions.CragScoreThreshold)] = new() { CragScoreThreshold = 0.9f },
        [nameof(RetrievalOptions.CragFallbackMode)] = new() { CragFallbackMode = CragFallbackMode.Append },
        [nameof(RetrievalOptions.UseParentDocument)] = new() { UseParentDocument = false },
        [nameof(RetrievalOptions.MaxLlmCalls)] = new() { MaxLlmCalls = 0 },
        [nameof(RetrievalOptions.MaxLlmTokens)] = new() { MaxLlmTokens = 10 },
        [nameof(RetrievalOptions.TimeWeightingHalfLife)] = new() { TimeWeightingHalfLife = TimeSpan.FromDays(7) },
    };

    /// <summary>Options no key needs, with the reason.</summary>
    private static readonly string[] Exempt =
    [
        nameof(RetrievalOptions.Filter), // cannot be keyed: a request with one skips both caches
        nameof(RetrievalOptions.UseCacheEmbedding), // decides whether the cache is read at all
        nameof(RetrievalOptions.UseCacheResult),
        nameof(RetrievalOptions.UseSelfQuery), // read outside both caches; its rewrite is in both keys
        nameof(RetrievalOptions.UseTagRetrieval),
        nameof(RetrievalOptions.UseTimeWeighting), // Score mode runs outside both; for Rank see the hosts test
    ];

    public static TheoryData<string> SearchOptionNames => [.. SearchVariants.Keys];

    public static TheoryData<string> ResultOptionNames => [.. SearchVariants.Keys, .. PipelineVariants.Keys];

    private static Dictionary<string, MetadataValue> Filter(params (string Key, MetadataValue Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static HybridCache Cache() =>
        new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();

    private static EmbeddingCacheBehavior EmbeddingCache() => new() { Cache = Cache(), CachingOptions = new CachingOptions() };

    private static ResultCacheBehavior ResultCache(HybridCache? shared = null, TimeWeightedOptions? timeWeighting = null) =>
        new() { Cache = shared ?? Cache(), CachingOptions = new CachingOptions(), TimeWeighting = timeWeighting };

    /// <summary>How many of the requests, sent in order, reached the search.</summary>
    private static async Task<int> SearchesAsync(IRetrievalBehavior sut, params (string Query, RetrievalOptions Options)[] requests)
    {
        var searches = 0;
        foreach (var (query, options) in requests)
        {
            await sut.HandleAsync(
                new RetrievalContext { Query = query, Options = options },
                TestContext.Current.CancellationToken,
                (_, _) =>
                {
                    searches++;
                    return ValueTask.FromResult<IReadOnlyList<SearchResult>>([]);
                });
        }

        return searches;
    }

    [Theory]
    [MemberData(nameof(SearchOptionNames))]
    public async Task EmbeddingCache_ARequestThatDiffersInOneOption_IsSearchedAgain(string option)
    {
        Assert.Equal(2, await SearchesAsync(EmbeddingCache(), ("q", new RetrievalOptions()), ("q", SearchVariants[option])));
    }

    [Theory]
    [MemberData(nameof(ResultOptionNames))]
    public async Task ResultCache_ARequestThatDiffersInOneOption_IsSearchedAgain(string option)
    {
        var changed = SearchVariants.TryGetValue(option, out var search) ? search : PipelineVariants[option];

        Assert.Equal(2, await SearchesAsync(ResultCache(), ("q", new RetrievalOptions()), ("q", changed)));
    }

    [Fact]
    public async Task ARequestWithTheSameOptions_IsAnsweredFromEitherCache()
    {
        foreach (var options in SearchVariants.Values)
        {
            Assert.Equal(1, await SearchesAsync(EmbeddingCache(), ("q", options), ("q", options with { })));
            Assert.Equal(1, await SearchesAsync(ResultCache(), ("q", options), ("q", options with { })));
        }
    }

    /// <summary>What two hosts on one distributed cache may have registered, each with another order as a result.</summary>
    private static readonly TimeWeightedOptions[] RankModes =
    [
        new() { Mode = TimeWeightingMode.Rank },
        new() { Mode = TimeWeightingMode.Rank, RankK = 30 },
        new() { Mode = TimeWeightingMode.Rank, DecayRate = 0.5 },
        new() { Mode = TimeWeightingMode.Rank, HalfLife = TimeSpan.FromDays(7) },
        new() { Mode = TimeWeightingMode.Rank, FallbackMetadataKeys = ["event_date"] },
        new() { Mode = TimeWeightingMode.Rank, FallbackMetadataKeys = ["event", "date"] },
    ];

    [Fact]
    public async Task HostsWithOtherRankWeighting_DoNotShareAResult()
    {
        var cache = Cache();
        var searches = 0;

        foreach (var registered in RankModes.Prepend<TimeWeightedOptions?>(null))
            searches += await SearchesAsync(ResultCache(cache, registered), ("q", new RetrievalOptions()), ("q", new RetrievalOptions()));

        Assert.Equal(RankModes.Length + 1, searches);
    }

    /// <remarks>Score mode runs outside the cache, and a call that opts out is not weighted at all.</remarks>
    [Fact]
    public async Task HostsWithoutRankWeightingForTheCall_ShareAResult()
    {
        var cache = Cache();
        var off = new RetrievalOptions { UseTimeWeighting = false, TimeWeightingHalfLife = TimeSpan.FromDays(7) };

        Assert.Equal(1, await SearchesAsync(ResultCache(cache), ("q", new RetrievalOptions()), ("q", off)));
        Assert.Equal(0, await SearchesAsync(ResultCache(cache, new TimeWeightedOptions { RankK = 30 }), ("q", new RetrievalOptions())));
        Assert.Equal(0, await SearchesAsync(ResultCache(cache, new TimeWeightedOptions { Mode = TimeWeightingMode.Rank }), ("q", off)));
    }

    /// <remarks>A specification is code, so no key can tell two of them apart.</remarks>
    [Fact]
    public async Task ARequestWithASpecificationFilter_SkipsBothCaches()
    {
        var filtered = new RetrievalOptions { Filter = new DocumentIdSpec(new DocumentId("d")) };

        Assert.Equal(3, await SearchesAsync(EmbeddingCache(), ("q", filtered), ("q", filtered), ("q", new RetrievalOptions())));
        Assert.Equal(3, await SearchesAsync(ResultCache(), ("q", filtered), ("q", filtered), ("q", new RetrievalOptions())));
    }

    /// <remarks>Values come from outside: one that spells out the separators must not pass for two pairs.</remarks>
    [Fact]
    public async Task AFilterValueThatLooksLikeAnotherPair_IsNotThatPair()
    {
        var one = new RetrievalOptions { MetadataFilter = Filter(("a", "1|b=0:2")) };
        var two = new RetrievalOptions { MetadataFilter = Filter(("a", "1"), ("b", "2")) };

        Assert.Equal(2, await SearchesAsync(EmbeddingCache(), ("q", one), ("q", two)));
        Assert.Equal(2, await SearchesAsync(ResultCache(), ("q", one), ("q", two)));
    }

    /// <remarks>The keyword half of a hybrid search uses the query, not the text HyDE embeds.</remarks>
    [Fact]
    public async Task AHybridRequest_WithTheSameHypothesisForAnotherQuery_IsSearchedAgain()
    {
        var options = new RetrievalOptions { UseHybridSearch = true, EmbeddingTextOverride = "hypothesis" };

        Assert.Equal(2, await SearchesAsync(EmbeddingCache(), ("first", options), ("second", options)));
    }

    /// <remarks>Self-query runs outside both caches and hands its rewritten query on as the text to embed.</remarks>
    [Fact]
    public async Task ARewrittenQuery_IsNotAnsweredFromTheOriginals_OrTheReverse()
    {
        var rewritten = new RetrievalOptions { EmbeddingTextOverride = "rewritten" };

        Assert.Equal(2, await SearchesAsync(ResultCache(), ("q", new RetrievalOptions()), ("q", rewritten), ("q", rewritten)));
        Assert.Equal(2, await SearchesAsync(EmbeddingCache(), ("q", new RetrievalOptions()), ("q", rewritten), ("q", rewritten)));
    }

    [Fact]
    public void EveryPublicOption_IsInAKeyOrExempt()
    {
        var options = typeof(RetrievalOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);

        Assert.Equal(
            options.Order(StringComparer.Ordinal),
            SearchVariants.Keys.Concat(PipelineVariants.Keys).Concat(Exempt).Order(StringComparer.Ordinal));
    }
}
