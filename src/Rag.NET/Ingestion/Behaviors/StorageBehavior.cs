using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
using ZeroAlloc.Inject;

namespace Rag.NET.Ingestion.Behaviors;

[Singleton(As = typeof(StorageBehavior))]
public sealed class StorageBehavior : IIngestionBehavior
{
    [Inject] public IVectorStore VectorStore { get; set; } = null!;
    [Inject] public IBm25Index Bm25Index { get; set; } = null!;
    [Inject(Required = false)] public IRagDataManager? DataManager { get; set; }
    [Inject(Required = false)] public IEmbeddingVersionStore? VersionStore { get; set; }
    [Inject(Required = false)] public IEmbeddingGenerator<string, Embedding<float>>? Embedder { get; set; }
    [Inject(Required = false)] public EmbeddingVersioningOptions? VersioningOptions { get; set; }
    /// <summary>The purpose hook, whose profile joins the stamped model identity (#888).</summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }
    [Inject(Required = false)] public ILogger<StorageBehavior>? Logger { get; set; }

    /// <summary>Document-scoped stores in packages this assembly cannot name — see #338.</summary>
    [Inject] public IEnumerable<IDocumentScopedStore> DocumentScopedStores { get; set; } = [];

    /// <summary>One-time flag for the identity-unresolvable warning (0 = not yet logged).</summary>
    private int _identityWarningLogged;

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        using var activity = RagTelemetry.ActivitySource.StartActivity("ragnet.store");
        activity?.SetTag("document.id", ctx.Metadata.DocumentId.Value);
        activity?.SetTag("chunk.count", ctx.EmbeddedChunks.Count);
        activity?.SetTag("vector.store", VectorStore.GetType().Name);

        // A document whose chunks this ingest replaces wholesale, such as the corpus RAPTOR tree,
        // is deleted before the write: the store upserts on (documentId, chunkIndex), so a rebuilt
        // tree with fewer summaries than the last left the surplus searchable (#1103). Before the
        // write, because after it the delete would take the new chunks with it.
        foreach (var documentId in ctx.AdditionalAppendOnlyPurgeIds)
            await VectorStore.DeleteByDocumentIdAsync(documentId, ct).ConfigureAwait(false);

        await VectorStore.StoreAsync(ctx.EmbeddedChunks, ct).ConfigureAwait(false);
        await StoreSparseVectorsAsync(ctx, ct).ConfigureAwait(false);

        RagTelemetry.ChunksStored.Add(ctx.EmbeddedChunks.Count);

        ctx.Progress?.Report(new()
        {
            Stage = IngestionProgressStage.Storing,
            DocumentId = ctx.Metadata.DocumentId,
            Current = ctx.EmbeddedChunks.Count,
            Total = ctx.EmbeddedChunks.Count,
            Message = $"Stored {ctx.EmbeddedChunks.Count} chunks",
        });

        // Storing is a replace, not an append — see RemovePreviousAppendOnlyEntriesAsync.
        await RemovePreviousAppendOnlyEntriesAsync(ctx, ct).ConfigureAwait(false);

        foreach (ref readonly var ec in CollectionsMarshal.AsSpan(ctx.EmbeddedChunks))
            Bm25Index.Add(ec.Chunk);

        DataManager?.Add(ctx.Metadata, ctx.Chunks);

        await StampEmbeddingVersionAsync(ctx, ct).ConfigureAwait(false);

