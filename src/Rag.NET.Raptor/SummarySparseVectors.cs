using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>
/// Generates and stores the sparse vectors of summaries that are written outside ingestion, by
/// <see cref="RaptorTreeRebuilder"/> and <see cref="RaptorSummaryReembedder"/>.
/// </summary>
/// <remarks>
/// Degraded, not broken: a failure goes to the caller's log and the summaries stay searchable by
/// their dense vectors. A cancellation and a <see cref="CallRefusedException"/> from the generator
/// propagate (#938).
/// </remarks>
internal static class SummarySparseVectors
{
    /// <summary>Generates one sparse vector per chunk.</summary>
    /// <param name="generator">The generator, if one is registered.</param>
    /// <param name="store">The store the vectors are for.</param>
    /// <param name="chunks">The summaries.</param>
    /// <param name="onFailure">Logs a failure.</param>
    /// <param name="ct">Cancels the generation.</param>
    /// <returns>
    /// The vectors, or <see langword="null"/> when there is no generator, the store holds no sparse
    /// vectors, or generation failed.
    /// </returns>
    internal static async Task<List<SparseVector>?> GenerateAsync(
        ISparseEmbeddingGenerator? generator,
        IVectorStore store,
        IReadOnlyList<EmbeddedChunk> chunks,
        Action<Exception> onFailure,
        CancellationToken ct)
    {
        if (generator is null || store is not ISparseSearchable)
        {
            return null;
        }

        try
        {
            var vectors = new List<SparseVector>(chunks.Count);
            foreach (var chunk in chunks)
            {
                vectors.Add(await generator.GenerateAsync(chunk.Chunk.Text, ct).ConfigureAwait(false));
            }

            return vectors;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CallRefusedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            onFailure(ex);
            return null;
        }
    }

    /// <summary>Stores the vectors <see cref="GenerateAsync"/> returned; does nothing without any.</summary>
    /// <param name="store">The store, after the summaries' dense vectors are written to it.</param>
    /// <param name="chunks">The summaries.</param>
    /// <param name="vectors">Their sparse vectors, in the same order, if any.</param>
    /// <param name="onFailure">Logs a failure.</param>
    /// <param name="ct">Cancels the write.</param>
    internal static async Task StoreAsync(
        IVectorStore store,
        IReadOnlyList<EmbeddedChunk> chunks,
        IReadOnlyList<SparseVector>? vectors,
        Action<Exception> onFailure,
        CancellationToken ct)
    {
        if (vectors is null || store is not ISparseSearchable sparseStore)
        {
            return;
        }

        try
        {
            var items = new List<(EmbeddedChunk Chunk, SparseVector Sparse)>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
            {
                items.Add((chunks[i], vectors[i]));
            }

            await sparseStore.StoreSparseAsync(items, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            onFailure(ex);
        }
    }
}
