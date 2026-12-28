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

    /// <summary>No longer read: a store written during ingestion replaces its own entries (#1103).</summary>
    /// <remarks>
    /// This behaviour used to remove the document from every document-scoped store after storing,
    /// which deleted the RAPTOR leaves an earlier behaviour had just written for that very ingest,
    /// so a corpus-scope leaf store never held more than the document being ingested. Kept so
    /// existing code that sets it still compiles, to be removed in the next major;
    /// <c>OverwriteBehavior</c> and
    /// <c>PipelineIngestor.DeleteAsync</c> still clear these stores.
    /// </remarks>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [Inject] public IEnumerable<IDocumentScopedStore> DocumentScopedStores { get; set; } = [];

    /// <summary>One-time flag for the identity-unresolvable warning (0 = not yet logged).</summary>
    private int _identityWarningLogged;

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        using var activity = RagTelemetry.ActivitySource.StartActivity("ragnet.store");
        activity?.SetRagNetTag("ragnet.document.id", ctx.Metadata.DocumentId.Value);
        activity?.SetRagNetTag("ragnet.chunk.count", ctx.EmbeddedChunks.Count);
        activity?.SetRagNetTag("ragnet.vector.store", VectorStore.GetType().Name);

        // A behaviour that emptied the batch after chunking leaves nothing to replace the document
        // with, so the previous version stays in every store, as when a document yields no chunks
        // (#1368). Under Overwrite it is already gone.
        var keepsPrevious = ctx.Options?.Overwrite != true
            && !ctx.EmbeddedChunks.Exists(c => c.Chunk.DocumentId == ctx.Metadata.DocumentId);
        if (keepsPrevious)
            RagPipelineLog.DocumentYieldedNoChunks((ILogger?)Logger ?? NullLogger.Instance, ctx.Metadata.DocumentId.Value);

        // Only the vector store gets the stamped copies: BM25 and the data manager keep the chunks
        // as they are (#1104).
        var modelId = ResolveModelId(ctx);
        var stamped = EmbeddingModelStamp.Apply(ctx.EmbeddedChunks, modelId);
        await StoreVectorsAsync(ctx, stamped, keepsPrevious, ct).ConfigureAwait(false);
        if (ctx.Extensions.Remove(DocumentReplacement.AfterVectorsStoredKey, out var after)
            && after is Func<CancellationToken, Task> write)
        {
            await write(ct).ConfigureAwait(false);
        }

        await StoreSparseVectorsAsync(ctx, stamped, ct).ConfigureAwait(false);

        RagTelemetry.ChunksStored.Add(ctx.EmbeddedChunks.Count);

        ctx.Progress?.Report(new()
        {
            Stage = IngestionProgressStage.Storing,
            DocumentId = ctx.Metadata.DocumentId,
            Current = ctx.EmbeddedChunks.Count,
            Total = ctx.EmbeddedChunks.Count,
            Message = $"Stored {ctx.EmbeddedChunks.Count} chunks",
        });

        // Storing is a replace, not an append — see RemovePreviousAppendOnlyEntries.
        RemovePreviousAppendOnlyEntries(ctx, keepsPrevious);

        foreach (ref readonly var ec in CollectionsMarshal.AsSpan(ctx.EmbeddedChunks))
            Bm25Index.Add(ec.Chunk);

        if (!keepsPrevious)
        {
            DataManager?.Add(ctx.Metadata, ctx.Chunks);
            await StampEmbeddingVersionAsync(ctx, modelId, ct).ConfigureAwait(false);
        }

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
    /// The vector store's half is <see cref="StoreVectorsAsync"/>.
    /// </para>
    /// </summary>
    private void RemovePreviousAppendOnlyEntries(IngestionContext ctx, bool keepsPrevious)
    {
        if (!keepsPrevious)
        {
            Bm25Index.Remove(ctx.Metadata.DocumentId);
            DataManager?.Remove(ctx.Metadata.DocumentId);
        }

        // One ingest can carry chunks belonging to another document -- the corpus RAPTOR tree is
        // appended to whichever article triggered the rebuild, under raptor://corpus-tree. Purging
        // only Metadata.DocumentId left those postings to accumulate on every rebuild, without
        // bound, which is exactly what this method exists to prevent (#336). StoreVectorsAsync
        // deletes the same ids from the vector store (#1103).
        foreach (var documentId in ctx.AdditionalAppendOnlyPurgeIds)
        {
            Bm25Index.Remove(documentId);
            DataManager?.Remove(documentId);
        }

        // Document-scoped stores are not cleared here (#1103). Their writers run before this
        // behaviour, so clearing them here deleted the entries this very ingest had just written:
        // the RAPTOR leaf store never held more than the document being ingested. A writer
        // replaces its own entries instead; see IDocumentScopedStore.
    }

    /// <summary>
    /// Writes the dense vectors, replacing the ingesting document's previous chunks and every
    /// document in <see cref="IngestionContext.AdditionalAppendOnlyPurgeIds"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The vector store upserts on <c>(documentId, chunkIndex)</c>, so a shorter version, or one
    /// with a smaller RAPTOR tree, used to leave the old surplus searchable (#1103, #1368). The new
    /// chunks are written first and the surplus trimmed after, so a failed write removes nothing,
    /// though a store that writes in batches may already have replaced some chunks. A store that
    /// cannot trim gets the document deleted before it is written, and a failed write leaves it
    /// missing; see <see cref="DocumentReplacement"/>. A failed trim fails the ingest, so nothing records the
    /// document as current and a retry removes the surplus.
    /// </para>
    /// <para>
    /// <b>The ingesting document is replaced from index 0 up.</b> Chunks below 0 are GraphRAG's,
    /// which may have been written to this same store moments ago; their router replaces them.
    /// </para>
    /// </remarks>
    private Task StoreVectorsAsync(
        IngestionContext ctx, IReadOnlyList<EmbeddedChunk> chunks, bool keepsPrevious, CancellationToken ct)
    {
        var documentId = ctx.Metadata.DocumentId.Value;
        var replaced = new List<ReplacedDocument>(ctx.AdditionalAppendOnlyPurgeIds.Count + 1);
        if (!keepsPrevious && !ctx.AdditionalAppendOnlyPurgeIds.Contains(documentId))
            replaced.Add(ReplacedDocument.OwnChunks(documentId));

        replaced.AddRange(ctx.AdditionalAppendOnlyPurgeIds.Select(ReplacedDocument.Whole));
        return DocumentReplacement.StoreReplacingAsync(VectorStore, chunks, replaced, ct);
    }

    /// <summary>
    /// Persists the sparse vectors computed by <see cref="SparseEmbeddingBehavior"/>, when
    /// present and the store is sparse-capable. Degraded, never broken: a sparse storage
    /// failure is logged and ingestion completes dense-only (the dense vectors are already
    /// stored at this point).
    /// </summary>
    private async Task StoreSparseVectorsAsync(IngestionContext ctx, IReadOnlyList<EmbeddedChunk> chunks, CancellationToken ct)
    {
        if (ctx.SparseVectors is not { Count: > 0 } sparseVectors || VectorStore is not ISparseSearchable sparseStore)
            return;

        if (sparseVectors.Count != chunks.Count)
        {
            RagPipelineLog.SparseStorageFailed(
                (ILogger?)Logger ?? NullLogger.Instance, ctx.Metadata.DocumentId.Value,
                new InvalidOperationException(
                    $"Sparse vector count ({sparseVectors.Count}) does not match embedded chunk count ({chunks.Count})."));
            return;
        }

        try
        {
            var items = new List<(EmbeddedChunk Chunk, SparseVector Sparse)>(sparseVectors.Count);
            for (var i = 0; i < sparseVectors.Count; i++)
                items.Add((chunks[i], sparseVectors[i]));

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
    /// The model identity to stamp on this batch's chunks and on the document, or
    /// <see langword="null"/> when there is nothing to stamp: versioning is off, the batch is empty,
    /// or the identity does not resolve, which is logged once.
    /// </summary>
    private string? ResolveModelId(IngestionContext ctx)
    {
        if (VersionStore is null || ctx.EmbeddedChunks.Count == 0)
            return null;

        var modelId = EmbeddingModelIdentity.Resolve(Embedder, VersioningOptions, EmbeddingPurposeOptions);
        if (modelId is null && Interlocked.Exchange(ref _identityWarningLogged, 1) == 0)
            RagPipelineLog.EmbeddingVersionIdentityUnresolvable((ILogger?)Logger ?? NullLogger.Instance);

        return modelId;
    }

    /// <summary>
    /// Stamps the embedding model version after a successful store, when an
    /// <see cref="IEmbeddingVersionStore"/> is registered and the model identity resolves.
    /// Degraded, never broken: a stamp failure is logged and ingestion still succeeds
    /// (the vectors are already stored). Without an identity nothing is stamped; see
    /// <see cref="ResolveModelId"/>.
    /// </summary>
    private async Task StampEmbeddingVersionAsync(IngestionContext ctx, string? modelId, CancellationToken ct)
    {
        if (VersionStore is null || modelId is null)
            return;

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
