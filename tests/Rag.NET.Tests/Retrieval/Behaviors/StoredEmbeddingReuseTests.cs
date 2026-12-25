using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.Tests.Retrieval.Behaviors;

/// <summary>
/// MMR and the redundancy filter compare candidates by the vectors the store already holds, through
/// <see cref="IChunkEmbeddingLookup"/>, and embed only what the store cannot answer for.
/// </summary>
public class StoredEmbeddingReuseTests
{
    private const string Query = "the query";

    // The vectors the store holds. The embedder below returns the same ones, so a selection made
    // from stored vectors must equal one made by embedding.
    private static readonly Dictionary<string, float[]> Vectors = new(StringComparer.Ordinal)
    {
        [Query] = [1f, 0f, 0f],
        ["alpha"] = [0.9f, 0.1f, 0f],
        ["alpha copy"] = [0.9f, 0.1f, 0.001f],
        ["beta"] = [0.6f, 0f, 0.8f],
        ["parent text"] = [0f, 1f, 0f],
    };

    private static readonly string[] Texts = ["alpha", "alpha copy", "beta"];

    private static PurposeRecordingEmbeddingGenerator Embedder() => new() { VectorFor = text => Vectors[text] };

    private static TextChunk Chunk(string text, int index) =>
        new() { Text = text, DocumentId = new DocumentId("doc"), ChunkIndex = index };

    private static SearchResult[] Results() =>
        [.. Texts.Select((text, i) => new SearchResult { Chunk = Chunk(text, i), Score = 0.9 - (i * 0.1) })];

    private static async Task<InMemoryVectorStore> StoreAsync(params string[] texts)
    {
        var store = new InMemoryVectorStore();
        await store.StoreAsync(
            [.. texts.Select(text => new EmbeddedChunk
            {
                Chunk = Chunk(text, Array.IndexOf(Texts, text)),
                Embedding = Vectors[text],
            })],
            TestContext.Current.CancellationToken);
        return store;
    }

    private static RetrievalContext Ctx(RetrievalOptions options) =>
        new() { Query = Query, Options = options, Logger = NullLogger.Instance };

