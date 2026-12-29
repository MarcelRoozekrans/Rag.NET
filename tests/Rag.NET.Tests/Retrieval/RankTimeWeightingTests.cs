using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
/// Time weighting by rank: it builds on the order it is given, chooses from more results than it
/// returns, and leaves the scores alone (#1105).
/// </summary>
public class RankTimeWeightingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan Forever = TimeSpan.FromDays(1_000_000);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Ranks the results by the given ids, best first, and counts what it was asked to score.</summary>
    private sealed class ScriptedReranker(string order) : IReranker
    {
        public int Scored { get; private set; }

        public Task<IReadOnlyList<RerankResult>> RerankAsync(
            string query, IReadOnlyList<SearchResult> results, CancellationToken cancellationToken = default)
        {
            Scored = results.Count;
            return Task.FromResult<IReadOnlyList<RerankResult>>(
            [
                .. results.Select(r => new RerankResult
                {
                    SearchResult = r,
                    RelevanceScore = -order.IndexOf(r.Chunk.DocumentId.Value, StringComparison.Ordinal),
                }),
            ]);
        }
    }

    private sealed class MessageLog : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add($"{logLevel}: {formatter(state, exception)}");
        public void Dispose() { }
    }

    /// <summary>
    /// A pipeline over documents "a", "b", "c"…, which the search ranks in that order. Each has the age
    /// given for it; one without an age has no date.
    /// </summary>
    private static async Task<ServiceProvider> HostAsync(
        TimeSpan?[] ages, Action<RagBuilder>? configure = null, IReranker? reranker = null, ILoggerProvider? log = null)
    {
        var store = new InMemoryVectorStore();
        await store.StoreAsync([.. ages.Select((age, i) => Embedded(i, age))], Ct);

        var services = new ServiceCollection();
        if (log is not null)
            services.AddLogging(b => b.AddProvider(log));
        services.AddSingleton<TimeProvider>(new FakeUtcTimeProvider(Now));
        services.AddSingleton<IVectorStore>(store);
        services.AddSingleton(Embedder());
        if (reranker is not null)
            services.AddSingleton(reranker);
        services.AddRagNet(b => configure?.Invoke(b));
        return services.BuildServiceProvider();
    }

    private static string Id(int index) => ((char)('a' + index)).ToString();

    private static float[] Vector(int index) => [MathF.Cos(index * 0.05f), MathF.Sin(index * 0.05f)];

    private static EmbeddedChunk Embedded(int index, TimeSpan? age) => new()
    {
        Chunk = Chunk(Id(index), age is { } a ? Now - a : null),
        Embedding = Vector(index),
    };

    private static TextChunk Chunk(string id, DateTimeOffset? date)
    {
        var chunk = new TextChunk { Text = id, DocumentId = new DocumentId(id), ChunkIndex = 0 };
        if (date is { } d)
            chunk.Metadata[ReservedMetadataKeys.UpdatedAt] = d.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        return chunk;
    }

    private static SearchResult Result(string id, DateTimeOffset? date) => new() { Chunk = Chunk(id, date), Score = 0.5 };

    private static IEmbeddingGenerator<string, Embedding<float>> Embedder()
    {
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => new GeneratedEmbeddings<Embedding<float>>(
                call.Arg<IEnumerable<string>>()
                    .Select(text => new Embedding<float>(text.Length == 1 && text[0] is >= 'a' and <= 'z'
                        ? Vector(text[0] - 'a')
                        : Vector(0)))
                    .ToList()));
        return embedder;
    }

    private static async Task<IReadOnlyList<SearchResult>> RetrieveAsync(IServiceProvider host, RetrievalOptions? options)
    {
        var result = await host.GetRequiredService<IRetriever>().RetrieveAsync("query", options, Ct);
        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.Error.ToString());
        return result.Value;
    }

    private static string Order(IEnumerable<SearchResult> results) =>
        string.Concat(results.Select(r => r.Chunk.DocumentId.Value));

    private static void Rank(RagBuilder b) => b.UseTimeWeighting(new TimeWeightedOptions { Mode = TimeWeightingMode.Rank });

    /// <summary>Runs the step alone over a fixed list.</summary>
    private static async Task<string> WeighAsync(
        TimeWeightedOptions? registered, RetrievalOptions options, DateTimeOffset now, params SearchResult[] results) =>
        Order(await new TimeWeightingBehavior { Registered = registered, Clock = new FakeUtcTimeProvider(now) }.HandleAsync(
            new RetrievalContext { Query = "q", Options = options }, Ct,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(results)));

    // ---- The acceptance criteria of #1105 ----

    [Theory]
    [InlineData(false, "edcba")]
    [InlineData(true, "abcde")] // MMR on relevance alone decides the order itself
    public async Task AVeryLongHalfLife_LeavesTheOrderItIsGiven(bool useMmr, string expected)
    {
        TimeSpan?[] ages = [Day, 200 * Day, null, 9 * Day, 3000 * Day];
        await using var host = await HostAsync(ages, reranker: new ScriptedReranker("edcba"));

        var results = await RetrieveAsync(host, new RetrievalOptions
        {
            UseMmr = useMmr, MmrLambda = 1f, TimeWeightingHalfLife = Forever,
        });

        Assert.Equal(expected, Order(results));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecentResultJustOutsideTopK_ComesIn(bool useMmr)
    {
        var options = new RetrievalOptions { TopK = 2, UseMmr = useMmr, MmrLambda = 1f };
        await using var host = await HostAsync([30 * Day, 30 * Day, TimeSpan.Zero, 30 * Day]);

        Assert.Equal("ab", Order(await RetrieveAsync(host, options)));
        Assert.Equal("ca", Order(await RetrieveAsync(host, options with { TimeWeightingHalfLife = 7 * Day })));
    }

    [Fact]
    public async Task ARecentResultTheRerankerPutsJustOutsideTopK_ComesIn()
    {
        await using var host = await HostAsync(
            [TimeSpan.Zero, 30 * Day, 30 * Day, 30 * Day], Rank, new ScriptedReranker("dcab"));

        Assert.Equal("ad", Order(await RetrieveAsync(host, new RetrievalOptions { TopK = 2 })));
    }

    /// <remarks>
    /// The dated results weigh 1 and almost 0, so the undated one weighs half: it passes the old result
    /// before it, and the fresh one after it passes it.
    /// </remarks>
    [Fact]
    public async Task AnUndatedResult_GetsTheMeanWeightOfTheDatedOnes()
    {
        var order = await WeighAsync(
            null, new RetrievalOptions { TimeWeightingHalfLife = Day }, Now,
            Result("old", Now - 100 * Day), Result("-undated-", null), Result("fresh", Now));

        Assert.Equal("fresh-undated-old", order);
    }

    [Fact]
    public async Task AnUndatedResult_AmongResultsOfOneAge_KeepsItsPlace()
    {
        var date = Now - 50 * Day;

        Assert.Equal("abc", await WeighAsync(
            null, new RetrievalOptions { TimeWeightingHalfLife = Day }, Now,
            Result("a", date), Result("b", null), Result("c", date)));
    }

    // ---- Ages ----

    /// <remarks>
    /// Counted from now, every one of these decays to zero. Counted from the newest, the last two still
    /// differ by more than a double can hold as a factor.
    /// </remarks>
    [Fact]
    public async Task APoolOfOnlyOldDocuments_StillPutsTheNewerOnesFirst()
    {
        await using var host = await HostAsync([7300 * Day, 5475 * Day, 3650 * Day], Rank);

        Assert.Equal("cba", Order(await RetrieveAsync(host, null)));
    }

    [Fact]
    public async Task APoolWithoutDates_KeepsItsOrder_AndIsCutToTopK()
    {
        await using var host = await HostAsync([null, null, null, null], Rank, new ScriptedReranker("dbca"));

        Assert.Equal("dbc", Order(await RetrieveAsync(host, new RetrievalOptions { TopK = 3 })));
    }

    [Fact]
    public async Task AFutureDate_CountsAsNow()
    {
        Assert.Equal("ab", await WeighAsync(
            null, new RetrievalOptions { TimeWeightingHalfLife = Day }, Now,
            Result("a", Now), Result("b", Now + 5000 * Day)));
    }

    /// <remarks>
    /// Without a future date the order does not depend on the time of the query. With one it can, until
    /// that date passes: amendment 4 of the design.
    /// </remarks>
    [Fact]
    public async Task TheTimeOfTheQuery_MattersOnlyWhileThePoolHoldsAFutureDate()
    {
        var options = new RetrievalOptions { TimeWeightingHalfLife = 10 * Day };
        SearchResult[] past = [Result("a", Now - 3 * Day), Result("-", null), Result("b", Now)];
        SearchResult[] future = [Result("a", Now), Result("-", null), Result("b", Now + 100 * Day)];

        Assert.Equal(await WeighAsync(null, options, Now, past), await WeighAsync(null, options, Now + 90 * Day, past));
        Assert.Equal("a-b", await WeighAsync(null, options, Now, future));
        Assert.Equal("b-a", await WeighAsync(null, options, Now + 90 * Day, future));
        Assert.Equal("b-a", await WeighAsync(null, options, Now + 900 * Day, future));
    }

    [Fact]
    public async Task TheRegisteredFallbackKeys_AlsoApplyToAPerCallHalfLife()
    {
        var dated = Result("b", null);
        dated.Chunk.Metadata["event_date"] = Now;
        var options = new RetrievalOptions { TimeWeightingHalfLife = Day };
        SearchResult[] pool = [Result("a", Now - 100 * Day), dated];

        // Undated, "b" gets the weight of the only dated result.
        Assert.Equal("ab", await WeighAsync(null, options, Now, pool));
        Assert.Equal("ba", await WeighAsync(new TimeWeightedOptions { FallbackMetadataKeys = ["event_date"] }, options, Now, pool));
    }

    // ---- Weights ----

    /// <remarks>
    /// Fresh results at ranks 2 to 14 behind a first one of exactly one half-life: it ends at rank
    /// RankK + 2, or before the fresh result it ties with there.
    /// </remarks>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(10, 10)]
    public async Task OneHalfLife_MovesTheFirstResultDownByAboutRankK(int rankK, int passed)
    {
        SearchResult[] pool = [Result("X", Now - 10 * Day), .. Enumerable.Range(0, 13).Select(i => Result(Id(i), Now))];

        var order = await WeighAsync(
            new TimeWeightedOptions { Mode = TimeWeightingMode.Rank, HalfLife = 10 * Day, RankK = rankK },
            new RetrievalOptions { TopK = 14 }, Now, pool);

        // A fresh result at rank r passes it when 1/(K+r) > 0.5/(K+1), so while r < K + 2.
        Assert.InRange(order.IndexOf('X', StringComparison.Ordinal), passed, passed + 1);
    }

    [Fact]
    public async Task ADecayRateOfZero_KeepsTheOrder()
    {
        await using var host = await HostAsync(
            [100 * Day, TimeSpan.Zero, null],
            b => b.UseTimeWeighting(new TimeWeightedOptions { Mode = TimeWeightingMode.Rank, DecayRate = 0 }));

        Assert.Equal("abc", Order(await RetrieveAsync(host, null)));
    }

    [Fact]
    public async Task RankMode_ChangesNeitherScore()
    {
        await using var plain = await HostAsync([30 * Day, TimeSpan.Zero], reranker: new ScriptedReranker("ab"));
        await using var weighted = await HostAsync([30 * Day, TimeSpan.Zero], Rank, new ScriptedReranker("ab"));

        var before = await RetrieveAsync(plain, null);
        var after = await RetrieveAsync(weighted, null);

        Assert.Equal("ab", Order(before));
        Assert.Equal("ba", Order(after));
        Assert.Equal(before.Select(r => (r.Score, r.RelevanceScore)), after.Reverse().Select(r => (r.Score, r.RelevanceScore)));
    }

    // ---- The pool ----

    /// <remarks>Reranking costs a model call per candidate or per batch, so time weighting must not add any.</remarks>
    [Theory]
    [InlineData(false, false, null, null, 6)]
    [InlineData(false, false, 9, null, 9)]
    [InlineData(false, false, 1, null, 1)]
    [InlineData(false, true, null, null, 18)]
    [InlineData(false, true, 9, null, 9)]
    [InlineData(true, false, null, null, 18)]
    [InlineData(true, false, 9, 4, 9)]
    [InlineData(true, false, null, 4, 12)]
    [InlineData(true, true, null, 2, 18)]
    public async Task TheReranker_ScoresAsManyCandidatesAsWithoutTimeWeighting(
        bool useMmr, bool useParents, int? candidateCount, int? mmrCandidateCount, int expected)
    {
        var reranker = new ScriptedReranker("abcdefghijklmnopqrstuvwxyz");
        await using var host = await HostAsync(
            [.. Enumerable.Repeat<TimeSpan?>(Day, 24)],
            b =>
            {
                if (useParents)
                    b.UseParentDocumentRetrieval();
            },
            reranker);
        var options = new RetrievalOptions
        {
            TopK = 2, UseMmr = useMmr, CandidateCount = candidateCount, MmrCandidateCount = mmrCandidateCount,
        };

        await RetrieveAsync(host, options);
        Assert.Equal(expected, reranker.Scored);

        var results = await RetrieveAsync(host, options with { TimeWeightingHalfLife = Day });
        Assert.Equal(expected, reranker.Scored);
        Assert.Equal(Math.Min(2, candidateCount ?? 2), results.Count);
    }

    [Theory]
    [InlineData(5, null, false, 15)]
    [InlineData(5, 8, false, 8)]
    [InlineData(5, 2, false, 5)]
    [InlineData(5, null, true, 15)]
    [InlineData(int.MaxValue, null, false, int.MaxValue)]
    public async Task TheStep_AsksForItsPool_AndTurnsItselfOff(int topK, int? count, bool useMmr, int expected)
    {
        RetrievalOptions? inner = null;
        await new TimeWeightingBehavior().HandleAsync(
            new RetrievalContext
            {
                Query = "q",
                Options = new RetrievalOptions
                {
                    TopK = topK, UseMmr = useMmr, TimeWeightingHalfLife = Day,
                    CandidateCount = useMmr ? null : count,
                    MmrCandidateCount = useMmr ? count : null,
                },
            },
            Ct,
            (ctx, _) =>
            {
                inner = ctx.Options;
                return ValueTask.FromResult<IReadOnlyList<SearchResult>>([]);
            });

        Assert.Equal(expected, inner!.TopK);
        Assert.False(inner.UseTimeWeighting);
        Assert.Null(inner.TimeWeightingHalfLife);
    }

    // ---- When it runs ----

    [Theory]
    [InlineData(null)]
    [InlineData(TimeWeightingMode.Score)]
    public async Task WithoutRankMode_TheStepPassesTheCallThroughUnchanged(TimeWeightingMode? mode)
    {
        var context = new RetrievalContext { Query = "q", Options = new RetrievalOptions() };
        IReadOnlyList<SearchResult> results = [Result("a", Now - 100 * Day), Result("b", Now)];

        foreach (var registered in (TimeWeightedOptions?[])[null, new() { Mode = mode }])
        {
            var returned = await new TimeWeightingBehavior { Registered = registered }.HandleAsync(context, Ct, (ctx, _) =>
            {
                Assert.Same(context, ctx);
                return ValueTask.FromResult(results);
            });

            Assert.Same(results, returned);
        }
    }

    [Fact]
    public async Task TheDefaultMode_IsStillScore()
    {
        await using var host = await HostAsync([30 * Day, TimeSpan.Zero], b => b.UseTimeWeighting());

        var results = await RetrieveAsync(host, null);

        Assert.Equal("ba", Order(results));
        Assert.True(results[1].Score < 0.01, $"The old result kept its score, {results[1].Score}.");
    }

    [Fact]
    public async Task APerCallHalfLife_ReplacesARegisteredScoreMode()
    {
        await using var host = await HostAsync([30 * Day, TimeSpan.Zero], b => b.UseTimeWeighting());

        var results = await RetrieveAsync(host, new RetrievalOptions { TimeWeightingHalfLife = Forever });

        // Had Score mode run as well, "a" would have decayed and "b" would be first.
        Assert.Equal("ab", Order(results));
        Assert.All(results, r => Assert.True(r.Score > 0.9));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TimeWeightingMode.Score)]
    [InlineData(TimeWeightingMode.Rank)]
    public async Task UseTimeWeightingFalse_TurnsEverythingOff(TimeWeightingMode? mode)
    {
        await using var host = await HostAsync(
            [30 * Day, TimeSpan.Zero], b => b.UseTimeWeighting(new TimeWeightedOptions { Mode = mode }));

        var results = await RetrieveAsync(host, new RetrievalOptions { UseTimeWeighting = false, TimeWeightingHalfLife = Day });

        Assert.Equal("ab", Order(results));
        Assert.All(results, r => Assert.True(r.Score > 0.9));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AHalfLifeThatIsNotPositive_IsRefusedPerCall(int ticks)
    {
        await using var host = await HostAsync([Day], b => b.UseTimeWeighting());

        var result = await host.GetRequiredService<IRetriever>().RetrieveAsync(
            "q", new RetrievalOptions { TimeWeightingHalfLife = TimeSpan.FromTicks(ticks) }, Ct);

        var error = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Equal(nameof(RetrievalOptions.TimeWeightingHalfLife), Assert.Single(error.Failures).PropertyName);
    }

    [Fact]
    public async Task TheShortestHalfLife_StillGivesAnOrder()
    {
        await using var host = await HostAsync([3 * Day, 2 * Day, null, Day]);

        Assert.Equal("dcba", Order(await RetrieveAsync(host, new RetrievalOptions { TimeWeightingHalfLife = TimeSpan.FromTicks(1) })));
    }

    // ---- The log line ----

    [Theory]
    [InlineData(null, 1)]
    [InlineData(TimeWeightingMode.Score, 0)]
    [InlineData(TimeWeightingMode.Rank, 0)]
    public async Task AnUnsetMode_IsLoggedOnce(TimeWeightingMode? mode, int lines)
    {
        var log = new MessageLog();
        await using var host = await HostAsync(
            [Day], b => b.UseTimeWeighting(new TimeWeightedOptions { Mode = mode }), log: log);

        await RetrieveAsync(host, null);
        await RetrieveAsync(host, null);

        var logged = log.Messages.Where(m => m.Contains("TimeWeightedOptions.Mode", StringComparison.Ordinal)).ToList();
        Assert.Equal(lines, logged.Count);
        Assert.All(logged, m => Assert.StartsWith("Information: ", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADateThatDoesNotParse_IsLogged_AndCountsAsNoDate()
    {
        var log = new MessageLog();
        var broken = Result("b", null);
        broken.Chunk.Metadata[ReservedMetadataKeys.UpdatedAt] = "last week";
        SearchResult[] pool = [Result("a", Now), broken];

        var results = await new TimeWeightingBehavior().HandleAsync(
            new RetrievalContext { Query = "q", Options = new RetrievalOptions { TimeWeightingHalfLife = Day }, Logger = log },
            Ct, (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(pool));

        Assert.Equal("ab", Order(results));
        Assert.Contains("last week", Assert.Single(log.Messages.Distinct(StringComparer.Ordinal)), StringComparison.Ordinal);
    }

    // ---- Caches ----

    [Fact]
    public async Task ACachedAnswer_IsNotReusedForAnotherHalfLife()
    {
        await using var host = await HostAsync([10 * Day, TimeSpan.Zero], b => b.UseCaching());
        var weighted = new RetrievalOptions { TimeWeightingHalfLife = Day };

        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Equal("ab", Order(await RetrieveAsync(host, new RetrievalOptions())));
            Assert.Equal("ba", Order(await RetrieveAsync(host, weighted)));
            Assert.Equal("ab", Order(await RetrieveAsync(host, weighted with { TimeWeightingHalfLife = Forever })));
        }
    }
}
