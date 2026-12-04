namespace Rag.NET.Security;

/// <summary>
/// What a retrieval guard does with a chunk that lacks the metadata key it reads:
/// <c>allowed_roles</c> for <see cref="RbacRetrievalGuard"/>, <c>trust_level</c> for
/// <see cref="TrustLevelRetrievalGuard"/>.
/// </summary>
/// <remarks>
/// The guards' options hold it as <see cref="Nullable{T}"/>: <see langword="null"/> means no choice
/// was made. In 3.x that behaves as <see cref="Allow"/> and the startup check warns that Rag.NET 4.0
/// will deny untagged chunks by default. Set it explicitly to choose, and to silence that warning.
/// </remarks>
public enum UntaggedChunks
{
    /// <summary>
    /// An untagged chunk passes: RBAC returns it to every caller, and the trust-level guard treats it
    /// as <c>internal</c>, the most trusted level.
    /// </summary>
    Allow = 0,

    /// <summary>
    /// An untagged chunk fails closed: RBAC returns it to no caller, and the trust-level guard treats
    /// it as <c>untrusted</c>, the least trusted level.
    /// </summary>
    Deny = 1,
}
