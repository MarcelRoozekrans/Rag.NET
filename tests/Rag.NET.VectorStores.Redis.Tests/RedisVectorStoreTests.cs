using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Rag.NET.VectorStores.Redis;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace Rag.NET.VectorStores.Redis.Tests;

/// <summary>
/// The Redis store against real RediSearch, not a mock — the store's whole surface is what the
/// module does with a query, so a faked client would assert this repository's idea of RediSearch
/// rather than RediSearch.
/// <para>
/// The image is <c>redis/redis-stack-server</c> rather than plain <c>redis</c>, because vector
/// search lives in the RediSearch module and plain Redis answers <c>FT.CREATE</c> with an unknown
/// command.
/// </para>
/// </summary>
public sealed class RedisVectorStoreTests : IAsyncLifetime
{
    private const int Dimensions = 4;

    private readonly RedisContainer _container =
        new RedisBuilder(ContainerImages.For("redis/redis-stack-server")).Build();

    private RedisVectorStore _store = null!;
    private IConnectionMultiplexer _connection = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _connection = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString());
        _store = new RedisVectorStore(_connection, "test-idx", Dimensions);
        await _store.InitializeAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _store.Dispose();
        await _connection.DisposeAsync();
        await _container.DisposeAsync();
    }

    [Fact]
    public async Task SearchAsync_EmitsARetrievalSpanInsideTheSearchSpan()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync([Chunk("doc-a", 0, "alpha", [1f, 0f, 0f, 0f])], ct);
        using var recorder = new SpanRecorder();

        await _store.SearchAsync(new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 1 }, ct);

        Assert.Collection(
            recorder.Spans,
            retrieval =>
            {
                Assert.Equal("retrieval test-idx", retrieval.DisplayName);
                Assert.Equal("test-idx", retrieval.GetTagItem("gen_ai.data_source.id"));
            },
            search =>
            {
                Assert.Equal("ragnet.vectorstore.search", search.DisplayName);
                Assert.Equal(nameof(RedisVectorStore), search.GetTagItem("ragnet.vector.store"));
                Assert.Equal(1, search.GetTagItem("ragnet.result.count"));
            });
    }

    [Fact]
    public async Task SearchAsync_RanksTheNearestChunkFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync(
            [
                Chunk("doc-a", 0, "alpha", [1f, 0f, 0f, 0f]),
                Chunk("doc-b", 0, "beta", [0f, 1f, 0f, 0f]),
            ],
            ct);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 2 }, ct);

        Assert.Equal(2, results.Count);
        Assert.Equal("doc-a", results[0].Chunk.DocumentId.Value);
        Assert.Equal("alpha", results[0].Chunk.Text);
    }

    /// <summary>
    /// The score is a <b>similarity</b>, not the cosine distance RediSearch returns.
    /// <para>
    /// <c>vector_score</c> is a distance in [0, 2] where 0 is identical — the opposite direction
    /// from every score in this library. Publishing it unconverted would invert every ranking and
    /// silently break <c>MinScore</c>, which issue #86 named as the likeliest defect here. An
    /// exact-match query must therefore score ~1, not ~0.
    /// </para>
    /// </summary>
    [Fact]
    public async Task SearchAsync_ScoresAnExactMatchNearOne_NotNearZero()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync([Chunk("doc-a", 0, "alpha", [1f, 0f, 0f, 0f])], ct);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 1 }, ct);

        Assert.Equal(1.0, Assert.Single(results).Score, precision: 3);
    }

    /// <summary>
    /// <c>MinScore</c> filters on the converted similarity, so a threshold means what it means
    /// everywhere else in the library.
    /// </summary>
    [Fact]
    public async Task SearchAsync_MinScore_ExcludesTheDistantChunk()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync(
            [
                Chunk("doc-a", 0, "alpha", [1f, 0f, 0f, 0f]),
                Chunk("doc-b", 0, "beta", [0f, 1f, 0f, 0f]),   // orthogonal: similarity ~0
            ],
            ct);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f },
            new SearchOptions { TopK = 10, MinScore = 0.5 },
            ct);

        Assert.Equal("doc-a", Assert.Single(results).Chunk.DocumentId.Value);
    }

    [Fact]
    public async Task DeleteByDocumentIdAsync_RemovesEveryChunkOfThatDocumentOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync(
            [
                Chunk("doc-a", 0, "alpha one", [1f, 0f, 0f, 0f]),
                Chunk("doc-a", 1, "alpha two", [0.9f, 0.1f, 0f, 0f]),
                Chunk("doc-b", 0, "beta", [0f, 1f, 0f, 0f]),
            ],
            ct);

        await _store.DeleteByDocumentIdAsync("doc-a", ct);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 10 }, ct);

        Assert.Equal("doc-b", Assert.Single(results).Chunk.DocumentId.Value);
    }

    [Fact]
    public async Task StoreAsync_ReStoringTheSameChunk_ReplacesRatherThanDuplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync([Chunk("doc-a", 0, "first", [1f, 0f, 0f, 0f])], ct);
        await _store.StoreAsync([Chunk("doc-a", 0, "second", [1f, 0f, 0f, 0f])], ct);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 10 }, ct);

        Assert.Equal("second", Assert.Single(results).Chunk.Text);
    }

    /// <summary>
    /// Initialising twice must not throw, because a store pointed at an already-provisioned index
    /// is the normal case on every restart — and re-creating the index would discard its vectors.
    /// </summary>
    [Fact]
    public async Task InitializeAsync_IsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.InitializeAsync(ct);
        await _store.InitializeAsync(ct);

        Assert.True(await _store.CollectionExistsAsync("test-idx", ct));
    }

    /// <summary>
    /// Search returns the same metadata the keyed lookup does. The two paths read different shapes
    /// — a projected document against a whole hash — so they can diverge, which is why 6.2.25
    /// pulled Qdrant's mapping into one place and why this is asserted rather than assumed.
    /// </summary>
    [Fact]
    public async Task SearchAsync_ReturnsTheStoredMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.StoreAsync(
            [
                new EmbeddedChunk
                {
                    Chunk = new TextChunk
                    {
                        DocumentId = new DocumentId("doc-a"),
                        ChunkIndex = 0,
                        Text = "alpha",
                        Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
                        {
                            ["tenant"] = "acme",
                            ["page"] = 7,
                        },
                    },
                    Embedding = new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]),
                },
            ],
            ct);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 1 }, ct);

        var only = Assert.Single(results);
        Assert.Equal((MetadataValue)"acme", only.Chunk.Metadata["tenant"]);
        Assert.Equal(7d, only.Chunk.Metadata["page"].NumberValue);
    }

    /// <summary>
    /// The search path's sibling to <c>RedisChunkLookupTests.AHashWithNoMetadataFieldReadsAs...</c>:
    /// a hash written before this store persisted metadata has no <c>metadata</c> field, and that
    /// must read as empty here too.
    /// </summary>
    /// <remarks>
    /// The keyed lookup reads a <c>HashEntry[]</c> and finds the field simply absent. Search reads
    /// through NRedisStack's <see cref="NRedisStack.Search.Document"/> indexer instead, which
    /// returns <c>default(RedisValue)</c> for a field the document does not carry — a different
    /// mechanism reaching the same <c>DecodeMetadata</c> call, and nothing else pinned it before.
    /// </remarks>
    [Fact]
    public async Task SearchAsync_ALegacyHashWithNoMetadataFieldReadsAsEmptyMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var database = _connection.GetDatabase();
        await database.HashSetAsync(
            "test-idx:doc-legacy:0",
            [
                new HashEntry("document_id", "doc-legacy"),
                new HashEntry("chunk_index", 0),
                new HashEntry("text", "written by an older version"),
                new HashEntry("embedding", RedisVectorStore.ToBytes(new float[] { 1f, 0f, 0f, 0f })),
            ]);

        var results = await _store.SearchAsync(
            new[] { 1f, 0f, 0f, 0f }, new SearchOptions { TopK = 1 }, ct);

        var only = Assert.Single(results);
        Assert.Equal("doc-legacy", only.Chunk.DocumentId.Value);
        Assert.Empty(only.Chunk.Metadata);
    }

    [Fact]
    public async Task CollectionExistsAsync_IsFalseForAnIndexThatWasNeverCreated()
    {
        Assert.False(
            await _store.CollectionExistsAsync("absent-idx", TestContext.Current.CancellationToken));
    }

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, string text, float[] vector) =>
        new()
        {
            Chunk = new TextChunk
            {
                Text = text,
                DocumentId = new DocumentId(documentId),
                ChunkIndex = chunkIndex,
            },
            Embedding = vector,
        };
}
