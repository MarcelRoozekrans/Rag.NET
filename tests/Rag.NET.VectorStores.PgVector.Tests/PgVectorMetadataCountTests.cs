using Npgsql;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Rag.NET.PgVector.Tests;

/// <summary>
/// <see cref="PgVectorStore"/>'s count of chunks missing a metadata key (#1068), against a real
/// PostgreSQL with pgvector, because the work is the JSONB predicate.
/// </summary>
public class PgVectorMetadataCountTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(ContainerImages.For("pgvector/pgvector"))
        .Build();

    private PgVectorStore _sut = null!;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync(TestContext.Current.CancellationToken);
        _sut = new PgVectorStore(_postgres.GetConnectionString(), vectorDimensions: 3);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _postgres.DisposeAsync();
    }

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, params (string Key, string Value)[] metadata)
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
        await _sut.StoreAsync(
        [
            Chunk("a", 0),
            Chunk("a", 1, ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "wiki")),
        ], ct);

        IChunkMetadataCountable countable = _sut;

        Assert.True(countable.SupportsMetadataCount);
        Assert.Equal(2L, await countable.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
        [
            Chunk("a", 0, ("source", "wiki")),
            Chunk("a", 1, ("source", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("source", "mail")),
        ], ct);

        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["source"] = "wiki" };

        Assert.Equal(1L, await _sut.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_BeforeTheTableExists_IsZeroAndCreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(0L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));

        await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT to_regclass('rag_chunks') IS NOT NULL", conn);
        Assert.False((bool)(await cmd.ExecuteScalarAsync(ct))!);
    }
}
