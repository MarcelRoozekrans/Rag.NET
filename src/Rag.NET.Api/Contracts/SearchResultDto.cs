namespace Rag.NET.Api.Contracts;

public sealed record SearchResultDto(
    string Text,
    string DocumentId,
    int ChunkIndex,
    double Score,
    IReadOnlyDictionary<string, string> Metadata)
{
    /// <summary>
    /// The relevance the server's reranker gave this result, on the reranker's own scale.
    /// <see langword="null"/> when the result has none, and when the server predates this field.
    /// </summary>
    public double? RelevanceScore { get; init; }
}
