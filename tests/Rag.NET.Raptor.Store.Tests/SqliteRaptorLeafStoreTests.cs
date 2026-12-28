using Microsoft.Data.Sqlite;
using Rag.NET.Raptor.Store;
using Xunit;

namespace Rag.NET.Raptor.Store.Tests;

public sealed class SqliteRaptorLeafStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"raptor-leaves-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task Leaves_SurviveClosingAndReopeningTheStore()
    {
        var leaves = new[]
        {
            new RaptorLeaf("doc-a", 0, "first", [0.1f, 0.2f, 0.3f]),
            new RaptorLeaf("doc-a", 1, "second", [0.4f, 0.5f, 0.6f]),
            new RaptorLeaf("doc-b", 0, "third", [0.7f, 0.8f, 0.9f]),
        };

        await using (var store = new SqliteRaptorLeafStore(_path))
        {
            await store.InitializeAsync(TestContext.Current.CancellationToken);
            await store.AddLeavesAsync(leaves, TestContext.Current.CancellationToken);
        }

        await using var reopened = new SqliteRaptorLeafStore(_path);
        await reopened.InitializeAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, await reopened.CountAsync(TestContext.Current.CancellationToken));

        var all = await reopened.GetAllLeavesAsync(TestContext.Current.CancellationToken);
        var second = all.Single(l => string.Equals(l.DocumentId, "doc-a", StringComparison.Ordinal) && l.ChunkIndex == 1);
        Assert.Equal("second", second.Text);
        Assert.Equal([0.4f, 0.5f, 0.6f], second.Embedding);
    }

    [Fact]
    public async Task AddLeaves_UpsertsOnDocumentAndChunkIndex()
    {
        await using var store = new SqliteRaptorLeafStore(_path);
        await store.InitializeAsync(TestContext.Current.CancellationToken);

        await store.AddLeavesAsync([new RaptorLeaf("doc-a", 0, "original", [1f])], TestContext.Current.CancellationToken);
        await store.AddLeavesAsync([new RaptorLeaf("doc-a", 0, "replaced", [2f])], TestContext.Current.CancellationToken);

        Assert.Equal(1, await store.CountAsync(TestContext.Current.CancellationToken));
        var only = Assert.Single(await store.GetAllLeavesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("replaced", only.Text);
    }

    [Fact]
    public async Task RemoveDocument_RemovesOnlyThatDocumentsLeaves()
    {
        await using var store = new SqliteRaptorLeafStore(_path);
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        await store.AddLeavesAsync(
            [new RaptorLeaf("doc-a", 0, "a", [1f]), new RaptorLeaf("doc-b", 0, "b", [2f])],
            TestContext.Current.CancellationToken);

        await store.RemoveDocumentAsync("doc-a", TestContext.Current.CancellationToken);

        var remaining = Assert.Single(await store.GetAllLeavesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("doc-b", remaining.DocumentId);
    }

    [Fact]
    public async Task EmbeddingModel_SurvivesReopening_AndIsNullWhenNotGiven()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var store = new SqliteRaptorLeafStore(_path))
        {
            await store.AddLeavesAsync(
                [new RaptorLeaf("doc-a", 0, "a", [1f]) { EmbeddingModel = "model-a" }, new RaptorLeaf("doc-a", 1, "b", [2f])], ct);
        }

        await using var reopened = new SqliteRaptorLeafStore(_path);
        var leaves = await reopened.GetAllLeavesAsync(ct);

        Assert.Equal(["model-a", null], leaves.OrderBy(l => l.ChunkIndex).Select(l => l.EmbeddingModel), StringComparer.Ordinal);
    }

    /// <remarks>A leaf stored again without a model must not keep the previous version's.</remarks>
    [Fact]
    public async Task AddLeaves_OverAStampedLeaf_ReplacesTheModelToo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteRaptorLeafStore(_path);
        await store.AddLeavesAsync([new RaptorLeaf("doc-a", 0, "a", [1f]) { EmbeddingModel = "model-a" }], ct);

        await store.AddLeavesAsync([new RaptorLeaf("doc-a", 0, "a", [2f])], ct);

        Assert.Null(Assert.Single(await store.GetAllLeavesAsync(ct)).EmbeddingModel);
    }

    [Fact]
    public async Task Open_AFileFromBeforeTheModelColumn_KeepsItsLeaves_WithoutAModel()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var old = new SqliteConnection($"Data Source={_path}"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE leaves (
                    document_id TEXT NOT NULL,
                    chunk_index INTEGER NOT NULL,
                    text TEXT NOT NULL,
                    embedding BLOB NOT NULL,
                    PRIMARY KEY (document_id, chunk_index)
                );
                INSERT INTO leaves VALUES ('doc-a', 0, 'old', x'0000803F');
                """;
            cmd.ExecuteNonQuery();
        }

        await using var store = new SqliteRaptorLeafStore(_path);
        await using var secondHost = new SqliteRaptorLeafStore(_path);
        await secondHost.AddLeavesAsync([new RaptorLeaf("doc-a", 1, "new", [2f]) { EmbeddingModel = "model-a" }], ct);

        var leaves = (await store.GetAllLeavesAsync(ct)).OrderBy(l => l.ChunkIndex).ToList();
        Assert.Equal(["old", "new"], leaves.Select(l => l.Text), StringComparer.Ordinal);
        Assert.Equal([1f], leaves[0].Embedding);
        Assert.Equal([null, "model-a"], leaves.Select(l => l.EmbeddingModel), StringComparer.Ordinal);
    }

    /// <remarks>
    /// A re-index embeds leaves it read earlier. One that was deleted meanwhile stays deleted, and one
    /// whose text a new version replaced keeps that version's vector.
    /// </remarks>
    [Fact]
    public async Task UpdateEmbeddings_ChangesOnlyLeavesStillStoredWithTheSameText()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteRaptorLeafStore(_path);
        Assert.True(store.SupportsUpdateEmbeddings);
        await store.AddLeavesAsync(
            [
                new RaptorLeaf("doc-a", 0, "same", [1f]) { EmbeddingModel = "old" },
                new RaptorLeaf("doc-a", 1, "changed since", [2f]) { EmbeddingModel = "old" },
            ],
            ct);

        await store.UpdateEmbeddingsAsync(
            [
                new RaptorLeaf("doc-a", 0, "same", [10f]) { EmbeddingModel = "new" },
                new RaptorLeaf("doc-a", 1, "as it was read", [20f]) { EmbeddingModel = "new" },
                new RaptorLeaf("doc-gone", 0, "deleted", [30f]) { EmbeddingModel = "new" },
            ],
            ct);

        var leaves = (await store.GetAllLeavesAsync(ct)).OrderBy(l => l.ChunkIndex).ToList();
        Assert.Equal([("same", 10f, "new"), ("changed since", 2f, "old")], leaves.Select(l => (l.Text, l.Embedding[0], l.EmbeddingModel)));
    }

    /// <remarks>One connection serves every call, so without a lock two writers collide on its transaction.</remarks>
    [Fact]
    public async Task ConcurrentCalls_DoNotCollideOnTheConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteRaptorLeafStore(_path);

        await Parallel.ForEachAsync(Enumerable.Range(0, 40), ct, async (i, token) =>
        {
            RaptorLeaf[] leaves = [.. Enumerable.Range(0, 20).Select(c => new RaptorLeaf($"doc-{i}", c, "text", [i]))];
            await store.AddLeavesAsync(leaves, token);
            _ = await store.GetAllLeavesAsync(token);
            await store.UpdateEmbeddingsAsync(leaves, token);
        });

        Assert.Equal(800, await store.CountAsync(ct));
    }

    public void Dispose()
    {
        // Microsoft.Data.Sqlite pools connections by default, which keeps a native handle to the
        // file open past DisposeAsync on the store. Cleared here the same way
        // SqliteGraphStoreUnicodeAndIndexTests does, or the delete below throws IOException on
        // Windows because the file is still "in use by another process".
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path))
            File.Delete(_path);
    }
}
