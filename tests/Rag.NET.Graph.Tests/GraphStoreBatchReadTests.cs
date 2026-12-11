using Rag.NET.Graph;
using Xunit;

namespace Rag.NET.Graph.Tests;

/// <summary>
/// Covers the batch reads local search assembles its context from, and — the point of the file —
/// that <see cref="SqliteGraphStore"/>'s overrides agree with the interface defaults they replace.
/// </summary>
/// <remarks>
/// <para>
/// Each of <c>GetEntitiesAsync</c>, <c>GetDegreesAsync</c>, the batch <c>GetRelationshipsAsync</c>
/// and <c>GetCommunitiesForEntitiesAsync</c> ships twice: a default on <see cref="IGraphStore"/>
/// that is correct and slow, so implementations outside this repository keep working, and a real
/// query on the SQLite store. Two implementations of one contract disagree unless something checks,
/// and the disagreement would be silent — a context assembled from slightly different material,
/// with nothing to compare it against.
/// </para>
/// <para>
/// So <see cref="DefaultShim"/> forces the defaults to run against the same database and the
/// results are compared. It is the whole reason for the shim.
/// </para>
/// </remarks>
public sealed class GraphStoreBatchReadTests
{
    /// <summary>Seeds a small graph: three connected entities, one isolated, one community.</summary>
    /// <returns>The store.</returns>
    private static async Task<SqliteGraphStore> SeedAsync()
    {
        var store = new SqliteGraphStore(":memory:");
        var ct = TestContext.Current.CancellationToken;

        await store.AddEntitiesAsync(
        [
            new GraphEntity("Ångström", "Person", "Swedish physicist") { SourceChunkIds = ["doc1_0"] },
            new GraphEntity("Kelvin", "Person", "British physicist") { SourceChunkIds = ["doc1_1"] },
            new GraphEntity("Spectroscopy", "Field", "Study of spectra") { SourceChunkIds = ["doc1_0"] },
            new GraphEntity("Unrelated", "Thing", "Connected to nothing"),
        ], ct);

        await store.AddRelationshipsAsync(
        [
            new GraphRelationship("Ångström", "Kelvin", "corresponded with")
            {
                SourceChunkIds = ["doc1_0"],
            },
            new GraphRelationship("Ångström", "Spectroscopy", "founded"),
            new GraphRelationship("Kelvin", "Thermodynamics", "defined"),
        ], ct);

        await store.SetCommunitiesAsync(
        [
            new Community(1, 0, ["Ångström", "Kelvin"], "Nineteenth-century physicists"),
            new Community(2, 0, ["Unrelated"], "Something else"),
        ], ct);

        return store;
    }

    [Fact]
    public async Task EntitiesComeBackByNameInAnyCasing()
    {
        await using var store = await SeedAsync();

        var found = await store.GetEntitiesAsync(
            ["ÅNGSTRÖM", "kelvin", "NotThere"], TestContext.Current.CancellationToken);

        Assert.Equal(2, found.Count);

        // Display spelling, not the folded key — the property #299 exists to hold.
        Assert.Contains(found, e => string.Equals(e.Name, "Ångström", StringComparison.Ordinal));
        Assert.Contains(found, e => string.Equals(e.Name, "Kelvin", StringComparison.Ordinal));
    }

    /// <remarks>
    /// The merged row, with its source chunks, is what local search needs — the embedded entity
    /// chunk carries only the view one document's extraction produced.
    /// </remarks>
    [Fact]
    public async Task AFetchedEntityCarriesItsSourceChunks()
    {
        await using var store = await SeedAsync();

        var found = await store.GetEntitiesAsync(["Ångström"], TestContext.Current.CancellationToken);

        Assert.Equal(["doc1_0"], Assert.Single(found).SourceChunkIds, StringComparer.Ordinal);
    }

    /// <remarks>
    /// Degree counts relationships at <i>either</i> endpoint. Ångström has two, Kelvin two (one of
    /// them shared with Ångström), and an entity with none reports 0 rather than being omitted.
    /// </remarks>
    /// <remarks>
    /// #1111: a merge appends the new description, so the row must keep every chunk whose text it
    /// holds. Replacing the ids let a description written partly from a restricted chunk be judged
    /// by the later, permitted chunk alone.
    /// </remarks>
    [Fact]
    public async Task AMergedEntityKeepsTheSourceChunksOfEveryExtraction()
    {
        await using var store = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;

        await store.AddEntitiesAsync(
            [new GraphEntity("KELVIN", "Person", "Defined absolute zero") { SourceChunkIds = ["doc2_4", "doc1_1"] }], ct);
        await store.AddEntitiesAsync([new GraphEntity("Kelvin", "Person", "No provenance")], ct);

        var kelvin = Assert.Single(await store.GetEntitiesAsync(["Kelvin"], ct));
        // The unsourced merge keeps the ids and adds the marker; see AMergeOfUnsourcedTextMarksTheEntity.
        Assert.Equal(["doc1_1", "doc2_4", SqliteGraphStore.UnsourcedChunkId], kelvin.SourceChunkIds);
    }

