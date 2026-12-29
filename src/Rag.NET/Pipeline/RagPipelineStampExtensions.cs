using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Pipeline;

/// <summary>
/// Extension methods that record, on chunks stored by an earlier version, which embedding model made
/// their vectors.
/// </summary>
public static class RagPipelineStampExtensions
{
    /// <summary>
    /// Writes <see cref="ReservedMetadataKeys.EmbeddingModel"/> on stored chunks that lack it, from
    /// the model the <see cref="IEmbeddingVersionStore"/> recorded for their document (#1104). It
    /// embeds nothing and never replaces a stamp, so it can be run again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Run it once after upgrading, before you switch embedding models. Chunks written since the
    /// upgrade with <c>UseEmbeddingVersioning</c> on carry the stamp already.
    /// </para>
    /// <para>
    /// A chunk is matched to its document by <see cref="ReservedMetadataKeys.DocumentId"/> in its
    /// metadata. RAPTOR summaries, graph chunks in a shared store and remembered conversations do not
    /// have it. They get <paramref name="unstampedModelId"/>, but only when every recorded document
    /// names that same model, or none is recorded: with two models in the store, nothing says which
    /// of them embedded such a chunk. It then also goes to the chunks of documents that have no record,
    /// because they were ingested before versioning was on, so be sure of their model. Otherwise they are left alone and counted in
    /// <see cref="ChunkStampResult.Unstamped"/>.
    /// </para>
    /// <para>
    /// The chunks of a document whose re-index did not finish are left alone too, because its record
    /// does not say which model embedded the ones without a stamp, and while there is such a document
    /// <paramref name="unstampedModelId"/> is not used (#1367). Let <c>ReindexStaleAsync</c> finish it first.
    /// </para>
    /// <para>
    /// It covers the registered <see cref="IVectorStore"/> only. Of a federated store that is the
    /// primary, the member that ingestion writes to; the version store says nothing about the others.
    /// </para>
    /// </remarks>
    /// <param name="pipeline">The pipeline whose store is stamped.</param>
    /// <param name="services">The container with the vector store and the version store.</param>
    /// <param name="unstampedModelId">
    /// The full identity, as the version store records it with any <c>#purpose=</c> part, for every
    /// chunk whose document has no recorded model or is not known; <see langword="null"/> leaves them
    /// alone.
    /// </param>
    /// <param name="cancellationToken">Cancels the run; chunks stamped by then keep their stamp.</param>
    /// <returns>How many chunks were stamped, and how many still have no stamp.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="IEmbeddingVersionStore"/> is registered.</exception>
    /// <exception cref="ArgumentException"><paramref name="unstampedModelId"/> is empty or white space.</exception>
    /// <exception cref="NotSupportedException">
    /// The vector store cannot set metadata on stored chunks. Nothing was changed.
    /// </exception>
    public static async Task<ChunkStampResult> StampStoredChunksAsync(
        this IRagPipeline pipeline,
        IServiceProvider services,
        string? unstampedModelId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(services);
        if (unstampedModelId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(unstampedModelId);

        var versionStore = services.GetService<IEmbeddingVersionStore>()
            ?? throw new InvalidOperationException(
                "StampStoredChunksAsync requires an IEmbeddingVersionStore — call UseEmbeddingVersioning when configuring Rag.NET.");
        var vectorStore = services.GetRequiredService<IVectorStore>();
        var writable = IWriteTargetLookup.MetadataOf(vectorStore) ?? throw CannotSetMetadata(vectorStore);

        var recorded = await versionStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
        long stamped = 0;
        var oneModel = unstampedModelId is not null
            && recorded.All(r => !r.IsUnfinished && string.Equals(r.ModelId, unstampedModelId, StringComparison.Ordinal));
        if (oneModel)
        {
            // One model for the whole store, so no document needs a write of its own.
            stamped = await StampAsync(writable, unstampedModelId!, filter: null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            foreach (var document in recorded.Where(static r => !r.IsUnfinished))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
                {
                    [ReservedMetadataKeys.DocumentId] = document.DocumentId,
                };
                stamped += await StampAsync(writable, document.ModelId, filter, cancellationToken).ConfigureAwait(false);
            }
        }

        // Without overwrite a chunk counts only when it lacks the key, whatever the value is.
        var unstamped = await writable.CountChunksToSetAsync(
            ReservedMetadataKeys.EmbeddingModel, string.Empty, filter: null, overwrite: false, cancellationToken)
            .ConfigureAwait(false);
        if (unstamped > 0 && unstampedModelId is not null && !oneModel)
        {
            RagPipelineLog.UnstampedModelNotUsed(
                services.GetService<ILoggerFactory>()?.CreateLogger(typeof(RagPipelineStampExtensions)) ?? NullLogger.Instance,
                unstampedModelId, unstamped);
        }

        return new ChunkStampResult { Stamped = stamped, Unstamped = unstamped };
    }

    private static Task<long> StampAsync(
        IChunkMetadataWritable store, string modelId, IDictionary<string, MetadataValue>? filter, CancellationToken ct) =>
        store.SetChunkMetadataAsync(ReservedMetadataKeys.EmbeddingModel, modelId, filter, overwrite: false, ct);

    private static NotSupportedException CannotSetMetadata(IVectorStore store)
    {
        var type = store is IVectorStoreDecorator decorator ? decorator.InnerStoreType : store.GetType();
        return new NotSupportedException(
            $"{type.Name} cannot set metadata on the stored chunks that ingestion writes: it, or the store it writes to, "
            + $"does not support {nameof(IChunkMetadataWritable)}. No chunk was changed. To stamp the chunks, re-embed them: call "
            + $"{nameof(RagPipelineReindexExtensions.ReindexStaleAsync)} with "
            + $"{nameof(EmbeddingVersioningOptions)}.{nameof(EmbeddingVersioningOptions.IncludeUnstamped)} set.");
    }
}