        // Terminal — does not call next
        return new IngestionResult
        {
            DocumentId = ctx.Metadata.DocumentId,
            ChunksStored = ctx.EmbeddedChunks.Count,
        };
    }

    /// <summary>
    /// Drops the previous ingest's entries from the two stores that <em>append</em> rather than
    /// upsert, so that re-ingesting a document replaces it instead of doubling it.
    /// <para>
    /// <see cref="IBm25Index"/> is keyed by a per-ingest integer doc id
    /// (the index assigns a fresh one per chunk -- see IBm25Index.Add), and
    /// <see cref="IRagDataManager.Add"/> is likewise append-only — so without this, a second
    /// ingest of the same document produced a second complete set of postings: duplicate hits
    /// and inflated term statistics in keyword and hybrid search.
    /// </para>
    /// <para>
    /// Unconditional by design. <see cref="OverwriteBehavior"/> performs the same two removals
    /// under <see cref="Models.Options.IngestionOptions.Overwrite"/>, but that flag defaults to
    /// <see langword="false"/> and the webhook path never sets options at all, so it could never
    /// protect the common case. The removal lives here rather than being made unconditional in
    /// <see cref="OverwriteBehavior"/> because that behavior runs first, before parsing: an
    /// unconditional purge there would destroy a document's existing index whenever a re-ingest
    /// failed to parse. Here it is adjacent to the re-add and runs only after the vector store
    /// has accepted the new chunks.
    /// </para>
    /// <para>
    /// The remove/re-add sequence is not atomic by itself. Each
    /// <see cref="IBm25Index.Remove"/> and <see cref="IBm25Index.Add"/> takes the index's write
    /// lock individually, and nothing here holds a lock across the pair. Each
    /// <see cref="PipelineIngestor"/> instance holds a lock per document across the whole ingest
    /// (#1129), so two ingests of one document through it cannot interleave as
    /// <c>A.Remove → B.Remove → A.Add(…) → B.Add(…)</c>. Across instances and processes nothing does: competing
    /// consumers on several hosts can still reproduce the duplication this method exists to
    /// prevent. Per-document FIFO through Service Bus sessions avoids it while the session lock is
    /// held; after a lock loss the cancelled token is not checked here once the vector store write
    /// has returned, so the old host's replace can still land after the new host's. See
    /// <c>docs/plans/2026-07-27-service-bus-ingestion-design.md</c> §1 and §2.
    /// </para>
    /// <para>
    /// The ingesting document is deliberately <em>not</em> deleted from the vector store here. It
    /// upserts on <c>(documentId, chunkIndex)</c>, so a shorter replacement leaves the previous
    /// version's tail chunks stranded — a recorded limitation, because making delete-before-insert
    /// unconditional would change what <c>Overwrite</c> means for every existing caller. The ids in
    /// <see cref="IngestionContext.AdditionalAppendOnlyPurgeIds"/> are different: a behaviour adds
    /// one only when it replaces that document wholesale, so <see cref="HandleAsync"/> deletes them
    /// from the vector store before its write.
    /// See <c>docs/plans/2026-07-27-service-bus-ingestion-design.md</c> §1.
    /// </para>
    /// </summary>
    private async Task RemovePreviousAppendOnlyEntriesAsync(IngestionContext ctx, CancellationToken ct)
    {
        Bm25Index.Remove(ctx.Metadata.DocumentId);
        DataManager?.Remove(ctx.Metadata.DocumentId);

        // One ingest can carry chunks belonging to another document -- the corpus RAPTOR tree is
        // appended to whichever article triggered the rebuild, under raptor://corpus-tree. Purging
        // only Metadata.DocumentId left those postings to accumulate on every rebuild, without
        // bound, which is exactly what this method exists to prevent (#336). HandleAsync deletes
        // the same ids from the vector store before its write (#1103).
        foreach (var documentId in ctx.AdditionalAppendOnlyPurgeIds)
        {
            Bm25Index.Remove(documentId);
            DataManager?.Remove(documentId);
        }

        // Document-scoped stores belong to THIS group rather than to the stranded one above, and
        // the reason is the same one that puts BM25 here: they are append-only per
        // (documentId, chunkIndex), so a shorter replacement leaves the previous version's tail
        // behind for good. For RAPTOR leaves that tail is then read back on the next corpus build
        // and stored as a summary under raptor://corpus-tree carrying NO document id -- so unlike
        // a stranded vector chunk it cannot be attributed, cannot be deleted, and is searchable.
        // #338; #336 is the same accumulation reaching BM25 from the other direction.
        foreach (var store in DocumentScopedStores)
            await store.RemoveDocumentAsync(ctx.Metadata.DocumentId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists the sparse vectors computed by <see cref="SparseEmbeddingBehavior"/>, when
    /// present and the store is sparse-capable. Degraded, never broken: a sparse storage
    /// failure is logged and ingestion completes dense-only (the dense vectors are already
    /// stored at this point).
    /// </summary>
    private async Task StoreSparseVectorsAsync(IngestionContext ctx, CancellationToken ct)
    {
        if (ctx.SparseVectors is not { Count: > 0 } sparseVectors || VectorStore is not ISparseSearchable sparseStore)
            return;

        if (sparseVectors.Count != ctx.EmbeddedChunks.Count)
        {
            RagPipelineLog.SparseStorageFailed(
                (ILogger?)Logger ?? NullLogger.Instance, ctx.Metadata.DocumentId.Value,
                new InvalidOperationException(
                    $"Sparse vector count ({sparseVectors.Count}) does not match embedded chunk count ({ctx.EmbeddedChunks.Count})."));
            return;
        }

        try
        {
            var items = new List<(EmbeddedChunk Chunk, SparseVector Sparse)>(sparseVectors.Count);
            for (var i = 0; i < sparseVectors.Count; i++)
                items.Add((ctx.EmbeddedChunks[i], sparseVectors[i]));

            await sparseStore.StoreSparseAsync(items, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RagPipelineLog.SparseStorageFailed(
                (ILogger?)Logger ?? NullLogger.Instance, ctx.Metadata.DocumentId.Value, ex);
        }
    }

    /// <summary>
    /// Stamps the embedding model version after a successful store, when an
    /// <see cref="IEmbeddingVersionStore"/> is registered and the model identity resolves.
    /// Degraded, never broken: a stamp failure is logged and ingestion still succeeds
    /// (the vectors are already stored). An unresolvable identity disables stamping with
    /// a one-time warning. Documents with zero chunks are not stamped (no dimension).
    /// </summary>
    private async Task StampEmbeddingVersionAsync(IngestionContext ctx, CancellationToken ct)
    {
        if (VersionStore is null || ctx.EmbeddedChunks.Count == 0)
            return;

        var modelId = EmbeddingModelIdentity.Resolve(Embedder, VersioningOptions, EmbeddingPurposeOptions);
        if (modelId is null)
        {
            if (Interlocked.Exchange(ref _identityWarningLogged, 1) == 0)
                RagPipelineLog.EmbeddingVersionIdentityUnresolvable((ILogger?)Logger ?? NullLogger.Instance);
            return;
        }

        try
        {
            var dimension = ctx.EmbeddedChunks[0].Embedding.Length;
            await VersionStore.SetAsync(ctx.Metadata.DocumentId.Value, modelId, dimension, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RagPipelineLog.EmbeddingVersionStampFailed(
                (ILogger?)Logger ?? NullLogger.Instance, ctx.Metadata.DocumentId.Value, ex);
        }
    }
}
