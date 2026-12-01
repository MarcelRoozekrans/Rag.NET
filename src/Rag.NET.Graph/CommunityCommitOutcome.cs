namespace Rag.NET.Graph;

/// <summary>What <see cref="IGraphStore.CommitCommunitiesAsync"/> did with a detection run's communities.</summary>
public enum CommunityCommitOutcome
{
    /// <summary>The communities were written under a new generation.</summary>
    Committed,

    /// <summary>
    /// Refused: the communities in the store were built from a newer graph version than the run's.
    /// </summary>
    Superseded,

    /// <summary>
    /// Refused: the graph changed after the caller checked it. The caller may check again and retry.
    /// </summary>
    GraphChanged,
}
