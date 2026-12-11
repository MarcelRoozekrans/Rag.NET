namespace Rag.NET.Graph;

/// <summary>Abstraction for storing and querying entity-relationship graphs.</summary>
public interface IGraphStore : IAsyncDisposable
{
    /// <summary>Add or merge entities into the store. Duplicate names merge descriptions.</summary>
    /// <remarks>
    /// <b>Merging means appending, so this is not the way to update an entity you already read.</b>
    /// Re-adding a row against itself concatenates its description onto a copy of itself. Callers
    /// holding entities that came out of <see cref="GetFullGraphAsync"/> and wanting to change one
    /// field want a targeted writer such as <see cref="SetPageRankScoresAsync"/>.
    /// </remarks>
    Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default);

    /// <summary>Set PageRank scores by entity name, leaving every other column untouched.</summary>
    /// <param name="scores">Scores by entity name; names not in the store are ignored.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <remarks>
    /// Exists because the alternative was <see cref="AddEntitiesAsync"/>, and community detection
    /// using it to persist scores appended every entity's description to itself once per run —
    /// which, as an ingestion behavior running per document, doubled them per document.
    /// </remarks>
    Task SetPageRankScoresAsync(
        IReadOnlyDictionary<string, double> scores, CancellationToken ct = default);

    /// <summary>Add relationships between entities.</summary>
    Task AddRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default);

    /// <summary>Get entities reachable from the given entity within the specified hop depth.</summary>
    Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(string entityName, int depth, CancellationToken ct = default);

    /// <summary>Get all relationships where the given entity is source or target.</summary>
    Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(string entityName, CancellationToken ct = default);

    /// <summary>Replace all community assignments with the provided list.</summary>
    Task SetCommunitiesAsync(IReadOnlyList<Community> communities, CancellationToken ct = default);

    /// <summary>Get all communities that contain the given entity.</summary>
    Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(string entityName, CancellationToken ct = default);

    /// <summary>Fetches entities by name, skipping names the store does not hold.</summary>
    /// <remarks>
    /// <para>
    /// GraphRAG's local search selects entities by searching their embeddings and then needs the
    /// <i>merged</i> entity behind each hit — the union of its source chunks and the description
    /// assembled across every document that mentioned it. The embedded chunk carries only the view
    /// one document's extraction produced, so it cannot stand in for the row.
    /// </para>
    /// <para>
    /// <b>The default implementation loads the entire graph and filters it, and stores should
    /// override it.</b> That is correct at any size and ruinous past a few thousand entities — a
    /// per-query whole-graph read is exactly the cost #300 removed from ingestion. It is a default
    /// rather than a required member so that implementations outside this repository keep
    /// compiling and keep working, slowly, rather than breaking.
    /// </para>
    /// </remarks>
    /// <param name="names">Entity names, in any casing.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The entities that exist, in unspecified order.</returns>
    async Task<IReadOnlyList<GraphEntity>> GetEntitiesAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(names);

        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var graph = await GetFullGraphAsync(ct).ConfigureAwait(false);
        var found = new List<GraphEntity>(names.Count);

        for (var i = 0; i < graph.Entities.Count; i++)
        {
            if (wanted.Contains(graph.Entities[i].Name))
            {
                found.Add(graph.Entities[i]);
            }
        }

        return found;
    }

    /// <summary>Counts each named entity's relationships — its degree in the whole graph.</summary>
    /// <remarks>
    /// <para>
    /// Upstream calls this an entity's <c>rank</c>, and a relationship's rank is the sum of its two
    /// endpoints' degrees — the value local search ranks its relationship table by. It has to be a
    /// whole-graph degree: counting only edges that touch the selected entities gives a different
    /// number and a different table.
    /// </para>
    /// <para>
    /// The default answers one query per name via <see cref="GetRelationshipsAsync"/>. Correct, and
    /// worth overriding with a single grouped count.
    /// </para>
    /// </remarks>
    /// <param name="names">Entity names, in any casing.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Degree by entity name; a name with no relationships maps to 0.</returns>
    async Task<IReadOnlyDictionary<string, int>> GetDegreesAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(names);

        var degrees = new Dictionary<string, int>(names.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Count; i++)
        {
            var relationships = await GetRelationshipsAsync(names[i], ct).ConfigureAwait(false);
            degrees[names[i]] = relationships.Count;
        }

        return degrees;
    }

    /// <summary>Gets every relationship touching any of the named entities, without duplicates.</summary>
    /// <remarks>
    /// The batch form matters because local search asks about ten to twenty entities at once, and
    /// an edge between two of them is one relationship rather than two. The default loops
    /// <see cref="GetRelationshipsAsync"/> and de-duplicates on the endpoints and description,
    /// which a store with a real <c>IN</c> clause should replace.
    /// </remarks>
    /// <param name="names">Entity names, in any casing.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The relationships, each once.</returns>
    async Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(names);

        // Provenance is part of the key: two rows with the same endpoints and description from
        // different chunks are two relationships, and the access check in GraphRAG (#1111) has to
        // see both sets of source chunks. Only the same row reached through both endpoints collapses.
        var seen = new HashSet<(string, string, string, string?, string)>();
        var found = new List<GraphRelationship>();

        for (var i = 0; i < names.Count; i++)
        {
            var relationships = await GetRelationshipsAsync(names[i], ct).ConfigureAwait(false);
            for (var j = 0; j < relationships.Count; j++)
            {
                var rel = relationships[j];
                if (seen.Add((rel.SourceEntity, rel.TargetEntity, rel.Description, rel.SourceDocumentId,
                        string.Join(",", rel.SourceChunkIds))))
                {
                    found.Add(rel);
                }
            }
        }

        return found;
    }

    /// <summary>Gets every community containing any of the named entities, without duplicates.</summary>
    /// <remarks>
    /// A community holding several of the selected entities is returned once. Which one, and how
    /// many of them it holds, is the caller's ordering key — local search ranks reports by exactly
    /// that count — so returning the community twice would double it.
    /// </remarks>
    /// <param name="names">Entity names, in any casing.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The communities, each once.</returns>
    async Task<IReadOnlyList<Community>> GetCommunitiesForEntitiesAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(names);

        var byId = new Dictionary<int, Community>();
        for (var i = 0; i < names.Count; i++)
        {
            var communities = await GetCommunitiesForEntityAsync(names[i], ct).ConfigureAwait(false);
            for (var j = 0; j < communities.Count; j++)
            {
                _ = byId.TryAdd(communities[j].Id, communities[j]);
            }
        }

        return byId.Values.ToList();
    }

    /// <summary>Gets communities by id, skipping ids the store does not hold.</summary>
    /// <remarks>
    /// <para>
    /// Global search needs it to check a community-report chunk before the report reaches a
    /// prompt (#1111). The chunk names its community by id, and the community's members are what
    /// lead back to the documents the report was written from.
    /// </para>
    /// <para>
    /// <b>The default loads the whole graph and filters it.</b> Stores should override it, for the
    /// same reason as <see cref="GetEntitiesAsync"/>.
    /// </para>
    /// </remarks>
    /// <param name="ids">Community ids.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The communities that exist, each once, in unspecified order.</returns>
    async Task<IReadOnlyList<Community>> GetCommunitiesAsync(
        IReadOnlyCollection<int> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var wanted = new HashSet<int>(ids);
        var graph = await GetFullGraphAsync(ct).ConfigureAwait(false);
        var found = new List<Community>(wanted.Count);

        for (var i = 0; i < graph.Communities.Count; i++)
        {
            if (wanted.Remove(graph.Communities[i].Id))
            {
                found.Add(graph.Communities[i]);
            }
        }

        return found;
    }

    /// <summary>Gets the entities one document contributed to the graph, each with the type it gave.</summary>
    /// <remarks>
    /// <para>
    /// GraphRAG's re-index asks this when a document has no graph chunks, to tell chunks that were
    /// lost from chunks that never existed (#1197). An entity several documents extracted is one
    /// row naming only its last writer, so the full graph cannot answer for the others.
    /// </para>
    /// <para>
    /// <b>The default implementation is coarse.</b> It reads the whole graph and returns the
    /// entities whose <see cref="GraphEntity.SourceDocumentId"/> is the document, so a document
    /// whose entities were all merged into rows another document wrote last contributed nothing.
    /// <see cref="SqliteGraphStore"/> overrides it with the contributions it keeps per document. It
    /// is a default rather than a required member so that implementations outside this repository
    /// keep compiling.
    /// </para>
    /// </remarks>
    /// <param name="documentId">The document.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The contributions, each entity once, in unspecified order; empty for an unknown document.</returns>
    async Task<IReadOnlyList<GraphContribution>> GetDocumentContributionsAsync(
        string documentId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);

        var graph = await GetFullGraphAsync(ct).ConfigureAwait(false);
        var found = new List<GraphContribution>();

        for (var i = 0; i < graph.Entities.Count; i++)
        {
            var entity = graph.Entities[i];
            if (string.Equals(entity.SourceDocumentId, documentId, StringComparison.Ordinal))
            {
                found.Add(new GraphContribution(entity.Name, entity.Type));
            }
        }

        return found;
    }

    /// <summary>Load the complete graph — all entities, relationships, and communities.</summary>
    Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default);

    /// <summary>Gets the graph version, or <see langword="null"/> when the store keeps none.</summary>
    /// <remarks>
    /// <para>
    /// The version moves with every write to entities, relationships or their provenance, in the
    /// same transaction as the write, and is persisted. Derived writes, page-rank scores and
    /// communities, leave it alone. GraphRAG compares versions to order detection runs against each
    /// other and against removals across store instances and processes (#1129).
    /// </para>
    /// <para>
    /// A store that returns <see langword="null"/>, the default, keeps no version. GraphRAG then
    /// orders runs in memory, per store instance, and does not call the other members below.
    /// </para>
    /// </remarks>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The version, or <see langword="null"/>.</returns>
    Task<long?> GetGraphVersionAsync(CancellationToken ct = default) => Task.FromResult<long?>(null);

    /// <summary>Replaces the communities in one conditional write, under a new generation.</summary>
    /// <remarks>
    /// Refused with <see cref="CommunityCommitOutcome.Superseded"/> when the communities in the
    /// store were built from a graph version newer than <paramref name="builtFromVersion"/>, and with
    /// <see cref="CommunityCommitOutcome.GraphChanged"/> when the graph version is no longer
    /// <paramref name="checkedAtVersion"/>. Both checks and the write are one transaction, so no
    /// other commit or graph write, through any instance, can land between them. Only called on a
    /// store whose <see cref="GetGraphVersionAsync"/> returns a version.
    /// </remarks>
    /// <param name="communities">The run's communities, with their reports.</param>
    /// <param name="builtFromVersion">The version of the snapshot the run detected over.</param>
    /// <param name="checkedAtVersion">The version at which the caller last checked the graph.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>The outcome, and the generation when committed.</returns>
    Task<CommunityCommit> CommitCommunitiesAsync(
        IReadOnlyList<Community> communities, long builtFromVersion, long checkedAtVersion, CancellationToken ct = default) =>
        throw new NotSupportedException("This graph store keeps no graph version.");

    /// <summary>Gets the state of the community report set, or <see langword="null"/> when the store keeps none.</summary>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The state, or <see langword="null"/>.</returns>
    Task<ReportPublicationState?> GetReportPublicationAsync(CancellationToken ct = default) =>
        Task.FromResult<ReportPublicationState?>(null);

    /// <summary>Records that a generation's report set is stored, if it is still the current generation.</summary>
    /// <remarks>
    /// Clears the retry mark of <see cref="MarkReportsDueAsync"/> when the generation was built from
    /// the marked version or a newer one.
    /// </remarks>
    /// <param name="generation">The generation whose report chunks are stored.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns><see langword="false"/> when a newer generation has been committed since.</returns>
    Task<bool> MarkReportsPublishedAsync(long generation, CancellationToken ct = default) =>
        throw new NotSupportedException("This graph store keeps no graph version.");

    /// <summary>Records that these generations' report chunks have been deleted.</summary>
    /// <param name="generations">The generations.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task that completes when recorded.</returns>
    Task MarkReportsRetiredAsync(IReadOnlyList<long> generations, CancellationToken ct = default) =>
        throw new NotSupportedException("This graph store keeps no graph version.");

    /// <summary>Makes a report publication due until one built from <paramref name="version"/> or later is published.</summary>
    /// <remarks>
    /// A detection run refused because the graph changed under it records the version it was
    /// refused at, so the next ingest detects again, also when the change left every report in place.
    /// </remarks>
    /// <param name="version">The graph version the run was refused at.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task that completes when recorded.</returns>
    Task MarkReportsDueAsync(long version, CancellationToken ct = default) =>
        throw new NotSupportedException("This graph store keeps no graph version.");

    /// <summary>Delete all entities and relationships originating from the given document.</summary>
    Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default);

    /// <summary>
    /// Removes what one document contributed to the graph, and drops the report of every community
    /// that held any of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// GraphRAG calls this before it extracts a document, so a re-ingest replaces the document's
    /// graph data instead of adding to it, and when a document is deleted (#1112). An entity other
    /// documents also mention stays, with only their text and source chunks; an entity only this
    /// document mentioned goes. The document's relationships go.
    /// </para>
    /// <para>
    /// A community report was written from its members' descriptions, so once one of them changes
    /// the report may quote text that is gone. Its report is set to <see langword="null"/> without
    /// a model call, and GraphRAG's community detection writes a new one on the next ingest.
    /// </para>
    /// <para>
    /// <b>The default implementation is coarse.</b> It reads the whole graph, delegates to
    /// <see cref="DeleteByDocumentIdAsync"/>, whose meaning for a merged entity is up to the store,
    /// and rewrites the communities. <see cref="SqliteGraphStore"/> overrides it with removal that
    /// keeps every other document's part of a merged entity. It is a default rather than a
    /// required member so that implementations outside this repository keep compiling.
    /// </para>
    /// <para>Idempotent: a document the store never held removes nothing.</para>
    /// </remarks>
    /// <param name="documentId">The document being deleted or re-ingested.</param>
    /// <param name="ct">Cancels the removal.</param>
    /// <returns>The ids of the communities whose report was dropped.</returns>
    async Task<IReadOnlyList<int>> RemoveDocumentAsync(string documentId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);

        var graph = await GetFullGraphAsync(ct).ConfigureAwait(false);
        var touched = new HashSet<string>(GraphNames.Comparer);

        for (var i = 0; i < graph.Entities.Count; i++)
        {
            if (string.Equals(graph.Entities[i].SourceDocumentId, documentId, StringComparison.Ordinal))
            {
                _ = touched.Add(graph.Entities[i].Name);
            }
        }

        for (var i = 0; i < graph.Relationships.Count; i++)
        {
            var relationship = graph.Relationships[i];
            if (string.Equals(relationship.SourceDocumentId, documentId, StringComparison.Ordinal))
            {
                _ = touched.Add(relationship.SourceEntity);
                _ = touched.Add(relationship.TargetEntity);
            }
        }

        var dropped = new List<int>();
        var communities = new List<Community>(graph.Communities.Count);
        for (var i = 0; i < graph.Communities.Count; i++)
        {
            var community = graph.Communities[i];
            if (community.ReportSummary is not null && touched.Overlaps(community.MemberEntities))
            {
                dropped.Add(community.Id);
                community = community with { ReportSummary = null };
            }

            communities.Add(community);
        }

        // Reports first: if this write fails the document is still there, so a retry finds what it
        // touched and clears them again. Deleting first would leave a retry nothing to find.
        if (dropped.Count > 0)
        {
            await SetCommunitiesAsync(communities, ct).ConfigureAwait(false);
        }

        await DeleteByDocumentIdAsync(documentId, ct).ConfigureAwait(false);

        return dropped;
    }
}
