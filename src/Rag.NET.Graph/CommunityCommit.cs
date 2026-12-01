namespace Rag.NET.Graph;

/// <summary>The result of committing a detection run's communities (#1129).</summary>
/// <param name="Outcome">Whether the communities were written, and if not, why.</param>
/// <param name="Generation">The generation they were written under; 0 when refused.</param>
public sealed record CommunityCommit(CommunityCommitOutcome Outcome, long Generation);
