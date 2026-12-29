namespace Rag.NET.Models;

/// <summary>
/// How far a <c>ReindexStaleAsync</c> run is with the documents (#1104). Reported before each
/// document and once when they are done.
/// </summary>
/// <remarks>
/// Only documents are counted. What an <c>IReindexParticipant</c> re-embeds once per run, such as
/// RAPTOR's corpus tree, follows after the last report.
/// </remarks>
public sealed record ReindexProgress
{
    /// <summary>
    /// Documents the run is finished with, whether they were re-indexed, failed or turned out to
    /// need nothing.
    /// </summary>
    public required int Done { get; init; }

    /// <summary>
    /// Documents the run has to look at: the stale ones and, with
    /// <c>EmbeddingVersioningOptions.IncludeUnstamped</c>, also those without a stamp and the
    /// current ones whose chunks it checks. Zero without an <c>IRagDataManager</c>, because the run
    /// then only reports.
    /// </summary>
    public required int Total { get; init; }

    /// <summary>The document the run starts on now, or <see langword="null"/> when all are done.</summary>
    public string? DocumentId { get; init; }
}
