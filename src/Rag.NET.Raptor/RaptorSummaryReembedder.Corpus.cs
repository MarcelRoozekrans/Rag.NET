using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Raptor.Store;

namespace Rag.NET.Raptor;

/// <content>The once-per-run half: the corpus tree and the leaf store (#1104).</content>
internal sealed partial class RaptorSummaryReembedder
{
    /// <summary>How many leaves are embedded before their vectors are written.</summary>
    /// <remarks>A cancelled run keeps what it wrote, and the next one continues with the rest.</remarks>
    private const int LeafPageSize = 256;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private enum StampStatus
    {
        Fresh,
        Stale,
        Unstamped,
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Lists the leaf store under <see cref="RaptorCorpusDocumentId.Leaves"/> and the tree under
    /// <see cref="RaptorCorpusDocumentId.Value"/>. Both are re-embedded from their stored text, so no
    /// LLM is called and the tree keeps its shape: the leaves are not clustered again.
    /// </para>
    /// <para>
    /// The leaves are embedded separately from the chunks they copy, which the document pass has just
    /// embedded, so each costs a second embedding unless a cache answers it.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        ArgumentNullException.ThrowIfNull(mode);

        var outcomes = new List<ReindexOutcome>(2);
        await RunAsync(RaptorCorpusDocumentId.Leaves, ReembedLeavesAsync).ConfigureAwait(false);
        await RunAsync(RaptorCorpusDocumentId.Value, ReembedTreeAsync).ConfigureAwait(false);
        return outcomes;

        // One failing does not keep the other from being re-embedded.
        async Task RunAsync(
            string id, Func<ReindexEmbedding, ReindexCorpusMode, CancellationToken, Task<ReindexOutcomeKind?>> pass)
        {
            try
            {
                if (await pass(embedding, mode, cancellationToken).ConfigureAwait(false) is { } kind)
                {
                    outcomes.Add(new ReindexOutcome(id, kind));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogReembedFailed(_logger, id, ex);
                outcomes.Add(new ReindexOutcome(id, ReindexOutcomeKind.Failed, ex.Message));
            }
        }
    }

    /// <summary>
    /// Re-embeds the leaves that name another model or have another width, and those without a model
    /// when the run includes them.
    /// </summary>
    /// <remarks>
    /// Leaves without a model stay listed as unstamped, also when the stale ones beside them were
    /// re-embedded: until they are included, clustering compares vectors of an unknown model. No
    /// document lock is needed, because the store writes a vector only while the leaf still has the
    /// text it was made from.
    /// </remarks>
    private async Task<ReindexOutcomeKind?> ReembedLeavesAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken ct)
    {
        if (leafStore is null)
        {
            return null;
        }

        var work = new List<RaptorLeaf>();
        var skippedUnstamped = false;
        foreach (var leaf in await leafStore.GetAllLeavesAsync(ct).ConfigureAwait(false))
        {
            var status = await StatusAsync(leaf.EmbeddingModel, leaf.Embedding.Length, embedding, ct).ConfigureAwait(false);
            if (status == StampStatus.Unstamped && !Includes(mode))
            {
                skippedUnstamped = true;
            }
            else if (status != StampStatus.Fresh)
            {
                work.Add(leaf);
            }
        }

        if (work.Count > 0 && !mode.ReportOnly)
        {
            await UpdateLeavesAsync(leafStore, work, embedding, ct).ConfigureAwait(false);
        }

        return skippedUnstamped ? ReindexOutcomeKind.Unstamped
            : work.Count == 0 ? null
            : mode.ReportOnly ? ReindexOutcomeKind.ReportedStale
            : ReindexOutcomeKind.Reindexed;
    }

