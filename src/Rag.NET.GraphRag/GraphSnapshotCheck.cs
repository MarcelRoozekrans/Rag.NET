using Rag.NET.Graph;

namespace Rag.NET.GraphRag;

/// <summary>Checks that the text a detection run's reports were written from is still in the graph.</summary>
/// <remarks>
/// <para>
/// A run reads a snapshot, then spends minutes writing reports from it. If a document is removed
/// meanwhile, a report can quote text that is gone, and committing it would put that text back in
/// front of global search (#1112). This is checked under <see cref="GraphStoreGate"/>, just before
/// the commit.
/// </para>
/// <para>
/// <b>Additions pass, removals fail.</b> Ingests running alongside only append: an entity's
/// description grows at its end and relationships are added. A removal derives a description again
/// from what is left, and deletes the document's relationships. So the snapshot is current when every
/// member entity still exists, has the type the run saw and starts with the description it saw, and
/// every relationship between two members is still there.
/// </para>
/// <para>
/// <b>A changed type fails, addition or not.</b> The report prompt names each member's type, and
/// the last write sets it, so an addition can change it as well as a removal can. The run is then
/// discarded and the reports are written again on the next ingest. Relationships carry no type.
/// </para>
/// </remarks>
internal static class GraphSnapshotCheck
{
    /// <summary>Reports whether the members' text in the snapshot is still in the store.</summary>
    /// <param name="graphStore">The store.</param>
    /// <param name="snapshot">What the run read.</param>
    /// <param name="communities">The communities the run is about to commit.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns><see langword="false"/> when a write has changed text the reports were written from.</returns>
    internal static async Task<bool> IsCurrentAsync(
        IGraphStore graphStore, GraphSnapshot snapshot, IReadOnlyList<Community> communities, CancellationToken ct)
    {
        var members = new HashSet<string>(GraphNames.Comparer);
        foreach (var community in communities)
        {
            members.UnionWith(community.MemberEntities);
        }

        if (members.Count == 0)
        {
            return true;
        }

        var names = members.ToList();
        var current = new Dictionary<string, GraphEntity>(GraphNames.Comparer);
        foreach (var entity in await graphStore.GetEntitiesAsync(names, ct).ConfigureAwait(false))
        {
            current[entity.Name] = entity;
        }

        foreach (var entity in snapshot.Entities)
        {
            if (members.Contains(entity.Name)
                && (!current.TryGetValue(entity.Name, out var now)
                    || !string.Equals(now.Type, entity.Type, StringComparison.Ordinal)
                    || !now.Description.StartsWith(entity.Description, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return RelationshipsRemain(snapshot, members, await graphStore.GetRelationshipsAsync(names, ct).ConfigureAwait(false));
    }

    /// <summary>Reports whether every relationship between two members is still in the store.</summary>
    /// <param name="snapshot">What the run read.</param>
    /// <param name="members">The communities' members.</param>
    /// <param name="current">The relationships touching them now.</param>
    /// <returns><see langword="true"/> when none is missing.</returns>
    private static bool RelationshipsRemain(
        GraphSnapshot snapshot, HashSet<string> members, IReadOnlyList<GraphRelationship> current)
    {
        var remaining = new Dictionary<(string, string, string, string?), int>();
        foreach (var rel in current)
        {
            var key = Key(rel);
            remaining[key] = remaining.GetValueOrDefault(key) + 1;
        }

        foreach (var rel in snapshot.Relationships)
        {
            if (!members.Contains(rel.SourceEntity) || !members.Contains(rel.TargetEntity))
            {
                continue;
            }

            var key = Key(rel);
            if (remaining.GetValueOrDefault(key) == 0)
            {
                return false;
            }

            remaining[key]--;
        }

        return true;
    }

    private static (string, string, string, string?) Key(GraphRelationship rel) =>
        (rel.SourceEntity.ToUpperInvariant(), rel.TargetEntity.ToUpperInvariant(), rel.Description, rel.SourceDocumentId);
}
