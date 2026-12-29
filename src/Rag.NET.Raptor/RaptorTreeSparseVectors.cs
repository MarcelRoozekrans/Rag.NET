using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>
/// Generates and stores the corpus tree's sparse vectors, for the two writers of the tree outside the
/// ingestion pipeline: the rebuild and the re-index (#1229, #1104).
/// </summary>
/// <remarks>
/// Degraded, not broken: a failure is logged and the dense tree stands. Cancellation propagates, and
/// so does a deliberate <see cref="CallRefusedException"/> while generating (#938).
/// </remarks>
internal static partial class RaptorTreeSparseVectors
{
    /// <summary>
    /// Generates the summaries' sparse vectors, or returns <see langword="null"/> when there is no
    /// generator, the store holds no sparse vectors, or generation failed.
    /// </summary>
    internal static async Task<List<SparseVector>?> GenerateAsync(
        IVectorStore store, ISparseEmbeddingGenerator? generator, IReadOnlyList<EmbeddedChunk> chunks,
        ILogger logger, CancellationToken cancellationToken)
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
                vectors.Add(await generator.GenerateAsync(chunk.Chunk.Text, cancellationToken).ConfigureAwait(false));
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
            LogGenerationFailed(logger, ex);
            return null;
        }
    }

    /// <summary>Writes the summaries' sparse vectors; a failure is logged and the dense tree stands.</summary>
    internal static async Task StoreAsync(
        IVectorStore store, IReadOnlyList<EmbeddedChunk> chunks, List<SparseVector> sparseVectors,
        ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var items = new List<(EmbeddedChunk Chunk, SparseVector Sparse)>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
            {
                items.Add((chunks[i], sparseVectors[i]));
            }

            await ((ISparseSearchable)store).StoreSparseAsync(items, cancellationToken).ConfigureAwait(false);
        }
        // Without a token that can be cancelled this is the store's own timeout, a failure like any other.
        catch (OperationCanceledException) when (cancellationToken.CanBeCanceled)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogStorageFailed(logger, ex);
        }
    }

    [LoggerMessage(
        EventName = "raptor_rebuild_sparse_generation_failed",
        Level = LogLevel.Warning,
        Message = "Generating the RAPTOR corpus tree's sparse vectors failed; the tree is stored dense-only")]
    private static partial void LogGenerationFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventName = "raptor_rebuild_sparse_storage_failed",
        Level = LogLevel.Warning,
        Message = "Storing the RAPTOR corpus tree's sparse vectors failed; the tree stays searchable dense-only")]
    private static partial void LogStorageFailed(ILogger logger, Exception exception);
}
