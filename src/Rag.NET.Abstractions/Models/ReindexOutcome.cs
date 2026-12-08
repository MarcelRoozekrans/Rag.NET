namespace Rag.NET.Models;

/// <summary>What a corpus-level re-index did with one id (#1189).</summary>
/// <param name="DocumentId">The id the data is stored under, listed in <see cref="ReindexResult"/>.</param>
/// <param name="Kind">Which list it goes to.</param>
/// <param name="Error">The failure message, for <see cref="ReindexOutcomeKind.Failed"/>.</param>
public sealed record ReindexOutcome(string DocumentId, ReindexOutcomeKind Kind, string? Error = null);
