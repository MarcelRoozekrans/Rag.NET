using Rag.NET.Graph;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>
/// Leads graph items back to the document chunks they were extracted from, and judges each item
/// by what the retrieval guards decided about those chunks (#1111).
/// </summary>
/// <remarks>
/// <para>
/// An entity is judged by its own source chunks. A relationship is judged by its own source chunks
/// or, when it recorded none, by both endpoints: the chunk it came from mentions both, so it is
/// among each endpoint's sources. A community is judged by every member and by every relationship
/// between two members, because its report was written from both. In each case one denied source
/// denies the item, because a merged description or a report holds text from all of them.
/// </para>
/// <para>
/// A permitted item carries every source it was judged by, so its own text can be inspected under
/// each source's metadata rather than under one representative's.
/// </para>
/// </remarks>
internal sealed class GraphProvenance
{
    /// <summary>The document a community report is presented under, since no one document wrote it.</summary>
    private const string ReportDocumentId = "graphrag://community-report";

    private readonly Dictionary<string, GraphEntity> _entities;
    private readonly IReadOnlyList<GraphRelationship> _relationships;
    private readonly CheckedSources _sources;

    private GraphProvenance(
        Dictionary<string, GraphEntity> entities, IReadOnlyList<GraphRelationship> relationships, CheckedSources sources)
    {
        _entities = entities;
        _relationships = relationships;
        _sources = sources;
    }

    /// <summary>The source chunks the caller may see.</summary>
    public CheckedSources Sources => _sources;

    /// <summary>Reads the entities, relationships and source chunks needed to judge a set of graph items.</summary>
    /// <param name="guard">Runs the retrieval guards over the source chunks.</param>
    /// <param name="graphStore">Where entities and relationships not already in hand are read from.</param>
    /// <param name="entities">Entities already read.</param>
    /// <param name="relationships">Relationships to be judged.</param>
    /// <param name="communities">Communities to be judged.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The provenance, ready to judge items.</returns>
    public static async Task<GraphProvenance> LoadAsync(
        GraphContextGuard guard,
        IGraphStore graphStore,
        IReadOnlyList<GraphEntity> entities,
        IReadOnlyList<GraphRelationship> relationships,
        IReadOnlyList<Community> communities,
        CancellationToken ct)
    {
        var members = communities.SelectMany(c => c.MemberEntities).Distinct(GraphNames.Comparer).ToList();

        // A report is written from the relationships between its members as well as from the
        // members, so those relationships are judged with the community.
        IReadOnlyList<GraphRelationship> internalRelationships = members.Count > 0
            ? await graphStore.GetRelationshipsAsync(members, ct).ConfigureAwait(false)
            : [];

        var allRelationships = relationships.Concat(internalRelationships).ToList();

        var known = new Dictionary<string, GraphEntity>(GraphNames.Comparer);
        foreach (var entity in entities)
        {
            known[entity.Name] = entity;
        }

        var missing = allRelationships
            .Where(r => r.SourceChunkIds.Count == 0)
            .SelectMany(r => new[] { r.SourceEntity, r.TargetEntity })
            .Concat(members)
            .Where(name => !known.ContainsKey(name))
            .Distinct(GraphNames.Comparer)
            .ToList();

        if (missing.Count > 0)
        {
            foreach (var entity in await graphStore.GetEntitiesAsync(missing, ct).ConfigureAwait(false))
            {
                known[entity.Name] = entity;
            }
        }

        var sources = await guard.CheckSourcesAsync(
            known.Values.SelectMany(e => e.SourceChunkIds).Concat(allRelationships.SelectMany(r => r.SourceChunkIds)),
            ct).ConfigureAwait(false);

        return new GraphProvenance(known, internalRelationships, sources);
    }

    /// <summary>Judges an entity by its own source chunks.</summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The verdict, and every source when permitted.</returns>
    public (GraphItemAccess Access, IReadOnlyList<TextChunk> Sources) JudgeEntity(GraphEntity entity)
    {
        var access = _sources.Judge(entity.SourceChunkIds, out var sources);
        return (access, sources);
    }

    /// <summary>Judges a relationship by its own source chunks, or by both endpoints when it has none.</summary>
    /// <param name="relationship">The relationship.</param>
    /// <returns>The verdict, and every source when permitted.</returns>
    public (GraphItemAccess Access, IReadOnlyList<TextChunk> Sources) JudgeRelationship(GraphRelationship relationship)
    {
        if (relationship.SourceChunkIds.Count > 0)
        {
            var access = _sources.Judge(relationship.SourceChunkIds, out var sources);
            return (access, sources);
        }

        return Combine([JudgeName(relationship.SourceEntity), JudgeName(relationship.TargetEntity)]);
    }

    /// <summary>Judges a community by every member and every relationship between two members.</summary>
    /// <param name="community">The community.</param>
    /// <returns>The verdict, and every source when permitted.</returns>
    public (GraphItemAccess Access, IReadOnlyList<TextChunk> Sources) JudgeCommunity(Community community)
    {
        if (community.MemberEntities.Count == 0)
        {
            return (GraphItemAccess.Uncheckable, []);
        }

        var memberSet = new HashSet<string>(community.MemberEntities, GraphNames.Comparer);
        var verdicts = community.MemberEntities.Select(JudgeName).ToList();
        foreach (var rel in _relationships)
        {
            if (memberSet.Contains(rel.SourceEntity) && memberSet.Contains(rel.TargetEntity))
            {
                verdicts.Add(JudgeRelationship(rel));
            }
        }

        var (access, sources) = Combine(verdicts);
        if (access != GraphItemAccess.Permitted)
        {
            return (access, sources);
        }

        // The report is also inspected as the report chunk it is stored as, ahead of its sources,
        // so a guard keyed on the report's own metadata applies to it.
        var report = new TextChunk
        {
            Text = community.ReportSummary ?? string.Empty,
            DocumentId = new DocumentId(ReportDocumentId),
            ChunkIndex = 0,
            Metadata = CommunityDetectionBehavior.ReportMetadata(community),
        };

        return (access, [report, .. sources]);
    }

    /// <summary>Combines verdicts: denied beats uncheckable, and both beat permitted.</summary>
    /// <param name="verdicts">The verdicts of everything an item was written from.</param>
    /// <returns>The most restrictive verdict, with every source when it is permitted.</returns>
    private static (GraphItemAccess Access, IReadOnlyList<TextChunk> Sources) Combine(
        List<(GraphItemAccess Access, IReadOnlyList<TextChunk> Sources)> verdicts)
    {
        if (verdicts.Exists(v => v.Access == GraphItemAccess.Denied))
        {
            return (GraphItemAccess.Denied, []);
        }

        if (verdicts.Exists(v => v.Access == GraphItemAccess.Uncheckable))
        {
            return (GraphItemAccess.Uncheckable, []);
        }

        // One chunk can be the source of several members or relationships. Inspecting it once is
        // enough: a guard sees the same chunk, with the same identity, every time.
        var sources = new List<TextChunk>();
        var seen = new HashSet<(string, int)>();
        foreach (var verdict in verdicts)
        {
            foreach (var source in verdict.Sources)
            {
                if (seen.Add((source.DocumentId.Value, source.ChunkIndex)))
                {
                    sources.Add(source);
                }
            }
        }

        return (GraphItemAccess.Permitted, sources);
    }

    private (GraphItemAccess Access, IReadOnlyList<TextChunk> Sources) JudgeName(string name) =>
        _entities.TryGetValue(name, out var entity) ? JudgeEntity(entity) : (GraphItemAccess.Uncheckable, []);
}