    /// <remarks>
    /// #1111: text merged in without sources, or a row without sources merged with sourced text,
    /// leaves a description the listed chunks did not write. The row is marked, so a reader that
    /// checks provenance cannot judge it by the sourced part alone. Both merge orders are covered.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMergeOfUnsourcedTextMarksTheEntity(bool sourcedFirst)
    {
        await using var store = new SqliteGraphStore(":memory:");
        var ct = TestContext.Current.CancellationToken;
        var sourced = new GraphEntity("Kelvin", "Person", "Sourced") { SourceChunkIds = ["doc1_1"] };
        var unsourced = new GraphEntity("Kelvin", "mind_map_node", "Unsourced");

        await store.AddEntitiesAsync([sourcedFirst ? sourced : unsourced], ct);
        await store.AddEntitiesAsync([sourcedFirst ? unsourced : sourced], ct);

        var kelvin = Assert.Single(await store.GetEntitiesAsync(["Kelvin"], ct));
        Assert.Equal(["doc1_1", SqliteGraphStore.UnsourcedChunkId], kelvin.SourceChunkIds);
    }

    [Fact]
    public async Task ANewEntityWithoutSourcesIsNotMarked()
    {
        await using var store = new SqliteGraphStore(":memory:");
        var ct = TestContext.Current.CancellationToken;

        await store.AddEntitiesAsync([new GraphEntity("Kelvin", "Person", "Unsourced")], ct);

        Assert.Empty(Assert.Single(await store.GetEntitiesAsync(["Kelvin"], ct)).SourceChunkIds);
    }

    /// <remarks>
    /// #1111: a document id may contain a comma. Stored comma-joined, <c>public_0,secret_0</c> read
    /// back as two ids naming other documents, and the guard checked those instead.
    /// </remarks>
    [Fact]
    public async Task ASourceChunkIdContainingACommaRoundTripsWhole()
    {
        await using var store = new SqliteGraphStore(":memory:");
        var ct = TestContext.Current.CancellationToken;

        await store.AddEntitiesAsync(
            [new GraphEntity("Kelvin", "Person", "Text") { SourceChunkIds = ["public_0,secret_0"] }], ct);
        await store.AddRelationshipsAsync(
            [new GraphRelationship("Kelvin", "Ångström", "met") { SourceChunkIds = ["public_0,secret_0"] }], ct);

        Assert.Equal(["public_0,secret_0"], Assert.Single(await store.GetEntitiesAsync(["Kelvin"], ct)).SourceChunkIds);
        Assert.Equal(["public_0,secret_0"], Assert.Single(await store.GetRelationshipsAsync(["Kelvin"], ct)).SourceChunkIds);
    }

