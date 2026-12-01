namespace Rag.NET.Graph;

/// <summary>Complete snapshot of the graph — entities, relationships, and communities.</summary>
public sealed record GraphSnapshot(
    IReadOnlyList<GraphEntity> Entities,
    IReadOnlyList<GraphRelationship> Relationships,
    IReadOnlyList<Community> Communities)
{
    /// <summary>The graph version the rows were read at; <see langword="null"/> when the store keeps none.</summary>
    /// <remarks>
    /// Read in the same transaction as the rows, so a snapshot never pairs older rows with a newer
    /// version (#1129). See <see cref="IGraphStore.GetGraphVersionAsync"/>.
    /// </remarks>
    public long? Version { get; init; }
}
