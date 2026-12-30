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
    public static async Task<IReadOnlyList<SearchResult>> SelectAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        int topK,
        float lambda,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentException.ThrowIfNullOrEmpty(query);
        if (lambda is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(lambda), lambda, "Lambda must be between 0.0 and 1.0 inclusive.");

        if (candidates.Count == 0)
            return Array.Empty<SearchResult>();

        var k = Math.Min(topK, candidates.Count);

        var (queryVec, chunkVecs) = await EmbedAsync(query, candidates, embedder, embeddingPurpose, cancellationToken)
            .ConfigureAwait(false);

        var selected = new List<(SearchResult Result, ReadOnlyMemory<float> Vector)>(k);
        var remaining = new bool[candidates.Count]; // true = already selected/removed

        // Neither changes from one pick to the next except by the last pick, so nothing is compared twice.
        // Time weighting by rank selects the whole pool, where comparing again on each pick is cubic.
        var querySimilarities = Array.ConvertAll(chunkVecs, vector => EmbeddingMath.CosineSimilarity(vector, queryVec));
        var maxSimilarities = new float[candidates.Count]; // to any selected result

        for (int iter = 0; iter < k; iter++)
        {
            int bestIdx = -1;
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < remaining.Length; i++)
            {
                if (remaining[i]) continue;

                if (iter > 0)
                    maxSimilarities[i] = Math.Max(
                        maxSimilarities[i], EmbeddingMath.CosineSimilarity(chunkVecs[i], selected[^1].Vector));

                var score = lambda * querySimilarities[i] - (1f - lambda) * maxSimilarities[i];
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

    /// <summary>
    /// Embeds the query and the candidates. Without a hook this is the single batch MMR has always
    /// made, so a host that registers none sees the same calls (#888).
    /// </summary>
    private static async Task<(ReadOnlyMemory<float> Query, ReadOnlyMemory<float>[] Candidates)> EmbedAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        CancellationToken cancellationToken)
    {
        var chunkTexts = candidates.Select(r => r.Chunk.Text).ToList();

        if (embeddingPurpose is null)
        {
            var allTexts = new List<string>(chunkTexts.Count + 1) { query };
            allTexts.AddRange(chunkTexts);

            var allEmbeddings = await embedder.GenerateAsync(allTexts, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return (allEmbeddings[0].Vector, allEmbeddings.Skip(1).Select(e => e.Vector).ToArray());
        }

        var queryEmbeddings = await embedder
            .EmbedAsync([query], EmbeddingPurpose.Query, embeddingPurpose, cancellationToken)
            .ConfigureAwait(false);
        var chunkEmbeddings = await embedder
            .EmbedAsync(chunkTexts, EmbeddingPurpose.Document, embeddingPurpose, cancellationToken)
            .ConfigureAwait(false);
        return (queryEmbeddings[0].Vector, chunkEmbeddings.Select(e => e.Vector).ToArray());
    }
}
