namespace Rag.NET.Security;

/// <summary>A reference to a chunk that appeared in a retrieval result.</summary>
public sealed record AuditChunkRef
{
    public required string DocumentId { get; init; }
    public required int    ChunkIndex { get; init; }
    public required double Score      { get; init; }

    /// <summary>
    /// The relevance the reranker gave the chunk, on the reranker's own scale.
    /// <see langword="null"/> when the result carried none.
    /// </summary>
    public double? RelevanceScore { get; init; }
}
