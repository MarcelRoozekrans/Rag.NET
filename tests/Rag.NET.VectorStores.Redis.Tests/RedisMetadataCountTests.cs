using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Testing;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace Rag.NET.VectorStores.Redis.Tests;

/// <summary>
/// <see cref="RedisVectorStore"/>'s count of chunks missing a metadata key (#1162), against real
/// Redis, because the work is paging the index with a RediSearch aggregate cursor.
/// </summary>
/// <remarks>
/// The filter keys are deliberately not declared as <c>filterableMetadataKeys</c>: the count reads
/// each chunk's serialized metadata, so unlike search it needs no TAG attribute.
/// </remarks>
public sealed class RedisMetadataCountTests : IAsyncLifetime
{
    private const int Dimensions = 3;

    private readonly RedisContainer _container =
        new RedisBuilder(ContainerImages.For("redis/redis-stack-server")).Build();

    private IConnectionMultiplexer _connection = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _connection = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString());
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        await _container.DisposeAsync();
    }

    private RedisVectorStore CreateStore(string indexName = "count-idx") =>
        new(_connection, indexName, Dimensions);

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, params (string Key, MetadataValue Value)[] metadata)
    {
        var dict = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            dict[key] = value;
        return new EmbeddedChunk
        {
            Chunk = new TextChunk
            {
                DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex, Text = "t", Metadata = dict,
            },
            Embedding = new ReadOnlyMemory<float>([1f, 0f, 0f]),
        };
    }

    [Fact]
    public async Task CountChunksMissingKey_CountsOnlyChunksWithoutTheKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        await store.StoreAsync(
        [
            Chunk("a", 0),
            Chunk("a", 1, ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "wiki")),
        ], ct);

        IChunkMetadataCountable countable = store;

        Assert.True(countable.SupportsMetadataCount);
        Assert.Equal(2L, await countable.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_AppliesTheFilterWithTypedEquality()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        await store.StoreAsync(
        [
            Chunk("a", 0, ("source", "wiki"), ("tier", 3)),
            Chunk("a", 1, ("source", "wiki"), ("tier", 3), ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "mail"), ("tier", 3)),
            Chunk("b", 1, ("source", "wiki")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
        {
            ["source"] = "wiki",
            ["tier"] = 3,
        };
        var stringFilter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
        {
            ["source"] = "wiki",
            ["tier"] = "3",
        };

        Assert.Equal(1L, await store.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("allowed_roles", stringFilter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_ReadsEveryPage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        store.ScanPageSize = 2;
        await store.StoreAsync([Chunk("a", 0), Chunk("a", 1), Chunk("a", 2), Chunk("a", 3), Chunk("a", 4)], ct);

        Assert.Equal(5L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_BeforeTheIndexExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = CreateStore("absent-idx");

        Assert.Equal(0L, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.False(await store.CollectionExistsAsync("absent-idx", ct));
    }

    /// <summary>
    /// Only an unknown index reads as absent. Any other server error from the probe, here an ACL
    /// that denies <c>FT.INFO</c>, must surface, or the count would report zero without counting.
    /// </summary>
    [Fact]
    public async Task CountChunksMissingKey_WhenTheProbeIsDenied_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = _connection.GetServer(_connection.GetEndPoints()[0]);
        await server.ExecuteAsync("ACL", "SETUSER", "limited", "on", ">pw", "~*", "+@all", "-ft.info");
        var options = ConfigurationOptions.Parse(_container.GetConnectionString());
        options.User = "limited";
        options.Password = "pw";
        await using var limited = await ConnectionMultiplexer.ConnectAsync(options);
        using var store = new RedisVectorStore(limited, "count-idx", Dimensions);

        await Assert.ThrowsAsync<RedisServerException>(() => store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }
}
