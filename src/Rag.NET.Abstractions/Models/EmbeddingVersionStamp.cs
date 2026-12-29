namespace Rag.NET.Models;

/// <summary>
/// One embedding version stamp: which model (and dimension) produced the stored vectors
/// of a document, and when.
/// </summary>
public sealed record EmbeddingVersionStamp
{
    /// <summary>The <see cref="Dimension"/> of a document whose re-index has started and not finished (#1367).</summary>
    internal const int UnfinishedDimension = 0;

    /// <summary>The stamped document.</summary>
    public required string DocumentId { get; init; }

    /// <summary>Resolved embedding model identity (e.g. <c>"openai/text-embedding-3-small"</c>).</summary>
    public required string ModelId { get; init; }

    /// <summary>
    /// Dimension of the stored dense vectors, or 0 while <c>ReindexStaleAsync</c> is replacing the
    /// document. A 0 that stays means that the run failed or was cancelled after its first write, so
    /// the document can hold vectors of two models; it is stale for every model (#1367).
    /// </summary>
    public required int Dimension { get; init; }

    /// <summary>When the stamp was written (UTC).</summary>
    public required DateTimeOffset EmbeddedAt { get; init; }

    /// <summary>Whether a re-index of the document started and has not finished.</summary>
    internal bool IsUnfinished => Dimension == UnfinishedDimension;
}
