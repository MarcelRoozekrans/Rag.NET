namespace Rag.NET.Graph;

/// <summary>The state of the community report set, as the graph store records it (#1129).</summary>
/// <param name="Generation">The generation of the communities in the store; 0 before versioning.</param>
/// <param name="Due">
/// Whether a report set still has to be published: the communities' generation has none yet, or a
/// run was refused after the published set was built.
/// </param>
/// <param name="Unretired">
/// Generations whose report chunks may still be stored, in ascending order, including the current one.
/// </param>
public sealed record ReportPublicationState(long Generation, bool Due, IReadOnlyList<long> Unretired);
