namespace Rag.NET.Models.Options;

/// <summary>What <c>RagBuilder.UseTimeWeighting</c> applies the age of a chunk to.</summary>
public enum TimeWeightingMode
{
    /// <summary>
    /// Multiplies each <see cref="SearchResult.Score"/> by the decay and sorts by the product, after
    /// everything else has run. It sees only the results that are returned, and it replaces the
    /// order a reranker or MMR gave them.
    /// </summary>
    Score = 0,

    /// <summary>
    /// Weighs each result's place in the ranking by its age, before the ranking is cut to
    /// <see cref="RetrievalOptions.TopK"/>. It builds on the order of a reranker or MMR, lets a recent
    /// result from just outside <see cref="RetrievalOptions.TopK"/> come in, and changes neither
    /// <see cref="SearchResult.Score"/> nor <see cref="SearchResult.RelevanceScore"/>.
    /// </summary>
    Rank = 1,
}
