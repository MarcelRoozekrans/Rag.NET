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
    public async Task OverlappingWrites_LeaveTheSearchCopyAtTheLatestCommittedState()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Open();
        index.Add(Chunk("a", 0));
        var firstCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.AfterMetadataCommitForTest = async () =>
        {
            index.AfterMetadataCommitForTest = null;
            firstCommitted.SetResult();
            await releaseFirst.Task;
        };

        var first = index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);
        await firstCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var second = index.SetChunkMetadataAsync("trust_level", "internal", null, overwrite: false, ct);
        _ = await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(200), ct));
        releaseFirst.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), ct);

        var metadata = Hit(index, "a", 0).Metadata;
        Assert.Equal("hr", metadata["allowed_roles"]);
        Assert.Equal("internal", metadata["trust_level"]);
    }

    [Fact]
    public async Task CountMissingKey_OnAFreshDatabase_IsZero()
    {
        Assert.Equal(0, await Open().CountChunksMissingKeyAsync("allowed_roles", null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetValues_ReturnsEveryPersistedChunkWithItsValueOrNone()
    {
        var index = Seeded();

        var values = await Open().GetChunkMetadataValuesAsync("allowed_roles", TestContext.Current.CancellationToken);

        Assert.Equal(3, values.Count);
        Assert.Contains((new ChunkKey("a", 0), (MetadataValue?)null), values);
        Assert.Contains((new ChunkKey("a", 1), (MetadataValue?)"sales"), values);
        Assert.True(((IChunkMetadataSyncable)index).SupportsMetadataSync);
    }

    [Fact]
    public async Task SetValues_SetsOrRemovesEachNamedChunk_AndSurvivesARestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var index = Seeded();
        var values = new Dictionary<ChunkKey, MetadataValue?>
        {
            [new ChunkKey("a", 0)] = "hr",
            [new ChunkKey("a", 1)] = null,
            [new ChunkKey("z", 9)] = "hr",
            [new ChunkKey("b", 0)] = null,
        };

        Assert.Equal(2, await index.SetChunkMetadataValuesAsync("allowed_roles", values, ct));
        Assert.Equal("hr", Hit(index, "a", 0).Metadata["allowed_roles"]);

        var reopened = Open();
        Assert.Equal("hr", Hit(reopened, "a", 0).Metadata["allowed_roles"]);
        Assert.Equal("wiki", Hit(reopened, "a", 0).Metadata["provider_id"]);
        Assert.False(Hit(reopened, "a", 1).Metadata.ContainsKey("allowed_roles"));
        Assert.False(Hit(reopened, "b", 0).Metadata.ContainsKey("allowed_roles"));
    }
}
