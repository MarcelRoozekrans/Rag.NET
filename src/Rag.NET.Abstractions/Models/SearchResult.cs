namespace Rag.NET.Models;

/// <summary>A chunk returned by a search, alongside the score it was found with.</summary>
public sealed record SearchResult
{
    /// <summary>The matched chunk.</summary>
    public required TextChunk Chunk { get; init; }

    /// <summary>
    /// The score this result was found with — not a percentage. Assumed to be a similarity,
    /// roughly bounded to <c>[0, 1]</c> and safe to threshold, unless the originating store
    /// implements <see cref="Rag.NET.Abstractions.IScoreScaleAware"/> and declares
    /// <see cref="Rag.NET.Abstractions.ScoreScale.OpaqueRanking"/> — an ordinal-only ranking
    /// signal (for example Reciprocal Rank Fusion) that must not be compared against a fixed
    /// cut-off.
    /// </summary>
    public required double Score { get; init; }

    /// <summary>
    /// The relevance the registered <see cref="Rag.NET.Abstractions.IReranker"/> gave this result, on the
    /// reranker's own scale: not comparable with <see cref="Score"/>, with another reranker's values, or
    /// between queries. <see langword="null"/> when no reranker scored the result, when its value was not
    /// a finite number, and after deep research merged sub-queries.
    /// </summary>
    /// <remarks>
    /// The order of the list is the ranking, unless
    /// <see cref="Rag.NET.Models.Options.RetrievalOptions.UseLostInTheMiddleReordering"/> puts the best
    /// results at both ends. Later steps can reorder what the reranker returned, so do not sort by this
    /// value either.
    /// </remarks>
    public double? RelevanceScore { get; init; }

    /// <summary>
    /// Compressed-for-LLM view of <see cref="TextChunk.Text"/>. <see langword="null"/>
    /// when no compression was applied. Answer engines prefer this over
    /// <see cref="TextChunk.Text"/> when non-null.
    /// </summary>
    public string? CompressedText { get; init; }
}
