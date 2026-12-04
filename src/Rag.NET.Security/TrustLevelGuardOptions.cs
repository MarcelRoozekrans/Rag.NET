namespace Rag.NET.Security;

public sealed class TrustLevelGuardOptions
{
    /// <summary>When true, chunks with trust_level=untrusted are removed from results. Default: true.</summary>
    public bool DropUntrusted { get; set; } = true;

    /// <summary>When true, chunks with trust_level=external emit a Warning log. Default: true.</summary>
    public bool WarnOnExternal { get; set; } = true;

    /// <summary>
    /// What happens to a chunk without <c>trust_level</c> metadata. <see langword="null"/>, the
    /// default, means no choice was made and behaves as <see cref="UntaggedChunks.Allow"/>: the chunk
    /// counts as <c>internal</c>. Rag.NET 4.0 will deny instead. <see cref="UntaggedChunks.Deny"/>
    /// treats it as <c>untrusted</c>, so <see cref="DropUntrusted"/> decides whether it is dropped.
    /// </summary>
    public UntaggedChunks? Untagged { get; set; }
}
