using Rag.NET.Graph;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>
/// Leads graph items back to the document chunks they were extracted from, and judges each item
/// by what the retrieval guards decided about those chunks (#1111).
/// </summary>
/// <remarks>
/// An entity is judged by its own source chunks. A relationship is judged by its own source chunks
/// or, when it recorded none, by both endpoints: the chunk it came from mentions both, so it is among
/// each endpoint's sources. A community is judged by every member. In each case one denied source
/// denies the item, because a merged description or a report holds text from all of them.
/// </remarks>
internal sealed class GraphProvenance
{
    private readonly Dictionary<string, GraphEntity> _entities;
    private readonly CheckedSources _sources;

    private GraphProvenance(Dictionary<string, GraphEntity> entities, CheckedSources sources)
    {
        _entities = entities;
        _sources = sources;
    }

    /// <summary>The source chunks the caller may see.</summary>
    public CheckedSources Sources => _sources;

    /// <summary>Reads the entities and source chunks needed to judge a set of graph items.</summary>
    /// <param name="guard">Runs the retrieval guards over the source chunks.</param>
    /// <param name="graphStore">Where entities not already in hand are read from.</param>
    /// <param name="known">Entities already read.</param>
    /// <param name="names">Further entities to read: endpoints and community members.</param>
    /// <param name="chunkIds">Further source chunks to check: those relationships recorded.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The provenance, ready to judge items.</returns>
    public static async Task<GraphProvenance> LoadAsync(
        GraphContextGuard guard,
        IGraphStore graphStore,
        IEnumerable<GraphEntity> known,
        IEnumerable<string> names,
        IEnumerable<string> chunkIds,
        CancellationToken ct)
    {
        var entities = new Dictionary<string, GraphEntity>(GraphNames.Comparer);
        foreach (var entity in known)
        {
            entities[entity.Name] = entity;
        }

        var missing = new HashSet<string>(GraphNames.Comparer);
        foreach (var name in names)
        {
            if (!entities.ContainsKey(name))
            {
                _ = missing.Add(name);
            }
        }

        if (missing.Count > 0)
        {
            foreach (var entity in await graphStore.GetEntitiesAsync([.. missing], ct).ConfigureAwait(false))
            {
                entities[entity.Name] = entity;
            }
        }

        var sources = await guard.CheckSourcesAsync(
            entities.Values.SelectMany(e => e.SourceChunkIds).Concat(chunkIds), ct).ConfigureAwait(false);

        return new GraphProvenance(entities, sources);
    }

    /// <summary>Judges an entity by its own source chunks.</summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The verdict, and the first permitted source when permitted.</returns>
    public (GraphItemAccess Access, TextChunk? Source) JudgeEntity(GraphEntity entity)
    {
        var access = _sources.Judge(entity.SourceChunkIds, out var first);
        return (access, first);
    }

    /// <summary>Judges a relationship by its own source chunks, or by both endpoints when it has none.</summary>
    /// <param name="relationship">The relationship.</param>
    /// <returns>The verdict, and the first permitted source when permitted.</returns>
    public (GraphItemAccess Access, TextChunk? Source) JudgeRelationship(GraphRelationship relationship)
    {
        if (relationship.SourceChunkIds.Count > 0)
        {
            var access = _sources.Judge(relationship.SourceChunkIds, out var first);
            return (access, first);
        }

        var source = JudgeName(relationship.SourceEntity);
        var target = JudgeName(relationship.TargetEntity);
        var both = Combine(source.Access, target.Access);
        return (both, both == GraphItemAccess.Permitted ? source.Source : null);
    }

    /// <summary>Judges a community by every member.</summary>
    /// <param name="community">The community.</param>
    /// <returns>The verdict, and the first permitted source when permitted.</returns>
    public (GraphItemAccess Access, TextChunk? Source) JudgeCommunity(Community community)
    {
        if (community.MemberEntities.Count == 0)
        {
            return (GraphItemAccess.Uncheckable, null);
        }

        var access = GraphItemAccess.Permitted;
        TextChunk? first = null;
        foreach (var member in community.MemberEntities)
        {
            var verdict = JudgeName(member);
            access = Combine(access, verdict.Access);
            first ??= verdict.Source;
        }

        return (access, access == GraphItemAccess.Permitted ? first : null);
    }

    /// <summary>Combines two verdicts: denied beats uncheckable, and both beat permitted.</summary>
    private static GraphItemAccess Combine(GraphItemAccess left, GraphItemAccess right) =>
        left == GraphItemAccess.Denied || right == GraphItemAccess.Denied ? GraphItemAccess.Denied
        : left == GraphItemAccess.Uncheckable || right == GraphItemAccess.Uncheckable ? GraphItemAccess.Uncheckable
        : GraphItemAccess.Permitted;

    private (GraphItemAccess Access, TextChunk? Source) JudgeName(string name) =>
        _entities.TryGetValue(name, out var entity) ? JudgeEntity(entity) : (GraphItemAccess.Uncheckable, null);
}
