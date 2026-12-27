using Microsoft.Extensions.AI;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.PostRetrieval;

public static class RedundancyFilter
{
    /// <summary>
    /// Filters out near-duplicate chunks using cosine similarity of their embeddings.
    /// Embeds all chunks in a single batch call, then greedily accepts each chunk
    /// only if its similarity to every previously accepted chunk is below <paramref name="threshold"/>.
    /// </summary>
    /// <remarks>Embeds without a purpose; the overload that takes <see cref="EmbeddingPurposeOptions"/> passes one.</remarks>
    public static Task<IReadOnlyList<SearchResult>> FilterAsync(
        IReadOnlyList<SearchResult> results,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        float threshold,
        CancellationToken cancellationToken = default) =>
        FilterAsync(results, embeddingPurpose: null, embedder, threshold, cancellationToken);

    /// <summary>
    /// Filters out near-duplicate chunks using cosine similarity of their embeddings. The chunks
    /// are compared with each other, so they embed as <see cref="EmbeddingPurpose.Document"/>.
    /// </summary>
    /// <param name="results">The results to filter.</param>
    /// <param name="embeddingPurpose">
    /// The purpose hook (#888); without one the call passes no options. It comes before
    /// <paramref name="embedder"/> so that no call written for the overload without it can bind to this one.
    /// </param>
    /// <param name="embedder">The dense embedding generator.</param>
    /// <param name="threshold">The similarity at or above which a chunk counts as a duplicate.</param>
    /// <param name="cancellationToken">Cancels the embedding call.</param>
    public static Task<IReadOnlyList<SearchResult>> FilterAsync(
        IReadOnlyList<SearchResult> results,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        float threshold,
        CancellationToken cancellationToken = default) =>
        FilterAsync(results, stored: null, embeddingPurpose, embedder, threshold, cancellationToken);

    /// <summary>
    /// The filter itself, with the vectors the store already holds: one per result, empty where it
    /// has none, or <see langword="null"/> to embed them all.
    /// </summary>
    internal static async Task<IReadOnlyList<SearchResult>> FilterAsync(
        IReadOnlyList<SearchResult> results,
        ReadOnlyMemory<float>[]? stored,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        float threshold,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(embedder);

        if (results.Count == 0)
            return Array.Empty<SearchResult>();

        var vectors = await CandidateEmbeddings
            .EmbedAsync(results, stored, embeddingPurpose, embedder, cancellationToken)
            .ConfigureAwait(false);
        var accepted = new List<(SearchResult Result, ReadOnlyMemory<float> Vector)>();

        for (int i = 0; i < results.Count; i++)
        {
            bool redundant = false;
            for (int j = 0; j < accepted.Count; j++)
            {
                if (EmbeddingMath.CosineSimilarity(vectors[i], accepted[j].Vector) >= threshold)
                {
                    redundant = true;
                    break;
                }
            }

            if (!redundant)
                accepted.Add((results[i], vectors[i]));
        }

        return accepted.Select(a => a.Result).ToList();
    }
}