    private static async Task<string[]> MmrAsync(
        PurposeRecordingEmbeddingGenerator embedder, IVectorStore? store, SearchResult[] results, bool hooked = false)
    {
        var sut = new MmrBehavior
        {
            Embedder = embedder,
            VectorStore = store,
            EmbeddingPurposeOptions = hooked ? PurposeHooks.Options() : null,
        };
        var selected = await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseMmr = true, TopK = 2, MmrLambda = 0.5f }),
            TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(results));
        return [.. selected.Select(r => r.Chunk.Text)];
    }

    private static async Task<string[]> FilterAsync(
        PurposeRecordingEmbeddingGenerator embedder, IVectorStore? store, SearchResult[] results)
    {
        var sut = new RedundancyFilterBehavior { Embedder = embedder, VectorStore = store };
        var kept = await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseRedundancyFilter = true }),
            TestContext.Current.CancellationToken,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(results));
        return [.. kept.Select(r => r.Chunk.Text)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mmr_EmbedsOnlyTheQuery_WhenTheStoreHoldsEveryCandidate(bool hooked)
    {
        using var store = await StoreAsync(Texts);
        var embedder = Embedder();

        var selected = await MmrAsync(embedder, store, Results(), hooked);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal([Query], call.Inputs);
        Assert.Same(hooked ? PurposeHooks.Query : null, call.Options);
        Assert.Equal(await MmrAsync(Embedder(), store: null, Results()), selected);
        Assert.Equal(["alpha", "beta"], selected);
    }

    [Fact]
    public async Task RedundancyFilter_EmbedsNothing_WhenTheStoreHoldsEveryResult()
    {
        using var store = await StoreAsync(Texts);
        var embedder = Embedder();

        var kept = await FilterAsync(embedder, store, Results());

        Assert.Empty(embedder.Calls);
        Assert.Equal(["alpha", "beta"], kept);
    }

    [Fact]
    public async Task AChunkTheStoreDoesNotHold_IsEmbedded_AndTheOthersAreNot()
    {
        using var store = await StoreAsync("alpha", "beta");
        var mmr = Embedder();
        var filter = Embedder();

        Assert.Equal(["alpha", "beta"], await MmrAsync(mmr, store, Results()));
        Assert.Equal(["alpha", "beta"], await FilterAsync(filter, store, Results()));

        Assert.Equal([Query, "alpha copy"], Assert.Single(mmr.Calls).Inputs);
        Assert.Equal(["alpha copy"], Assert.Single(filter.Calls).Inputs);
    }

    [Fact]
    public async Task WithAHook_TheMissingChunksEmbedAsDocument()
    {
        using var store = await StoreAsync("alpha", "beta");
        var embedder = Embedder();

        await MmrAsync(embedder, store, Results(), hooked: true);

        Assert.Equal([PurposeHooks.Query, PurposeHooks.Document], embedder.Calls.Select(c => c.Options));
        Assert.Equal(["alpha copy"], embedder.Calls[1].Inputs);
    }

    /// <summary>
    /// Parent-document retrieval replaces a result's text and keeps the child's key, and a guard may
    /// rewrite text the same way. The stored vector describes the old text, so it must not be used.
    /// </summary>
    [Fact]
    public async Task AResultWhoseTextWasRewritten_IsEmbeddedFromTheTextInHand()
    {
        using var store = await StoreAsync(Texts);
        var results = Results();
        results[1] = results[1] with { Chunk = results[1].Chunk with { Text = "parent text" } };
        var embedder = Embedder();

        var kept = await FilterAsync(embedder, store, results);

        Assert.Equal(["parent text"], Assert.Single(embedder.Calls).Inputs);
        Assert.Equal(["alpha", "parent text", "beta"], kept);
    }

    /// <summary>
    /// Vectors of another width come from another model. Cosine similarity across widths is zero
    /// here, which would read as "nothing is alike", so everything is embedded instead.
    /// </summary>
    [Fact]
    public async Task StoredVectorsOfAnotherWidth_AreNotMixedWithNewOnes()
    {
        using var store = new InMemoryVectorStore();
        await store.StoreAsync(
            [.. Texts.Select((text, i) => new EmbeddedChunk { Chunk = Chunk(text, i), Embedding = new[] { 1f, i } })],
            TestContext.Current.CancellationToken);
        var embedder = Embedder();

        Assert.Equal(["alpha", "beta"], await MmrAsync(embedder, store, Results()));
        Assert.Equal(Texts, embedder.Calls[^1].Inputs);
    }

    [Fact]
    public async Task AFailingLookup_FallsBackToEmbedding()
    {
        var embedder = Embedder();

        Assert.Equal(["alpha", "beta"], await MmrAsync(embedder, new LookupStub { Fails = true }, Results()));

        Assert.Equal([Query, .. Texts], Assert.Single(embedder.Calls).Inputs);
    }

    [Fact]
    public async Task ADecoratorWhoseInnerStoreCannotLookUp_IsNotAsked()
    {
        var embedder = Embedder();
        var store = new LookupStub { SupportsChunkEmbeddingLookup = false };

        Assert.Equal(["alpha", "beta"], await FilterAsync(embedder, store, Results()));

        Assert.Equal(0, store.Lookups);
        Assert.Equal(Texts, Assert.Single(embedder.Calls).Inputs);
    }

    [Fact]
    public async Task ACancelledLookup_CancelsTheQuery()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var store = await StoreAsync(Texts);
        var sut = new RedundancyFilterBehavior { Embedder = Embedder(), VectorStore = store };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sut.HandleAsync(
            Ctx(new RetrievalOptions { UseRedundancyFilter = true }), cts.Token,
            (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(Results())));
    }

    /// <summary>The registered store reaches both steps without anything being configured.</summary>
    [Fact]
    public async Task ARegisteredPipeline_EmbedsNoCandidate()
    {
        using var store = await StoreAsync(Texts);
        var embedder = Embedder();
        var services = new ServiceCollection();
        services.AddSingleton<IVectorStore>(store);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder);
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();

        var results = await provider.GetRequiredService<IRagPipeline>().RetrieveAsync(
            Query,
            new RetrievalOptions
            {
                TopK = 2,
                UseMmr = true,
                UseRedundancyFilter = true,
                UseHyde = false,
                UseMultiQuery = false,
            },
            TestContext.Current.CancellationToken);

        Assert.True(results.IsSuccess);
        Assert.Equal(["alpha", "beta"], results.Value.Select(r => r.Chunk.Text), StringComparer.Ordinal);
        Assert.All(embedder.Calls, call => Assert.Equal([Query], call.Inputs));
    }

    private sealed class LookupStub : IVectorStore, IChunkEmbeddingLookup
    {
        public bool Fails { get; init; }

        public bool SupportsChunkEmbeddingLookup { get; init; } = true;

        public int Lookups { get; private set; }

        public Task<IReadOnlyList<EmbeddedChunk>> GetEmbeddedChunksAsync(
            IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
        {
            Lookups++;
            return Fails
                ? throw new InvalidOperationException("the store is unreachable")
                : Task.FromResult<IReadOnlyList<EmbeddedChunk>>([]);
        }

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