    /// <remarks>
    /// Rows written before #1111 hold a comma-joined list, and must still read, including one whose
    /// first document id starts with <c>[</c>: parsing that as JSON threw during the startup
    /// migration and stopped the store from opening.
    /// </remarks>
    [Theory]
    [InlineData("doc1_0,doc2_3", new[] { "doc1_0", "doc2_3" })]
    [InlineData("[notes_0,doc2_3", new[] { "[notes_0", "doc2_3" })]
    [InlineData("[notes]_0", new[] { "[notes]_0" })]
    public async Task ARowWrittenInTheOldCommaJoinedFormStillReads(string stored, string[] expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"graph-{Guid.NewGuid():N}.db");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await using (var store = new SqliteGraphStore(path))
            {
                await store.AddEntitiesAsync([new GraphEntity("Kelvin", "Person", "Text") { SourceChunkIds = ["x_0"] }], ct);
            }

            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE entities SET source_chunk_ids = $ids";
                cmd.Parameters.AddWithValue("$ids", stored);
                cmd.ExecuteNonQuery();
            }

            await using (var store = new SqliteGraphStore(path))
            {
                Assert.Equal(expected, Assert.Single(await store.GetEntitiesAsync(["Kelvin"], ct)).SourceChunkIds);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DegreeCountsBothEndpointsAndReportsZeroRatherThanNothing()
    {
        await using var store = await SeedAsync();

        var degrees = await store.GetDegreesAsync(
            ["Ångström", "Kelvin", "Unrelated"], TestContext.Current.CancellationToken);

        Assert.Equal(2, degrees["Ångström"]);
        Assert.Equal(2, degrees["Kelvin"]);
        Assert.Equal(0, degrees["Unrelated"]);
    }

    /// <remarks>
    /// An edge between two of the requested entities is one relationship, not two. The per-name
    /// default finds it twice and de-duplicates; the batch query returns it once to begin with, and
    /// both must agree — a doubled edge would double its endpoint's apparent connectivity.
    /// </remarks>
    [Fact]
    public async Task AnEdgeBetweenTwoRequestedEntitiesIsReturnedOnce()
    {
        await using var store = await SeedAsync();

        var found = await store.GetRelationshipsAsync(
            ["Ångström", "Kelvin"], TestContext.Current.CancellationToken);

        Assert.Equal(3, found.Count);
        Assert.Single(found, r =>
            string.Equals(r.Description, "corresponded with", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RelationshipProvenanceSurvivesARoundTrip()
    {
        await using var store = await SeedAsync();

        var found = await store.GetRelationshipsAsync(
            ["Ångström"], TestContext.Current.CancellationToken);

        var corresponded = found.Single(r =>
            string.Equals(r.Description, "corresponded with", StringComparison.Ordinal));
        Assert.Equal(["doc1_0"], corresponded.SourceChunkIds, StringComparer.Ordinal);

        // And an edge written without provenance reads back empty rather than null.
        var founded = found.Single(r => string.Equals(r.Description, "founded", StringComparison.Ordinal));
        Assert.Empty(founded.SourceChunkIds);
    }

    /// <remarks>
    /// A community holding several requested entities is returned once. Local search ranks reports
    /// by how many selected entities each community holds, and it counts that itself from the
    /// members — a duplicated community would be counted twice.
    /// </remarks>
    [Fact]
    public async Task ACommunityHoldingSeveralRequestedEntitiesIsReturnedOnce()
    {
        await using var store = await SeedAsync();

        var found = await store.GetCommunitiesForEntitiesAsync(
            ["Ångström", "Kelvin"], TestContext.Current.CancellationToken);

        var community = Assert.Single(found);
        Assert.Equal(1, community.Id);
        Assert.Equal(2, community.MemberEntities.Count);
    }

    [Theory]
    [InlineData(0)]
    public async Task AnEmptyRequestIsAnEmptyAnswerRatherThanEverything(int _)
    {
        await using var store = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;

        Assert.Empty(await store.GetEntitiesAsync([], ct));
        Assert.Empty(await store.GetRelationshipsAsync([], ct));
        Assert.Empty(await store.GetCommunitiesForEntitiesAsync([], ct));
        Assert.Empty(await store.GetDegreesAsync([], ct));
        Assert.Empty(await store.GetCommunitiesAsync([], ct));
    }

    /// <remarks>
    /// Global search checks a report chunk by its community id (#1111), so the read has to return
    /// the members as well as the report, and skip an id the store no longer holds.
    /// </remarks>
    [Fact]
    public async Task CommunitiesComeBackByIdWithTheirMembers()
    {
        await using var store = await SeedAsync();

        var found = await store.GetCommunitiesAsync([1, 99], TestContext.Current.CancellationToken);

        var community = Assert.Single(found);
        Assert.Equal(1, community.Id);
        Assert.Equal("Nineteenth-century physicists", community.ReportSummary);
        Assert.Equal(2, community.MemberEntities.Count);
    }

    /// <remarks>
    /// <b>The reason this file exists.</b> Every batch read ships twice — a default on
    /// <see cref="IGraphStore"/> for implementations outside this repository, and a real query here.
    /// Nothing else compares them, and a divergence would show up as a context assembled from
    /// subtly different material with no baseline to notice against.
    /// </remarks>
    [Fact]
    public async Task TheSqliteOverridesAgreeWithTheInterfaceDefaultsTheyReplace()
    {
        await using var store = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var names = new[] { "Ångström", "Kelvin", "Unrelated", "NotThere" };

        IGraphStore viaDefaults = new DefaultShim(store);

        Assert.Equal(
            (await store.GetEntitiesAsync(names, ct)).Select(e => e.Name).Order(StringComparer.Ordinal),
            (await viaDefaults.GetEntitiesAsync(names, ct)).Select(e => e.Name).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);

        Assert.Equal(
            await store.GetDegreesAsync(names, ct),
            await viaDefaults.GetDegreesAsync(names, ct));

        Assert.Equal(
            (await store.GetRelationshipsAsync(names, ct)).Select(r => r.Description).Order(StringComparer.Ordinal),
            (await viaDefaults.GetRelationshipsAsync(names, ct)).Select(r => r.Description).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);

        Assert.Equal(
            (await store.GetCommunitiesForEntitiesAsync(names, ct)).Select(c => c.Id).Order(),
            (await viaDefaults.GetCommunitiesForEntitiesAsync(names, ct)).Select(c => c.Id).Order());

        int[] ids = [1, 2, 99];
        Assert.Equal(
            (await store.GetCommunitiesAsync(ids, ct)).Select(c => (c.Id, c.ReportSummary, c.MemberEntities.Count)).Order(),
            (await viaDefaults.GetCommunitiesAsync(ids, ct)).Select(c => (c.Id, c.ReportSummary, c.MemberEntities.Count)).Order());
    }

    /// <remarks>
    /// The default reads only the source document id each row keeps, so the two agree for the last
    /// writer of every entity and differ only where the override is the point: an earlier
    /// contributor of a merged entity, which the default cannot see (#1197).
    /// </remarks>
    [Fact]
    public async Task TheContributionDefaultAgreesWithTheOverrideForTheLastWriterAndMissesEarlierOnes()
    {
        await using var store = new SqliteGraphStore(":memory:");
        var ct = TestContext.Current.CancellationToken;
        await store.AddEntitiesAsync(
        [
            new GraphEntity("Acme", "Organization", "from docA") { SourceDocumentId = "docA", SourceChunkIds = ["docA_0"] },
            new GraphEntity("Alpha", "Field", "only docA") { SourceDocumentId = "docA", SourceChunkIds = ["docA_1"] },
        ], ct);
        await store.AddEntitiesAsync(
            [new GraphEntity("Acme", "Organization", "from docB") { SourceDocumentId = "docB", SourceChunkIds = ["docB_0"] }], ct);

        IGraphStore viaDefaults = new DefaultShim(store);

        Assert.Equal(
            await store.GetDocumentContributionsAsync("docB", ct),
            await viaDefaults.GetDocumentContributionsAsync("docB", ct));
        Assert.Equal([new GraphContribution("Alpha", "Field")], await viaDefaults.GetDocumentContributionsAsync("docA", ct));
        Assert.Equal(2, (await store.GetDocumentContributionsAsync("docA", ct)).Count);
        Assert.Empty(await viaDefaults.GetDocumentContributionsAsync("unknown", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => viaDefaults.GetDocumentContributionsAsync("", ct));
    }

    /// <remarks>
    /// #1111: two relationships with the same endpoints and description from different chunks are
    /// two relationships. The default batch read collapsed them, so the access check saw only one
    /// set of source chunks; it now agrees with the SQLite read, which returns every row.
    /// </remarks>
    [Fact]
    public async Task TheDefaultBatchReadKeepsRelationshipsThatDifferOnlyInProvenance()
    {
        await using var store = await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await store.AddRelationshipsAsync(
            [new GraphRelationship("Ångström", "Kelvin", "corresponded with") { SourceChunkIds = ["doc9_0"] }], ct);

        IGraphStore viaDefaults = new DefaultShim(store);
        var found = await viaDefaults.GetRelationshipsAsync(["Ångström", "Kelvin"], ct);

        var provenance = found
            .Where(r => string.Equals(r.Description, "corresponded with", StringComparison.Ordinal))
            .Select(r => string.Join(",", r.SourceChunkIds))
            .Order(StringComparer.Ordinal);
        Assert.Equal(["doc1_0", "doc9_0"], provenance, StringComparer.Ordinal);
    }

    /// <summary>
    /// Forwards only the per-entity reads, so the interface's default batch implementations are the
    /// ones that run.
    /// </summary>
    /// <remarks>
    /// A store cannot be made to use a default it has overridden, so reaching the defaults needs a
    /// type that does not override them. This is that type and nothing more.
    /// </remarks>
    /// <param name="inner">The real store.</param>
    internal sealed class DefaultShim(SqliteGraphStore inner) : IGraphStore
    {
        public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default) =>
            inner.AddEntitiesAsync(entities, ct);

        public Task SetPageRankScoresAsync(
            IReadOnlyDictionary<string, double> scores, CancellationToken ct = default) =>
            inner.SetPageRankScoresAsync(scores, ct);

        public Task AddRelationshipsAsync(
            IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default) =>
            inner.AddRelationshipsAsync(relationships, ct);

        public Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(
            string entityName, int depth, CancellationToken ct = default) =>
            inner.GetNeighborsAsync(entityName, depth, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
            string entityName, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(entityName, ct);

        public Task SetCommunitiesAsync(IReadOnlyList<Community> communities, CancellationToken ct = default) =>
            inner.SetCommunitiesAsync(communities, ct);

        public Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(
            string entityName, CancellationToken ct = default) =>
            inner.GetCommunitiesForEntityAsync(entityName, ct);

        public Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default) =>
            inner.GetFullGraphAsync(ct);

        /// <summary>Awaited before a delete is forwarded, to observe the state it starts from.</summary>
        public Func<Task>? BeforeDelete { get; init; }

        public async Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default)
        {
            if (BeforeDelete is not null)
            {
                await BeforeDelete();
            }

            await inner.DeleteByDocumentIdAsync(documentId, ct);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
