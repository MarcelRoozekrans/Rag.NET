namespace Rag.NET.Graph;

/// <summary>A community of related entities detected by <c>Leiden</c>.</summary>
public sealed record Community(
    int Id,
    int Level,
    IReadOnlyList<string> MemberEntities,
    string? ReportSummary)
{
    /// <summary>The publication this community was committed in; 0 when the store keeps none.</summary>
    /// <remarks>
    /// Detection renumbers communities on every run, so <see cref="Id"/> alone cannot tell a report
    /// chunk of an earlier run from one of this run (#1129). A store with a graph version gives each
    /// commit of <see cref="IGraphStore.CommitCommunitiesAsync"/> its own generation, and each
    /// report chunk carries the generation it was written for. Communities written before versioning,
    /// or by <see cref="IGraphStore.SetCommunitiesAsync"/>, have generation 0.
    /// </remarks>
    public long Generation { get; init; }
}
