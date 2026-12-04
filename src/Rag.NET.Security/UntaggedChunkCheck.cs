namespace Rag.NET.Security;

/// <summary>
/// One metadata key a guard reads, registered by <c>UseRbac</c> or <c>UseTrustLevelGuard</c> unless
/// its <see cref="UntaggedChunks"/> choice is an explicit <see cref="UntaggedChunks.Allow"/>.
/// </summary>
/// <param name="Key">The metadata key whose absence makes a chunk untagged.</param>
/// <param name="Guard">The registration that reads it, as the operator wrote it: <c>UseRbac</c>.</param>
/// <param name="Choice"><see cref="UntaggedChunks.Deny"/>, or <see langword="null"/> when not chosen.</param>
/// <param name="DenyEffect">What the guard does to an untagged chunk under <see cref="UntaggedChunks.Deny"/>.</param>
internal sealed record UntaggedChunkCheck(string Key, string Guard, UntaggedChunks? Choice, string DenyEffect);
