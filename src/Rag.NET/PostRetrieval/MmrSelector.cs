using System.Runtime.InteropServices;
using Microsoft.Extensions.AI;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.PostRetrieval;

public static class MmrSelector
{
    /// <summary>
    /// Greedily selects <paramref name="topK"/> results that are both relevant to
    /// <paramref name="query"/> and maximally dissimilar from each other.
    /// </summary>
    /// <param name="lambda">
    /// Trade-off weight: 1.0 = pure relevance, 0.0 = pure diversity. Default 0.5.
    /// </param>
    /// <remarks>Embeds without a purpose; the overload that takes <see cref="EmbeddingPurposeOptions"/> passes one.</remarks>
    public static Task<IReadOnlyList<SearchResult>> SelectAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        int topK,
        float lambda = 0.5f,
        CancellationToken cancellationToken = default) =>
        SelectAsync(query, candidates, embeddingPurpose: null, embedder, topK, lambda, cancellationToken);

    /// <summary>
    /// Greedily selects <paramref name="topK"/> results that are both relevant to
    /// <paramref name="query"/> and maximally dissimilar from each other, embedding the query as
    /// <see cref="EmbeddingPurpose.Query"/> and the candidates as <see cref="EmbeddingPurpose.Document"/>.
    /// </summary>
    /// <param name="query">The query the candidates were retrieved for.</param>
    /// <param name="candidates">The candidates to select from.</param>
    /// <param name="embeddingPurpose">
    /// The purpose hook (#888). With one, the query and the candidates embed in two calls, each with
    /// its own purpose. Without one, they embed in a single batch with no options, the query first.
    /// It comes before <paramref name="embedder"/> so that no call written for the overload without
    /// it can bind to this one.
    /// </param>
    /// <param name="embedder">The dense embedding generator.</param>
    /// <param name="topK">The number of results to select.</param>
    /// <param name="lambda">
    /// Trade-off weight: 1.0 = pure relevance, 0.0 = pure diversity.
    /// </param>
    /// <param name="cancellationToken">Cancels the embedding calls.</param>
    public static Task<IReadOnlyList<SearchResult>> SelectAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        int topK,
        float lambda,
        CancellationToken cancellationToken = default) =>
        SelectAsync(query, candidates, stored: null, embeddingPurpose, embedder, topK, lambda, cancellationToken);

    /// <summary>
    /// The selection itself, with the vectors the store already holds: one per candidate, empty where
    /// it has none, or <see langword="null"/> to embed them all.
    /// </summary>
    internal static async Task<IReadOnlyList<SearchResult>> SelectAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        ReadOnlyMemory<float>[]? stored,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        int topK,
        float lambda,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentException.ThrowIfNullOrEmpty(query);
        if (lambda is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(lambda), lambda, "Lambda must be between 0.0 and 1.0 inclusive.");

        if (candidates.Count == 0)
            return Array.Empty<SearchResult>();

        var k = Math.Min(topK, candidates.Count);

        var (queryVec, chunkVecs) = await CandidateEmbeddings
            .EmbedWithQueryAsync(query, candidates, stored, embeddingPurpose, embedder, cancellationToken)
            .ConfigureAwait(false);

        var selected = new List<(SearchResult Result, ReadOnlyMemory<float> Vector)>(k);
        var remaining = new bool[candidates.Count]; // true = already selected/removed

        for (int iter = 0; iter < k; iter++)
        {
            int bestIdx = -1;
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < remaining.Length; i++)
            {
                if (remaining[i]) continue;

                var simQuery = EmbeddingMath.CosineSimilarity(chunkVecs[i], queryVec);

                float maxSimSelected = 0f;
                foreach (ref readonly var sel in CollectionsMarshal.AsSpan(selected))
                    maxSimSelected = Math.Max(maxSimSelected, EmbeddingMath.CosineSimilarity(chunkVecs[i], sel.Vector));

                var score = lambda * simQuery - (1f - lambda) * maxSimSelected;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0) break;
            selected.Add((candidates[bestIdx], chunkVecs[bestIdx]));
            remaining[bestIdx] = true;
        }

        return selected.Select(s => s.Result).ToList();
    }
}
