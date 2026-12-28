using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.Tests.Retrieval.Behaviors;

/// <summary><see cref="RetrievalOptions.MaxResultsPerDocument"/>, alone and in the default pipeline.</summary>
public class DocumentCapBehaviorTests
{
    /// <summary>Results named "document:chunk", best first.</summary>
    private static SearchResult[] Ranked(params string[] names) =>
        [.. names.Select((name, i) => new SearchResult { Chunk = Chunk(name), Score = 1.0 - (i * 0.01) })];

    private static TextChunk Chunk(string name)
    {
        var parts = name.Split(':');
        return new TextChunk
        {
            Text = name,
            DocumentId = new DocumentId(parts[0]),
            ChunkIndex = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private static async Task<(string[] Names, RetrievalOptions Inner)> RunAsync(
        RetrievalOptions options, params string[] ranked)
    {
        RetrievalOptions? inner = null;
        var results = await new DocumentCapBehavior().HandleAsync(
            new RetrievalContext { Query = "q", Options = options },
            TestContext.Current.CancellationToken,
            (ctx, _) =>
            {
                inner = ctx.Options;
                return ValueTask.FromResult<IReadOnlyList<SearchResult>>(Ranked(ranked));
            });
        return ([.. results.Select(r => r.Chunk.Text)], inner!);
    }

    [Fact]
    public async Task Unset_AsksForNothingExtraAndChangesNothing()
    {
        var options = new RetrievalOptions { TopK = 2 };

        var (names, inner) = await RunAsync(options, "a:0", "a:1", "a:2");

        Assert.Same(options, inner);
        Assert.Equal(["a:0", "a:1", "a:2"], names);
    }

    [Theory]
    [InlineData(1, new[] { "a:0", "b:0", "c:0" })]
    [InlineData(2, new[] { "a:0", "a:1", "b:0" })]
    public async Task KeepsTheBestOfEachDocument_InRankOrder(int max, string[] expected)
    {
        var (names, _) = await RunAsync(
            new RetrievalOptions { TopK = 3, MaxResultsPerDocument = max },
            "a:0", "a:1", "a:2", "b:0", "b:1", "c:0");

        Assert.Equal(expected, names);
    }

    /// <summary>
    /// Too few documents to fill TopK: the best results that were left out take the open places, and
    /// the whole answer stays in rank order.
    /// </summary>
    [Fact]
    public async Task FillsUpFromTheResultsLeftOut_WhenThereAreTooFewDocuments()
    {
        var (names, _) = await RunAsync(
            new RetrievalOptions { TopK = 4, MaxResultsPerDocument = 1 },
            "a:0", "a:1", "a:2", "b:0", "b:1");

        Assert.Equal(["a:0", "a:1", "a:2", "b:0"], names);
    }

    /// <summary>
    /// The step inside takes its own multiple of TopK. Raising TopK alone would make the reranker
    /// score nine times TopK, so the pool is what that step fetches without a cap.
    /// </summary>
    [Theory]
    [InlineData(null, 15)]
    [InlineData(20, 20)]
    [InlineData(3, 5)]
    public async Task WithoutMmr_ThePoolIsTheRerankersCandidateCount(int? candidateCount, int expectedPool)
    {
        var (_, inner) = await RunAsync(
            new RetrievalOptions { TopK = 5, MaxResultsPerDocument = 1, CandidateCount = candidateCount }, "a:0");

        Assert.Equal(expectedPool, inner.TopK);
        Assert.Equal(expectedPool, inner.CandidateCount);
        Assert.Null(inner.MaxResultsPerDocument);
    }

    [Theory]
    [InlineData(null, 15)]
    [InlineData(20, 20)]
    [InlineData(3, 5)]
    public async Task WithMmr_ThePoolIsMmrsCandidateCount(int? mmrCandidateCount, int expectedPool)
    {
        var (_, inner) = await RunAsync(
            new RetrievalOptions
            {
                TopK = 5,
                MaxResultsPerDocument = 1,
                UseMmr = true,
                MmrCandidateCount = mmrCandidateCount,
                CandidateCount = 60,
            },
            "a:0");

        Assert.Equal(expectedPool, inner.TopK);
        Assert.Equal(expectedPool, inner.MmrCandidateCount);
        Assert.Equal(60, inner.CandidateCount);
    }

    /// <summary>
    /// The cap has the last word over the steps that re-select, and costs none of them more: the
    /// reranker scores as many candidates with it as without.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InTheDefaultPipeline_CapsWhatTheRerankerAndMmrSelected(bool useMmr)
    {
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
            [.. Enumerable.Range(0, 60).Select(i => new EmbeddedChunk
            {
                Chunk = Chunk($"{(i < 6 ? "big" : $"doc{i}")}:{i}"),
                Embedding = new[] { 1f, i * 0.01f, 0f },
            })],
            TestContext.Current.CancellationToken);
        var reranker = new CountingReranker();
        var services = new ServiceCollection();
        services.AddSingleton<IVectorStore>(store);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            new PurposeRecordingEmbeddingGenerator { VectorFor = _ => [1f, 0f, 0f] });
        services.AddSingleton<IReranker>(reranker);
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();
        var options = new RetrievalOptions { TopK = 4, UseMmr = useMmr, MmrLambda = 1f };
        var pipeline = provider.GetRequiredService<IRagPipeline>();

        var without = await pipeline.RetrieveAsync("q", options, TestContext.Current.CancellationToken);
        var with = await pipeline.RetrieveAsync(
            "q", options with { MaxResultsPerDocument = 1 }, TestContext.Current.CancellationToken);

        Assert.Equal(["big:0", "big:1", "big:2", "big:3"], without.Value.Select(r => r.Chunk.Text), StringComparer.Ordinal);
        Assert.Equal(["big:0", "doc6:6", "doc7:7", "doc8:8"], with.Value.Select(r => r.Chunk.Text), StringComparer.Ordinal);
        Assert.Equal(2, reranker.Counts.Count);
        Assert.Equal(reranker.Counts[0], reranker.Counts[1]);
    }

    /// <summary>Scores by chunk index, lowest first, and records how many candidates it was given.</summary>
    private sealed class CountingReranker : IReranker
    {
        public List<int> Counts { get; } = [];

        public Task<IReadOnlyList<RerankResult>> RerankAsync(
            string query, IReadOnlyList<SearchResult> candidates, CancellationToken cancellationToken = default)
        {
            Counts.Add(candidates.Count);
            return Task.FromResult<IReadOnlyList<RerankResult>>(
                [.. candidates.Select(c => new RerankResult { SearchResult = c, RelevanceScore = -c.Chunk.ChunkIndex })]);
        }
    }
}
