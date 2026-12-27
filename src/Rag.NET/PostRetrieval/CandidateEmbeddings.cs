using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.PostRetrieval;

/// <summary>
/// The vectors MMR and the redundancy filter compare: the store's own where it has them, through
/// <see cref="IChunkEmbeddingLookup"/>, and newly embedded ones for the rest.
/// </summary>
internal static class CandidateEmbeddings
{
    /// <summary>
    /// Asks the store for the results' vectors.
    /// </summary>
    /// <returns>
    /// One vector per result, empty where the store has none for that exact text, or
    /// <see langword="null"/> when it has none at all.
    /// </returns>
    /// <remarks>
    /// A failed lookup is logged and answers <see langword="null"/>: the vectors are a shortcut, and
    /// embedding the results still gives the answer.
    /// </remarks>
    internal static async Task<ReadOnlyMemory<float>[]?> FindStoredAsync(
        IVectorStore? store, IReadOnlyList<SearchResult> results, ILogger logger, CancellationToken cancellationToken)
    {
        if (results.Count == 0 || store is not IChunkEmbeddingLookup { SupportsChunkEmbeddingLookup: true } lookup)
            return null;

        var keys = new ChunkKey[results.Count];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = KeyOf(results[i].Chunk);

        IReadOnlyList<EmbeddedChunk> found;
        try
        {
            found = await lookup.GetEmbeddedChunksAsync(keys, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            RagPipelineLog.StoredEmbeddingLookupFailed(logger, ex);
            return null;
        }

        var byKey = new Dictionary<ChunkKey, EmbeddedChunk>(found.Count);
        for (var i = 0; i < found.Count; i++)
            byKey[KeyOf(found[i].Chunk)] = found[i];

        ReadOnlyMemory<float>[]? vectors = null;
        for (var i = 0; i < keys.Length; i++)
        {
            // A step between the store and here may have rewritten the text and kept the key, as
            // parent-document retrieval does. The stored vector then describes other text.
            if (byKey.TryGetValue(keys[i], out var stored)
                && !stored.Embedding.IsEmpty
                && string.Equals(stored.Chunk.Text, results[i].Chunk.Text, StringComparison.Ordinal))
            {
                vectors ??= new ReadOnlyMemory<float>[keys.Length];
                vectors[i] = stored.Embedding;
            }
        }

        return vectors;
    }

    /// <summary>
    /// Embeds the query and every candidate without a stored vector. Without a hook the query and
    /// those candidates go in one batch with no options, the query first; with one they are two
    /// calls, each with its own purpose (#888).
    /// </summary>
    internal static async Task<(ReadOnlyMemory<float> Query, ReadOnlyMemory<float>[] Candidates)> EmbedWithQueryAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        ReadOnlyMemory<float>[]? stored,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        CancellationToken cancellationToken)
    {
        ReadOnlyMemory<float> queryVector;
        ReadOnlyMemory<float>[] vectors;

        if (embeddingPurpose is null)
        {
            var texts = MissingTexts(candidates, stored);
            texts.Insert(0, query);
            var embedded = await embedder.GenerateAsync(texts, cancellationToken: cancellationToken).ConfigureAwait(false);
            queryVector = embedded[0].Vector;
            vectors = Merge(candidates.Count, stored, embedded, offset: 1);
        }
        else
        {
            var embedded = await embedder
                .EmbedAsync([query], EmbeddingPurpose.Query, embeddingPurpose, cancellationToken)
                .ConfigureAwait(false);
            queryVector = embedded[0].Vector;
            vectors = await EmbedMissingAsync(candidates, stored, embeddingPurpose, embedder, cancellationToken)
                .ConfigureAwait(false);
        }

        if (stored is not null && !AllHaveWidth(vectors, queryVector.Length))
        {
            vectors = await EmbedMissingAsync(candidates, stored: null, embeddingPurpose, embedder, cancellationToken)
                .ConfigureAwait(false);
        }

        return (queryVector, vectors);
    }

    /// <summary>
    /// Embeds every result without a stored vector as <see cref="EmbeddingPurpose.Document"/>, and
    /// makes no call when there is none.
    /// </summary>
    internal static async Task<ReadOnlyMemory<float>[]> EmbedAsync(
        IReadOnlyList<SearchResult> results,
        ReadOnlyMemory<float>[]? stored,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        CancellationToken cancellationToken)
    {
        var vectors = await EmbedMissingAsync(results, stored, embeddingPurpose, embedder, cancellationToken)
            .ConfigureAwait(false);

        return stored is null || AllHaveWidth(vectors, vectors[0].Length)
            ? vectors
            : await EmbedMissingAsync(results, stored: null, embeddingPurpose, embedder, cancellationToken)
                .ConfigureAwait(false);
    }

    private static async Task<ReadOnlyMemory<float>[]> EmbedMissingAsync(
        IReadOnlyList<SearchResult> results,
        ReadOnlyMemory<float>[]? stored,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        CancellationToken cancellationToken)
    {
        var texts = MissingTexts(results, stored);
        if (texts.Count == 0)
            return stored!;

        var embedded = await embedder
            .EmbedAsync(texts, EmbeddingPurpose.Document, embeddingPurpose, cancellationToken)
            .ConfigureAwait(false);
        return Merge(results.Count, stored, embedded, offset: 0);
    }

    private static List<string> MissingTexts(IReadOnlyList<SearchResult> results, ReadOnlyMemory<float>[]? stored)
    {
        // One spare slot for the query, which the unhooked MMR batch puts in front.
        var texts = new List<string>(results.Count + 1);
        for (var i = 0; i < results.Count; i++)
        {
            if (stored is null || stored[i].IsEmpty)
                texts.Add(results[i].Chunk.Text);
        }

        return texts;
    }

    private static ReadOnlyMemory<float>[] Merge(
        int count, ReadOnlyMemory<float>[]? stored, GeneratedEmbeddings<Embedding<float>> embedded, int offset)
    {
        var vectors = new ReadOnlyMemory<float>[count];
        for (var i = 0; i < count; i++)
            vectors[i] = stored is null || stored[i].IsEmpty ? embedded[offset++].Vector : stored[i];
        return vectors;
    }

    /// <summary>
    /// Whether the vectors can be compared. Another width means another model, as while a corpus is
    /// being re-indexed, and cosine similarity across widths is reported as zero rather than an error.
    /// </summary>
    private static bool AllHaveWidth(ReadOnlyMemory<float>[] vectors, int width)
    {
        for (var i = 0; i < vectors.Length; i++)
        {
            if (vectors[i].Length != width)
                return false;
        }

        return true;
    }

    private static ChunkKey KeyOf(TextChunk chunk) => new(chunk.DocumentId.Value, chunk.ChunkIndex);
}
