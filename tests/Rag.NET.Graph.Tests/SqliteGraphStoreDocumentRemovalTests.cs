using Microsoft.Data.Sqlite;
using Xunit;

namespace Rag.NET.Graph.Tests;

/// <summary>
/// Removing one document from the graph (#1112): what the document contributed leaves with it, and
/// what other documents contributed stays.
/// </summary>
public sealed class SqliteGraphStoreDocumentRemovalTests : IAsyncDisposable
{
    private readonly SqliteGraphStore _store = new(":memory:");

    private static GraphEntity Entity(string name, string description, string document, int chunk = 0) =>
        new(name, "Organization", description)
        {
            SourceDocumentId = document,
            SourceChunkIds = [$"{document}_{chunk}"],
        };

    private static GraphRelationship Relationship(string source, string target, string document) =>
        new(source, target, $"{source} works with {target}")
        {
            SourceDocumentId = document,
            SourceChunkIds = [$"{document}_0"],
        };

    [Fact]
    public async Task RemovingADocumentKeepsASharedEntityWithOnlyTheOtherDocumentsText()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "Acme as docA tells it", "docA")], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "Acme as docB tells it", "docB")], ct);
        await _store.AddEntitiesAsync([Entity("Alpha", "only in docA", "docA")], ct);

        await _store.RemoveDocumentAsync("docA", ct);

        var entities = await _store.GetEntitiesAsync(["Acme", "Alpha"], ct);
        var acme = Assert.Single(entities);
        Assert.Equal("Acme", acme.Name);
        Assert.Equal("Acme as docB tells it", acme.Description);
        Assert.Equal(["docB_0"], acme.SourceChunkIds);
        Assert.Equal("docB", acme.SourceDocumentId);
    }

    [Fact]
    public async Task RemovingTheLastWriterKeepsTheEntityOfAnEarlierDocument()
    {
        var ct = TestContext.Current.CancellationToken;

        // docB writes last, so before #1112 the row's source_document_id named docB alone and
        // deleting docB took docA's entity with it.
        await _store.AddEntitiesAsync([Entity("Acme", "from docA", "docA")], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "from docB", "docB")], ct);

        await _store.DeleteByDocumentIdAsync("docB", ct);

        var acme = Assert.Single(await _store.GetEntitiesAsync(["Acme"], ct));
        Assert.Equal("from docA", acme.Description);
        Assert.Equal(["docA_0"], acme.SourceChunkIds);
        Assert.Equal("docA", acme.SourceDocumentId);
    }

    [Fact]
    public async Task OneDocumentsTextFromSeveralChunksLeavesTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "docA chunk 0", "docA", 0)], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "docB chunk 0", "docB", 0)], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "docA chunk 1", "docA", 1)], ct);

        await _store.RemoveDocumentAsync("docB", ct);

        var acme = Assert.Single(await _store.GetEntitiesAsync(["Acme"], ct));
        Assert.Equal("docA chunk 0\ndocA chunk 1", acme.Description);
        Assert.Equal(["docA_0", "docA_1"], acme.SourceChunkIds);
    }

    [Fact]
    public async Task RemovingADocumentRestoresTheTypeTheOtherDocumentGave()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "from docA", "docA")], ct);
        await _store.AddEntitiesAsync([new GraphEntity("Acme", "Person", "from docB") { SourceDocumentId = "docB", SourceChunkIds = ["docB_0"] }], ct);

        await _store.RemoveDocumentAsync("docB", ct);

        Assert.Equal("Organization", Assert.Single(await _store.GetEntitiesAsync(["Acme"], ct)).Type);
    }

    [Fact]
    public async Task RemovingADocumentRemovesOnlyItsRelationships()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddRelationshipsAsync([Relationship("Acme", "Beta", "docA")], ct);
        await _store.AddRelationshipsAsync([Relationship("Acme", "Beta", "docB")], ct);

        await _store.RemoveDocumentAsync("docA", ct);

        var relationship = Assert.Single(await _store.GetRelationshipsAsync("Acme", ct));
        Assert.Equal("docB", relationship.SourceDocumentId);
    }

    [Fact]
    public async Task RemovingADocumentDropsTheReportOfEveryCommunityItTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "a", "docA"), Entity("Beta", "b", "docB")], ct);
        await _store.AddEntitiesAsync([Entity("Gamma", "g", "docB"), Entity("Delta", "d", "docB")], ct);
        await _store.AddEntitiesAsync([Entity("Omega", "o", "docB")], ct);
        await _store.AddRelationshipsAsync([Relationship("Gamma", "Delta", "docA")], ct);
        await _store.SetCommunitiesAsync(
        [
            new Community(1, 0, ["Acme", "Beta"], "report one"),
            new Community(2, 0, ["Gamma", "Delta"], "report two"),
            new Community(3, 0, ["Omega"], "report three"),
        ], ct);

        var dropped = await _store.RemoveDocumentAsync("docA", ct);

        Assert.Equal([1, 2], dropped.Order());
        var communities = (await _store.GetFullGraphAsync(ct)).Communities.ToDictionary(c => c.Id);
        Assert.Null(communities[1].ReportSummary);
        Assert.Null(communities[2].ReportSummary);
        Assert.Equal("report three", communities[3].ReportSummary);
    }

    [Fact]
    public async Task AnEntityThatLeavesEntirelyLeavesItsCommunityToo()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Alpha", "a", "docA"), Entity("Beta", "b", "docB")], ct);
        await _store.SetCommunitiesAsync([new Community(1, 0, ["Alpha", "Beta"], "report")], ct);

        await _store.RemoveDocumentAsync("docA", ct);

        Assert.Empty(await _store.GetCommunitiesForEntityAsync("Alpha", ct));
        var community = Assert.Single(await _store.GetCommunitiesForEntityAsync("Beta", ct));
        Assert.Equal(["BETA"], community.MemberEntities);
    }

    [Fact]
    public async Task RemovingADocumentTheGraphNeverHeldChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "a", "docA")], ct);
        await _store.SetCommunitiesAsync([new Community(1, 0, ["Acme"], "report")], ct);

        var dropped = await _store.RemoveDocumentAsync("never-ingested", ct);

        Assert.Empty(dropped);
        var graph = await _store.GetFullGraphAsync(ct);
        Assert.Equal("a", Assert.Single(graph.Entities).Description);
        Assert.Equal("report", Assert.Single(graph.Communities).ReportSummary);
    }

    [Fact]
    public async Task ADocumentAddedBackAfterRemovalIsNotCountedTwice()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "from docA", "docA")], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "from docB", "docB")], ct);

        await _store.RemoveDocumentAsync("docA", ct);
        await _store.AddEntitiesAsync([Entity("Acme", "from docA", "docA")], ct);
        await _store.RemoveDocumentAsync("docA", ct);
        await _store.AddEntitiesAsync([Entity("Acme", "from docA", "docA")], ct);

        var acme = Assert.Single(await _store.GetEntitiesAsync(["Acme"], ct));
        Assert.Equal("from docB\nfrom docA", acme.Description);
        Assert.Equal(["docB_0", "docA_0"], acme.SourceChunkIds);
    }

    [Fact]
    public async Task UnsourcedTextKeepsItsMarkerAfterAnotherDocumentLeaves()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "from docA", "docA")], ct);
        await _store.AddEntitiesAsync([new GraphEntity("Acme", "Organization", "no sources") { SourceDocumentId = "docB" }], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "from docC", "docC")], ct);

        await _store.RemoveDocumentAsync("docA", ct);

        var acme = Assert.Single(await _store.GetEntitiesAsync(["Acme"], ct));
        Assert.Equal("no sources\nfrom docC", acme.Description);
        Assert.Contains(SqliteGraphStore.UnsourcedChunkId, acme.SourceChunkIds, StringComparer.Ordinal);
        Assert.Contains("docC_0", acme.SourceChunkIds, StringComparer.Ordinal);
    }

    /// <remarks>
    /// The default a store gets when it does not override <c>RemoveDocumentAsync</c>: it delegates
    /// to <c>DeleteByDocumentIdAsync</c> and drops the reports itself.
    /// </remarks>
    [Fact]
    public async Task TheDefaultRemovalDropsTheReportsOfTouchedCommunities()
    {
        var ct = TestContext.Current.CancellationToken;
        Dictionary<int, string?>? beforeDelete = null;
        IGraphStore store = new GraphStoreBatchReadTests.DefaultShim(_store)
        {
            // The reports are cleared first, so a retry after a failed delete still finds them.
            BeforeDelete = async () => beforeDelete =
                (await _store.GetFullGraphAsync(ct)).Communities.ToDictionary(c => c.Id, c => c.ReportSummary),
        };
        await store.AddEntitiesAsync([Entity("Acme", "a", "docA"), Entity("Omega", "o", "docB")], ct);
        await store.AddRelationshipsAsync([Relationship("Beta", "Gamma", "docA")], ct);
        await store.SetCommunitiesAsync(
        [
            new Community(1, 0, ["Acme"], "report one"),
            new Community(2, 0, ["Gamma"], "report two"),
            new Community(3, 0, ["Omega"], "report three"),
        ], ct);

        var dropped = await store.RemoveDocumentAsync("docA", ct);

        Assert.Equal([1, 2], dropped.Order());
        var graph = await store.GetFullGraphAsync(ct);
        Assert.Equal("Omega", Assert.Single(graph.Entities).Name);
        Assert.Empty(graph.Relationships);
        var reports = graph.Communities.ToDictionary(c => c.Id, c => c.ReportSummary);
        Assert.Null(reports[1]);
        Assert.Null(reports[2]);
        Assert.Equal("report three", reports[3]);
        Assert.NotNull(beforeDelete);
        Assert.Null(beforeDelete[1]);
        Assert.Null(beforeDelete[2]);
        Assert.Equal("report three", beforeDelete[3]);
        await Assert.ThrowsAsync<ArgumentException>(() => store.RemoveDocumentAsync("", ct));
    }

    [Fact]
    public async Task AnEmptyDocumentIdIsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _store.RemoveDocumentAsync("", TestContext.Current.CancellationToken));
    }

    /// <remarks>
    /// <c>DocumentId</c> accepts any non-empty string, so a whitespace id is a real document. Only
    /// the empty string is reserved, for text written with no source document.
    /// </remarks>
    [Fact]
    public async Task AWhitespaceDocumentIdIsADocumentLikeAnyOther()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "from blank", " ")], ct);

        await _store.RemoveDocumentAsync(" ", ct);

        Assert.Empty(await _store.GetEntitiesAsync(["Acme"], ct));
    }

    /// <remarks>
    /// A file written before #1112 has no <c>entity_contributions</c> table. Each entity row becomes
    /// one contribution under its <c>source_document_id</c>, so removing that document afterwards
    /// removes the row's text and keeps what was added after the upgrade.
    /// </remarks>
    [Fact]
    public async Task ALegacyRowReadsBackAsOneContributionUnderItsSourceDocument()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), $"ragnet-contributions-{Guid.NewGuid():N}.db");
        try
        {
            await WriteLegacyDatabaseAsync(file);

            await using (var store = new SqliteGraphStore(file))
            {
                await store.AddEntitiesAsync([Entity("Acme", "from docB", "docB")], ct);
            }

            // Opened a second time, so the migration has to be a no-op on an upgraded file.
            await using (var store = new SqliteGraphStore(file))
            {
                await store.RemoveDocumentAsync("docA", ct);

                var acme = Assert.Single(await store.GetEntitiesAsync(["Acme"], ct));
                Assert.Equal("from docB", acme.Description);
                Assert.Equal(["docB_0"], acme.SourceChunkIds);
                Assert.Empty(await store.GetEntitiesAsync(["Legacy Only"], ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    /// <remarks>
    /// #1197: the merged row names only its last writer, docB, so the contributions are the one
    /// place that still records what docA extracted, with the type each document gave.
    /// </remarks>
    [Fact]
    public async Task EachContributorOfAMergedEntityListsItWithItsOwnType()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "Acme as docA tells it", "docA")], ct);
        await _store.AddEntitiesAsync(
            [new GraphEntity("ACME", "mind_map_node", "a node") { SourceDocumentId = "docB", SourceChunkIds = ["docB_0"] }], ct);
        await _store.AddEntitiesAsync([Entity("Alpha", "only in docA", "docA")], ct);

        var acme = Assert.Single(await _store.GetEntitiesAsync(["Acme"], ct));
        Assert.Equal("docB", acme.SourceDocumentId);
        Assert.Equal(
            [new GraphContribution("Acme", "Organization"), new GraphContribution("Alpha", "Organization")],
            (await _store.GetDocumentContributionsAsync("docA", ct)).OrderBy(c => c.EntityName, StringComparer.Ordinal));
        Assert.Equal([new GraphContribution("Acme", "mind_map_node")], await _store.GetDocumentContributionsAsync("docB", ct));
    }

    [Fact]
    public async Task AnUnknownOrRemovedDocumentContributedNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([Entity("Acme", "Acme as docA tells it", "docA")], ct);
        await _store.AddEntitiesAsync([Entity("Acme", "Acme as docB tells it", "docB")], ct);

        await _store.RemoveDocumentAsync("docA", ct);

        Assert.Empty(await _store.GetDocumentContributionsAsync("docA", ct));
        Assert.Empty(await _store.GetDocumentContributionsAsync("never-ingested", ct));
        Assert.Single(await _store.GetDocumentContributionsAsync("docB", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.GetDocumentContributionsAsync("", ct));
    }

    /// <remarks>
    /// A file from before contributions kept their type has the column added empty. The entity
    /// row's type is its last writer's, so only that document reports it; an earlier contributor,
    /// which may have written the entity through a mind map, reports no type.
    /// </remarks>
    [Fact]
    public async Task AContributionStoredWithoutItsTypeReportsTheEntityRowsTypeOnlyForTheRowsSource()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), $"ragnet-contributions-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new SqliteGraphStore(file))
            {
                await store.AddEntitiesAsync(
                    [new GraphEntity("Acme", "mind_map_node", "a node") { SourceDocumentId = "docA", SourceChunkIds = ["docA_0"] }], ct);
                await store.AddEntitiesAsync([Entity("Acme", "from docB", "docB")], ct);
            }

            await using (var connection = new SqliteConnection($"Data Source={file}"))
            {
                await connection.OpenAsync(ct);
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE entity_contributions SET type = NULL";
                Assert.Equal(2, await cmd.ExecuteNonQueryAsync(ct));
            }

            await using (var store = new SqliteGraphStore(file))
            {
                Assert.Equal([new GraphContribution("Acme", null)], await store.GetDocumentContributionsAsync("docA", ct));
                Assert.Equal([new GraphContribution("Acme", "Organization")], await store.GetDocumentContributionsAsync("docB", ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>Writes the schema and rows the store wrote between #1111 and #1112.</summary>
    private static async Task WriteLegacyDatabaseAsync(string file)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection($"Data Source={file}");
        await connection.OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE entities (
                name TEXT PRIMARY KEY, display_name TEXT, type TEXT NOT NULL, description TEXT NOT NULL,
                page_rank REAL DEFAULT 0, source_document_id TEXT, source_chunk_ids TEXT);
            CREATE TABLE relationships (
                id INTEGER PRIMARY KEY AUTOINCREMENT, source_entity TEXT NOT NULL, target_entity TEXT NOT NULL,
                source_display TEXT, target_display TEXT, description TEXT NOT NULL, weight REAL DEFAULT 1.0,
                source_document_id TEXT, source_chunk_ids TEXT);
            CREATE TABLE communities (id INTEGER NOT NULL, level INTEGER NOT NULL, report_summary TEXT);
            CREATE TABLE community_members (community_id INTEGER NOT NULL, entity_name TEXT NOT NULL);
            INSERT INTO entities VALUES ('ACME', 'Acme', 'Organization', 'legacy text', 0, 'docA', '["docA_0"]');
            INSERT INTO entities VALUES ('LEGACY ONLY', 'Legacy Only', 'Organization', 'legacy', 0, 'docA', '["docA_1"]');
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync() => await _store.DisposeAsync();
}
