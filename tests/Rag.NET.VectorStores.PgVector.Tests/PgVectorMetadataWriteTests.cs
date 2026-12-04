using Npgsql;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Rag.NET.PgVector.Tests;

/// <summary>
/// <see cref="PgVectorStore"/>'s in-place metadata write (#1071), against a real PostgreSQL with
/// pgvector, because the work is the JSONB update and its predicate.
/// </summary>
public class PgVectorMetadataWriteTests : IAsyncLifetime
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

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private async Task<Dictionary<string, string?>> RolesByChunk(CancellationToken ct)
    {
        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 100 }, ct);
        return results.ToDictionary(
            r => $"{r.Chunk.DocumentId.Value}/{r.Chunk.ChunkIndex}",
            r => r.Chunk.Metadata.TryGetValue("allowed_roles", out var v) ? v.ToString() : null,
            StringComparer.Ordinal);
    }

    [Fact]
    public async Task SetChunkMetadata_FillsOnlyChunksWithoutTheKey_AndKeepsOtherMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source", "wiki")), Chunk("a", 1, ("allowed_roles", "sales"))], ct);

        IChunkMetadataWritable writable = _sut;

        Assert.True(writable.SupportsMetadataWrite);
        Assert.Equal(1L, await writable.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 100 }, ct);
        var a0 = Assert.Single(results, r => r.Chunk.ChunkIndex == 0).Chunk;
        Assert.Equal("hr", a0.Metadata["allowed_roles"].ToString());
        Assert.Equal("wiki", a0.Metadata["source"].ToString());
        Assert.Equal("sales", (await RolesByChunk(ct))["a/1"]);
    }

    [Fact]
    public async Task SetChunkMetadata_WithOverwrite_ReplacesADifferentValueButNotAnEqualOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
            [Chunk("a", 0, ("allowed_roles", "sales")), Chunk("a", 1, ("allowed_roles", "hr")), Chunk("b", 0)], ct);

        Assert.Equal(2L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
        Assert.All((await RolesByChunk(ct)).Values, v => Assert.Equal("hr", v));
    }

    [Fact]
    public async Task SetChunkMetadata_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("provider_id", "wiki")), Chunk("b", 0, ("provider_id", "mail"))], ct);

        Assert.Equal(1L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), false, ct));

        var roles = await RolesByChunk(ct);
        Assert.Equal("hr", roles["a/0"]);
        Assert.Null(roles["b/0"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountChunksToSet_MatchesWhatTheWriteThenChanges_AndChangesNothing(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
        [
            Chunk("a", 0, ("provider_id", "wiki")),
            Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")),
            Chunk("a", 2, ("provider_id", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("provider_id", "mail")),
        ], ct);
        var filter = Filter("provider_id", "wiki");

        var predicted = await _sut.CountChunksToSetAsync("allowed_roles", "hr", filter, overwrite, ct);

        Assert.Equal(overwrite ? 2L : 1L, predicted);
        Assert.Equal(2L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(predicted, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", filter, overwrite, ct));
        Assert.Equal(0L, await _sut.CountChunksToSetAsync("allowed_roles", "hr", filter, overwrite, ct));
    }

    [Fact]
    public async Task CountAndSet_BeforeTheTableExists_AreZeroAndCreateNothing()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(0L, await _sut.CountChunksToSetAsync("allowed_roles", "hr", null, false, ct));
        Assert.Equal(0L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct));

        await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT to_regclass('rag_chunks') IS NOT NULL", conn);
        Assert.False((bool)(await cmd.ExecuteScalarAsync(ct))!);
    }
}
