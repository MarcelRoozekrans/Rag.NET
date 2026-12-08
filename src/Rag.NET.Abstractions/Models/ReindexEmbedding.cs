using Microsoft.Extensions.AI;
using Rag.NET.Models.Options;

namespace Rag.NET.Models;

/// <summary>
/// How one <c>ReindexStaleAsync</c> run embeds: the model identity it stamps, the current vector
/// dimension, and the one way to embed stored text (#1189).
/// </summary>
/// <remarks>
/// Core re-embeds a document's chunks through <see cref="EmbedDocumentsAsync"/>, and an
/// <see cref="Abstractions.IReindexParticipant"/> embeds through the same method, so every vector
/// the run writes is embedded as <see cref="EmbeddingPurpose.Document"/>, through the registered
/// purpose hook, in batches of the same size.
/// </remarks>
public sealed class ReindexEmbedding
{
    /// <summary>Constant probe text used to learn the current model's vector dimension.</summary>
    private const string DimensionProbeText = "ragnet dimension probe";

    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly EmbeddingPurposeOptions? _purposes;
    private readonly int _batchSize;
    private int? _dimension;

    /// <summary>Creates the run's embedding.</summary>
    /// <param name="embedder">The current dense embedding generator.</param>
    /// <param name="modelId">The resolved model identity the run stamps.</param>
    /// <param name="purposes">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="batchSize">How many texts go to the generator per call.</param>
    /// <exception cref="ArgumentNullException"><paramref name="embedder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="modelId"/> is empty or blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is not positive.</exception>
    public ReindexEmbedding(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        string modelId,
        EmbeddingPurposeOptions? purposes,
        int batchSize)
    {
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        _embedder = embedder;
        ModelId = modelId;
        _purposes = purposes;
        _batchSize = batchSize;
    }

    /// <summary>The model identity the run stamps, with the purpose profile when a hook is registered.</summary>
    public string ModelId { get; }

    /// <summary>
    /// The current model's vector dimension, learned by embedding one constant probe text the first
    /// time it is asked for in a run, as a document is embedded.
    /// </summary>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The dimension.</returns>
    /// <exception cref="InvalidOperationException">The generator returned no embedding for the probe.</exception>
    public async ValueTask<int> GetDimensionAsync(CancellationToken cancellationToken = default)
    {
        if (_dimension is { } known)
            return known;

        // The probe embeds the way the chunks do, so a hook that changes the dimension per purpose
        // is measured for the purpose the stored vectors were made for (#888).
        var generated = await _embedder.EmbedAsync([DimensionProbeText], EmbeddingPurpose.Document, _purposes, cancellationToken)
            .ConfigureAwait(false);
        if (generated.Count == 0)
        {
            throw new InvalidOperationException(
                "Embedding generator returned no embedding for the dimension probe; cannot determine the current vector dimension.");
        }

        _dimension = generated[0].Vector.Length;
        return _dimension.Value;
    }

    /// <summary>
    /// Embeds stored texts as <see cref="EmbeddingPurpose.Document"/>, through the purpose hook, in
    /// batches of the run's <c>IngestionOptions.EmbedBatchSize</c>.
    /// </summary>
    /// <param name="texts">The texts, in order.</param>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>One vector per text, in the same order.</returns>
    /// <exception cref="InvalidOperationException">The generator returned a different number of embeddings than it was given texts.</exception>
    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedDocumentsAsync(
        IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);

        var vectors = new ReadOnlyMemory<float>[texts.Count];
        for (var start = 0; start < texts.Count; start += _batchSize)
        {
            var count = Math.Min(_batchSize, texts.Count - start);
            var batch = new List<string>(count);
            for (var i = 0; i < count; i++)
                batch.Add(texts[start + i]);

            var generated = await _embedder.EmbedAsync(batch, EmbeddingPurpose.Document, _purposes, cancellationToken)
                .ConfigureAwait(false);
            if (generated.Count != batch.Count)
            {
                throw new InvalidOperationException(
                    $"Embedding generator returned {generated.Count} embeddings for {batch.Count} inputs.");
            }

            for (var i = 0; i < generated.Count; i++)
                vectors[start + i] = generated[i].Vector;
        }

        return vectors;
    }
}