    private static async Task UpdateLeavesAsync(
        IRaptorLeafStore leaves, List<RaptorLeaf> work, ReindexEmbedding embedding, CancellationToken ct)
    {
        if (!leaves.SupportsUpdateEmbeddings)
        {
            throw new InvalidOperationException(
                $"RAPTOR's leaves cannot be re-embedded: {leaves.GetType().Name} does not implement "
                + $"{nameof(IRaptorLeafStore)}.{nameof(IRaptorLeafStore.UpdateEmbeddingsAsync)}. They keep their old "
                + "vectors. Implement it, or re-ingest the documents.");
        }

        for (var start = 0; start < work.Count; start += LeafPageSize)
        {
            var page = work.GetRange(start, System.Math.Min(LeafPageSize, work.Count - start));
            var vectors = await embedding.EmbedDocumentsAsync(page.ConvertAll(static l => l.Text), ct).ConfigureAwait(false);
            for (var i = 0; i < page.Count; i++)
            {
                page[i] = page[i] with { Embedding = vectors[i].ToArray(), EmbeddingModel = embedding.ModelId };
            }

            await leaves.UpdateEmbeddingsAsync(page, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Re-embeds the stored corpus tree when one of its summaries is not on the run's model.</summary>
    /// <remarks>
    /// <para>
    /// Looked for under either scope: a tree built before a switch to
    /// <see cref="RaptorTreeScope.PerDocument"/> is still searched. Holds the lock a rebuild and an
    /// ingest store their tree under, from the read to the write, so this never puts an older tree
    /// back over a newer one. As for those two, ordering stops at the process.
    /// </para>
    /// <para>
    /// The keyword index holds the same text and is not touched.
    /// </para>
    /// </remarks>
    private async Task<ReindexOutcomeKind?> ReembedTreeAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken ct)
    {
        if (IWriteTargetLookup.Of(store) is not { } lookup)
        {
            // Under per-document scope each document has already failed for the same reason.
            return options is { Enabled: true, TreeScope: RaptorTreeScope.Corpus }
                ? throw new InvalidOperationException(
                    $"RAPTOR's corpus tree cannot be re-embedded: {store.GetType().Name} cannot read back every chunk it "
                    + $"writes by key. It does not implement {nameof(IChunkLookup)}, or its "
                    + $"{nameof(IChunkLookup.SupportsLookupOfEveryChunk)} is false. Call "
                    + $"{nameof(RaptorTreeRebuilder)}.{nameof(RaptorTreeRebuilder.RebuildAsync)} to build the tree again.")
                : null;
        }

        using var held = await DocumentLocks.Shared.AcquireAsync(RaptorCorpusDocumentId.Value, ct).ConfigureAwait(false);
        var summaries = await ReadAsync(lookup, RaptorCorpusDocumentId.Value, first: 0, ct).ConfigureAwait(false);
        var status = await TreeStatusAsync(summaries, embedding, ct).ConfigureAwait(false);
        if (status == StampStatus.Fresh)
        {
            return null;
        }

        if (status == StampStatus.Unstamped && !Includes(mode))
        {
            return ReindexOutcomeKind.Unstamped;
        }

        if (mode.ReportOnly)
        {
            return ReindexOutcomeKind.ReportedStale;
        }

        // Only a store that can trim a tail promises to replace a chunk stored again under its key.
        if (!store.SupportsDeleteChunkIndexRange && !store.SupportsDeleteFromChunkIndex)
        {
            throw new InvalidOperationException(
                $"RAPTOR's corpus tree cannot be re-embedded in place: {store.GetType().Name} supports neither delete from a "
                + "chunk index, so the tree would have to be deleted first, and a failed write would lose it. It is left as "
                + $"it is. Call {nameof(RaptorTreeRebuilder)}.{nameof(RaptorTreeRebuilder.RebuildAsync)} to build it again.");
        }

        await ReplaceTreeAsync(summaries, embedding, ct).ConfigureAwait(false);
        return ReindexOutcomeKind.Reindexed;
    }

    /// <summary>Embeds the summaries' stored text and writes them over the standing tree.</summary>
    /// <remarks>
    /// <para>
    /// <b>In place, never deleted first.</b> The summaries exist nowhere else, and the same keys get the
    /// same text, so the write replaces each summary and nothing has to go before it. The old sparse
    /// vectors belong to that text too, so they are not cleared either; a store whose dense write replaces
    /// the whole record drops them itself. The delete after removes only what an older tree left above
    /// this one.
    /// </para>
    /// <para>
    /// Everything that can take long or be refused runs before the first write. The writes then ignore
    /// cancellation: the summaries carry the new model from the first write on, so the next run would
    /// not come back for the sparse vectors.
    /// </para>
    /// </remarks>
    private async Task ReplaceTreeAsync(IReadOnlyList<TextChunk> summaries, ReindexEmbedding embedding, CancellationToken ct)
    {
        var vectors = await embedding.EmbedDocumentsAsync([.. summaries.Select(s => s.Text)], ct).ConfigureAwait(false);
        var embedded = new List<EmbeddedChunk>(summaries.Count);
        for (var i = 0; i < summaries.Count; i++)
        {
            var metadata = new Dictionary<string, MetadataValue>(summaries[i].Metadata, StringComparer.Ordinal)
            {
                [RaptorTreeDimension.Key] = RaptorTreeDimension.Format(vectors[i].Length),
            };
            embedded.Add(new EmbeddedChunk { Chunk = summaries[i] with { Metadata = metadata }, Embedding = vectors[i] });
        }

        var stamped = EmbeddingModelStamp.Apply(embedded, embedding.ModelId);
        var sparseVectors = await RaptorTreeSparseVectors.GenerateAsync(store, sparseGenerator, stamped, _logger, ct)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        await store.StoreAsync(stamped, CancellationToken.None).ConfigureAwait(false);
        if (sparseVectors is not null)
        {
            await RaptorTreeSparseVectors.StoreAsync(store, stamped, sparseVectors, _logger, CancellationToken.None)
                .ConfigureAwait(false);
        }

        await DocumentReplacement
            .DeleteAsync(store, new ReplacedDocument(RaptorCorpusDocumentId.Value, summaries.Count, int.MaxValue), CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Whether the run re-embeds data without a stamp, rather than listing it.</summary>
    private static bool Includes(ReindexCorpusMode mode) => mode is { IncludeUnstamped: true, ReportOnly: false };

    /// <summary>The tree's status: unstamped when any summary is, then stale when any summary is.</summary>
    private static async Task<StampStatus> TreeStatusAsync(
        IReadOnlyList<TextChunk> summaries, ReindexEmbedding embedding, CancellationToken ct)
    {
        var result = StampStatus.Fresh;
        foreach (var summary in summaries)
        {
            var modelId = summary.Metadata.TryGetValue(ReservedMetadataKeys.EmbeddingModel, out var value) ? value.ToString() : null;
            var status = await StatusAsync(modelId, RaptorTreeDimension.Read(summary), embedding, ct).ConfigureAwait(false);
            if (status == StampStatus.Unstamped)
            {
                return status;
            }

            result = status == StampStatus.Stale ? status : result;
        }

        return result;
    }

    /// <summary>Compares one stamp with the run's model; an unknown dimension counts as the same.</summary>
    private static async ValueTask<StampStatus> StatusAsync(
        string? modelId, int? dimension, ReindexEmbedding embedding, CancellationToken ct)
    {
        if (modelId is null)
        {
            return StampStatus.Unstamped;
        }

        return string.Equals(modelId, embedding.ModelId, StringComparison.Ordinal)
            && (dimension is null || dimension == await embedding.GetDimensionAsync(ct).ConfigureAwait(false))
                ? StampStatus.Fresh
                : StampStatus.Stale;
    }

    [LoggerMessage(
        EventName = "raptor_reembed_failed",
        Level = LogLevel.Warning,
        Message = "Re-embedding '{Id}' failed; the re-index lists it as failed and continues")]
    private static partial void LogReembedFailed(ILogger logger, string id, Exception exception);
}
