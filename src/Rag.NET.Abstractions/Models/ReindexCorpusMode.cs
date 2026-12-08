namespace Rag.NET.Models;

/// <summary>What <see cref="Abstractions.IReindexParticipant.ReindexCorpusAsync"/> may do in this run.</summary>
/// <remarks>
/// The same rules documents follow: without a data manager, a run only reports what is stale, and
/// data without a stamp is listed unless <see cref="IncludeUnstamped"/> is set.
/// </remarks>
public sealed record ReindexCorpusMode
{
    /// <summary>
    /// Whether the run only reports. Set when no <c>IRagDataManager</c> is available, so a run
    /// without one stays a read-only check: stale data is listed as
    /// <see cref="ReindexOutcomeKind.ReportedStale"/> and nothing is written.
    /// </summary>
    public bool ReportOnly { get; init; }

    /// <summary>
    /// Whether data without a stamp is re-embedded, as
    /// <see cref="Options.EmbeddingVersioningOptions.IncludeUnstamped"/> asks for documents.
    /// Otherwise it is listed as <see cref="ReindexOutcomeKind.Unstamped"/>.
    /// </summary>
    public bool IncludeUnstamped { get; init; }
}
