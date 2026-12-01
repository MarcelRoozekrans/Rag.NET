using Microsoft.Data.Sqlite;
using Xunit;

namespace Rag.NET.Graph.Tests;

/// <summary>
/// The graph version and the report publication record (#1129): what lets two detection runs, two
/// store instances or a run and a removal be ordered by the database rather than by memory.
/// </summary>
public sealed class SqliteGraphStoreVersionTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ragnet-version-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private static GraphEntity Entity(string name, string document) =>
        new(name, "Organization", $"{name} as {document} tells it")
        {
            SourceDocumentId = document,
            SourceChunkIds = [$"{document}_0"],
        };

    private static Community[] Communities(string report) => [new(0, 0, ["Acme"], report)];

    [Fact]
    public async Task TheVersionMovesOnGraphWritesAndNotOnDerivedOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        var start = await store.GetGraphVersionAsync(ct);

        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var afterEntity = await store.GetGraphVersionAsync(ct);
        await store.AddRelationshipsAsync([new GraphRelationship("Acme", "Beta", "works with") { SourceDocumentId = "docA" }], ct);
        var afterRelationship = await store.GetGraphVersionAsync(ct);
        await store.SetPageRankScoresAsync(new Dictionary<string, double>(StringComparer.Ordinal) { ["Acme"] = 0.5 }, ct);
        await store.SetCommunitiesAsync(Communities("report"), ct);
        var afterDerived = await store.GetGraphVersionAsync(ct);
        _ = await store.RemoveDocumentAsync("docA", ct);
        var afterRemoval = await store.GetGraphVersionAsync(ct);

        Assert.NotNull(start);
        Assert.True(afterEntity > start);
        Assert.True(afterRelationship > afterEntity);
        Assert.Equal(afterRelationship, afterDerived);
        Assert.True(afterRemoval > afterDerived);
    }

    [Fact]
    public async Task ASnapshotCarriesTheVersionItWasReadAt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);

        var snapshot = await store.GetFullGraphAsync(ct);

        Assert.Equal(await store.GetGraphVersionAsync(ct), snapshot.Version);
    }

    [Fact]
    public async Task TwoCommitsFromOneSnapshotPublishUnderDifferentGenerations()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var version = (await store.GetFullGraphAsync(ct)).Version!.Value;

        var first = await store.CommitCommunitiesAsync(Communities("first"), version, version, ct);
        var second = await store.CommitCommunitiesAsync(Communities("second"), version, version, ct);

        Assert.Equal(CommunityCommitOutcome.Committed, first.Outcome);
        Assert.Equal(CommunityCommitOutcome.Committed, second.Outcome);
        Assert.True(second.Generation > first.Generation);
        var community = Assert.Single((await store.GetFullGraphAsync(ct)).Communities);
        Assert.Equal(second.Generation, community.Generation);
        Assert.Equal(second.Generation, Assert.Single(await store.GetCommunitiesAsync([community.Id], ct)).Generation);
        Assert.Equal(second.Generation, Assert.Single(await store.GetCommunitiesForEntityAsync("Acme", ct)).Generation);
        Assert.Equal(second.Generation, Assert.Single(await store.GetCommunitiesForEntitiesAsync(["Acme"], ct)).Generation);
    }

    [Fact]
    public async Task ACommitFromAnOlderSnapshotIsRefusedThroughAnotherInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var first = new SqliteGraphStore(_file);
        await using var second = new SqliteGraphStore(_file);
        await first.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var older = (await second.GetFullGraphAsync(ct)).Version!.Value;
        await first.AddEntitiesAsync([Entity("Beta", "docB")], ct);
        var newer = (await first.GetFullGraphAsync(ct)).Version!.Value;

        var committed = await first.CommitCommunitiesAsync(Communities("newer"), newer, newer, ct);
        var refused = await second.CommitCommunitiesAsync(Communities("older"), older, newer, ct);

        Assert.Equal(CommunityCommitOutcome.Committed, committed.Outcome);
        Assert.Equal(CommunityCommitOutcome.Superseded, refused.Outcome);
        Assert.Equal("newer", Assert.Single((await first.GetFullGraphAsync(ct)).Communities).ReportSummary);
    }

    [Fact]
    public async Task ACommitIsRefusedWhenAnotherInstanceWroteSinceTheCheck()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var detecting = new SqliteGraphStore(_file);
        await using var removing = new SqliteGraphStore(_file);
        await detecting.AddEntitiesAsync([Entity("Acme", "docA"), Entity("Acme", "docB")], ct);
        var version = (await detecting.GetFullGraphAsync(ct)).Version!.Value;
        var checkedAt = (await detecting.GetGraphVersionAsync(ct))!.Value;

        _ = await removing.RemoveDocumentAsync("docB", ct);
        var refused = await detecting.CommitCommunitiesAsync(Communities("quotes docB"), version, checkedAt, ct);

        Assert.Equal(CommunityCommitOutcome.GraphChanged, refused.Outcome);
        Assert.Empty((await detecting.GetFullGraphAsync(ct)).Communities);
    }

    [Fact]
    public async Task APublicationIsDueUntilItsGenerationIsMarkedPublished()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var version = (await store.GetFullGraphAsync(ct)).Version!.Value;
        Assert.False((await store.GetReportPublicationAsync(ct))!.Due);

        var commit = await store.CommitCommunitiesAsync(Communities("report"), version, version, ct);
        var pending = await store.GetReportPublicationAsync(ct);
        var marked = await store.MarkReportsPublishedAsync(commit.Generation, ct);
        var published = await store.GetReportPublicationAsync(ct);

        Assert.True(pending!.Due);
        Assert.Equal(commit.Generation, pending.Generation);
        Assert.True(marked);
        Assert.False(published!.Due);
        Assert.Equal([commit.Generation], published.Unretired);
    }

    [Fact]
    public async Task ASupersededGenerationCannotBeMarkedPublished()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var version = (await store.GetFullGraphAsync(ct)).Version!.Value;
        var older = await store.CommitCommunitiesAsync(Communities("older"), version, version, ct);
        var newer = await store.CommitCommunitiesAsync(Communities("newer"), version, version, ct);

        Assert.False(await store.MarkReportsPublishedAsync(older.Generation, ct));
        Assert.True(await store.MarkReportsPublishedAsync(newer.Generation, ct));
        await store.MarkReportsRetiredAsync([older.Generation], ct);

        Assert.Equal([newer.Generation], (await store.GetReportPublicationAsync(ct))!.Unretired);
    }

    [Fact]
    public async Task ARetryMarkIsClearedOnlyByAPublicationBuiltFromItsVersionOrLater()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var older = (await store.GetFullGraphAsync(ct)).Version!.Value;
        await store.AddEntitiesAsync([Entity("Beta", "docB")], ct);
        var newer = (await store.GetGraphVersionAsync(ct))!.Value;

        await store.MarkReportsDueAsync(newer, ct);
        var stale = await store.CommitCommunitiesAsync(Communities("from the older read"), older, newer, ct);
        Assert.True(await store.MarkReportsPublishedAsync(stale.Generation, ct));
        var afterStale = await store.GetReportPublicationAsync(ct);
        var current = await store.CommitCommunitiesAsync(Communities("from the newer read"), newer, newer, ct);
        Assert.True(await store.MarkReportsPublishedAsync(current.Generation, ct));

        Assert.True(afterStale!.Due);
        Assert.False((await store.GetReportPublicationAsync(ct))!.Due);
    }

    /// <remarks>
    /// <c>SetCommunitiesAsync</c> writes outside the publication record, for example from a
    /// decorator that hides the version. The replacement is unversioned and due, whatever
    /// generation the communities carried, and later commits still get new generations.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingCommunitiesAfterAPublicationMakesThemUnversionedAndDue(bool keepGeneration)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        var version = (await store.GetGraphVersionAsync(ct))!.Value;
        var commit = await store.CommitCommunitiesAsync(Communities("report"), version, version, ct);
        Assert.True(await store.MarkReportsPublishedAsync(commit.Generation, ct));

        await store.SetCommunitiesAsync(
            [new Community(5, 0, ["Acme"], "replaced") { Generation = keepGeneration ? commit.Generation : 0 }], ct);

        var state = (await store.GetReportPublicationAsync(ct))!;
        Assert.Equal(0, state.Generation);
        Assert.True(state.Due);
        Assert.Equal(0, Assert.Single((await store.GetFullGraphAsync(ct)).Communities).Generation);
        var next = await store.CommitCommunitiesAsync(Communities("again"), version, version, ct);
        Assert.True(next.Generation > commit.Generation);
    }

    [Fact]
    public async Task CommunitiesWrittenBeforeVersioningMakeAPublicationDue()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(":memory:");
        await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
        await store.SetCommunitiesAsync(Communities("legacy report"), ct);

        var state = await store.GetReportPublicationAsync(ct);

        Assert.True(state!.Due);
        Assert.Equal(0, state.Generation);
        Assert.Equal(0, Assert.Single((await store.GetFullGraphAsync(ct)).Communities).Generation);
    }

    [Fact]
    public async Task TheVersionAndThePublicationRecordSurviveReopening()
    {
        var ct = TestContext.Current.CancellationToken;
        long version;
        CommunityCommit commit;
        await using (var store = new SqliteGraphStore(_file))
        {
            await store.AddEntitiesAsync([Entity("Acme", "docA")], ct);
            version = (await store.GetGraphVersionAsync(ct))!.Value;
            commit = await store.CommitCommunitiesAsync(Communities("report"), version, version, ct);
            _ = await store.MarkReportsPublishedAsync(commit.Generation, ct);
        }

        await using var reopened = new SqliteGraphStore(_file);
        var state = await reopened.GetReportPublicationAsync(ct);
        var next = await reopened.CommitCommunitiesAsync(Communities("again"), version, version, ct);

        Assert.Equal(version, await reopened.GetGraphVersionAsync(ct));
        Assert.Equal(commit.Generation, state!.Generation);
        Assert.False(state.Due);
        Assert.True(next.Generation > commit.Generation);
    }

    [Fact]
    public async Task AFileWrittenBeforeVersioningOpensWithItsCommunitiesAtGenerationZero()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var legacy = new SqliteConnection($"Data Source={_file}"))
        {
            legacy.Open();
            using var cmd = legacy.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE communities (id INTEGER NOT NULL, level INTEGER NOT NULL, report_summary TEXT);
                CREATE TABLE community_members (community_id INTEGER NOT NULL, entity_name TEXT NOT NULL);
                INSERT INTO communities VALUES (3, 0, 'legacy report');
                INSERT INTO community_members VALUES (3, 'ACME');
                """;
            cmd.ExecuteNonQuery();
        }

        await using var store = new SqliteGraphStore(_file);

        Assert.Equal(0, Assert.Single((await store.GetFullGraphAsync(ct)).Communities).Generation);
        Assert.True((await store.GetReportPublicationAsync(ct))!.Due);
    }
}
