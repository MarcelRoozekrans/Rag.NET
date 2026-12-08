namespace Rag.NET.Models;

/// <summary>Which list of <see cref="ReindexResult"/> a <see cref="ReindexOutcome"/> goes to.</summary>
public enum ReindexOutcomeKind
{
    /// <summary>Re-embedded and re-stamped: <see cref="ReindexResult.Reindexed"/>.</summary>
    Reindexed,

    /// <summary>Stale, but the run only reports: <see cref="ReindexResult.ReportedStale"/>.</summary>
    ReportedStale,

    /// <summary>Re-embedding failed: <see cref="ReindexResult.Failed"/>.</summary>
    Failed,

    /// <summary>Carries no stamp and was not re-embedded: <see cref="ReindexResult.Unstamped"/>.</summary>
    Unstamped,
}
