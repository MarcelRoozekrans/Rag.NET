namespace Rag.NET.Security;

/// <summary>Options for <see cref="RbacRetrievalGuard"/>, set through <c>UseRbac(configure)</c>.</summary>
public sealed class RbacOptions
{
    /// <summary>
    /// What happens to a chunk without <c>allowed_roles</c> metadata. <see langword="null"/>, the
    /// default, means no choice was made and behaves as <see cref="UntaggedChunks.Allow"/>; Rag.NET
    /// 4.0 will deny instead. <see cref="UntaggedChunks.Deny"/> returns such a chunk to no caller.
    /// </summary>
    public UntaggedChunks? Untagged { get; set; }
}
