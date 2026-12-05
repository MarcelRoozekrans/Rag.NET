using Microsoft.Data.Sqlite;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

/// <summary>
/// Covers <see cref="SqliteBm25Index"/> as an <see cref="IChunkMetadataWritable"/> and an
/// <see cref="IChunkMetadataCountable"/> (#1166): the write must reach the persisted rows, not only
/// the in-memory copy, or a restart brings the untagged metadata back.
/// </summary>
public sealed class SqliteBm25IndexMetadataWriteTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ragnet-test-{Guid.NewGuid():N}.db");
    private readonly List<SqliteBm25Index> _indexes = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var index in _indexes)
            await index.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private SqliteBm25Index Open()
    {
        var index = new SqliteBm25Index(_dbPath, "test-coll");
        _indexes.Add(index);
        return index;
    }

    private SqliteBm25Index Seeded()
    {
        var index = Open();
        index.Add(Chunk("a", 0, ("provider_id", "wiki")));
        index.Add(Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")));
        index.Add(Chunk("b", 0, ("provider_id", "mail")));
        return index;
    }

    private static TextChunk Chunk(string docId, int index, params (string Key, string Value)[] metadata)
    {
        var dict = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            dict[key] = value;
        return new TextChunk { Text = "policy text", DocumentId = new DocumentId(docId), ChunkIndex = index, Metadata = dict };
    }

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private static TextChunk Hit(SqliteBm25Index index, string docId, int chunkIndex) =>
        index.Search("policy", 10)
            .Single(h => string.Equals(h.chunk.DocumentId.Value, docId, StringComparison.Ordinal) && h.chunk.ChunkIndex == chunkIndex)
            .chunk;

    [Fact]
    public void ImplementsBothCapabilities()
    {
        var index = Open();

        Assert.True(((IChunkMetadataWritable)index).SupportsMetadataWrite);
        Assert.True(((IChunkMetadataCountable)index).SupportsMetadataCount);
    }

    [Fact]
    public async Task Set_FillsOnlyChunksWithoutTheKey_AndSurvivesARestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();

        Assert.Equal(2, await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));
        Assert.Equal("hr", Hit(index, "a", 0).Metadata["allowed_roles"]);

        var reopened = Open();
        Assert.Equal("hr", Hit(reopened, "a", 0).Metadata["allowed_roles"]);
        Assert.Equal("wiki", Hit(reopened, "a", 0).Metadata["provider_id"]);
        Assert.Equal("sales", Hit(reopened, "a", 1).Metadata["allowed_roles"]);
        Assert.Equal("hr", Hit(reopened, "b", 0).Metadata["allowed_roles"]);
    }

    [Fact]
    public async Task Set_WithOverwrite_ReplacesADifferentValueButNotAnEqualOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();

        Assert.Equal(3, await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
        Assert.Equal("hr", Hit(Open(), "a", 1).Metadata["allowed_roles"]);
        Assert.Equal(0, await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
    }

    [Fact]
    public async Task Set_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();

        Assert.Equal(1, await index.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "mail"), overwrite: false, ct));

        var reopened = Open();
        Assert.False(Hit(reopened, "a", 0).Metadata.ContainsKey("allowed_roles"));
        Assert.Equal("hr", Hit(reopened, "b", 0).Metadata["allowed_roles"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountToSet_PredictsWhatTheWriteThenChanges_AndChangesNothing(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();

        var predicted = await index.CountChunksToSetAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite, ct);

        Assert.Equal(2, await Open().CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(predicted, await index.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite, ct));
    }

    [Fact]
    public async Task Search_FilteredOnTheNewValue_FindsTheTaggedChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();

        await index.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite: false, ct);

        var hit = Assert.Single(index.Search("policy", 10, Filter("allowed_roles", "hr")));
        Assert.Equal(("a", 0), (hit.chunk.DocumentId.Value, hit.chunk.ChunkIndex));
    }

    [Fact]
    public async Task CountMissingKey_CountsOnlyChunksWithoutTheKey_AndAppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();

        Assert.Equal(2, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(1, await index.CountChunksMissingKeyAsync("allowed_roles", Filter("provider_id", "wiki"), ct));
        Assert.Equal(0, await index.CountChunksMissingKeyAsync("provider_id", null, ct));
    }

    [Fact]
    public async Task CountMissingKey_OnAFreshDatabase_IsZero()
    {
        Assert.Equal(0, await Open().CountChunksMissingKeyAsync("allowed_roles", null, TestContext.Current.CancellationToken));
    }
}
