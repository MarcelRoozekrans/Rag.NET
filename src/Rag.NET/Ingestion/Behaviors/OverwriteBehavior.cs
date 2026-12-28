using Rag.NET.Abstractions;
using Rag.NET.Models;
using ZeroAlloc.Inject;

namespace Rag.NET.Ingestion.Behaviors;

/// <summary>
/// Purges a document from the vector store, the BM25 index and the data manager <em>before</em>
/// the pipeline does any work, when the caller passed
/// <see cref="Models.Options.IngestionOptions.Overwrite"/>.
/// <para>
/// Those three stores are the whole of it. <see cref="IParentChunkStore"/> is deliberately not
/// touched here — it is not even injected — so parent chunks written by a previous ingest survive
/// an overwrite. They are upserted on <c>(documentId, parentChunkIndex)</c> rather than appended,
/// so this is stale-tail behaviour rather than duplication.
/// Only <see cref="IIngestor.DeleteAsync"/> purges parent chunks. Adding the purge here would
/// change what <c>Overwrite</c> means for every existing caller, so it is recorded, not done.
/// </para>
/// <para>
/// This is not what makes re-ingest a replace — <see cref="StorageBehavior"/> is: it removes the
/// append-only entries right before re-adding them, and the previous version's surplus vectors
/// right after writing the new ones (#1368). What remains here is the
/// stronger, opt-in guarantee: those three stores are cleared up front regardless of what happens
/// next, so an overwrite whose new content fails to parse or yields no chunks still leaves nothing
/// of them behind. The removals therefore overlap on the happy path (removal is idempotent) and
/// differ only on those paths.
/// </para>
/// <para>
/// The price is that a failed ingest leaves the document missing until it is ingested again. A
/// plain re-ingest removes nothing before the new version is ready to store, and on a store that can
/// trim, nothing before it is written.
/// </para>
/// </summary>
[Singleton(As = typeof(OverwriteBehavior))]
public sealed class OverwriteBehavior : IIngestionBehavior
{
    [Inject] public IVectorStore VectorStore { get; set; } = null!;
    [Inject] public IBm25Index Bm25Index { get; set; } = null!;
    [Inject(Required = false)] public IRagDataManager? DataManager { get; set; }

    /// <summary>Document-scoped stores outside this assembly — see #338.</summary>
    [Inject] public IEnumerable<IDocumentScopedStore> DocumentScopedStores { get; set; } = [];

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        if (ctx.Options?.Overwrite == true)
        {
            await VectorStore.DeleteByDocumentIdAsync(ctx.Metadata.DocumentId, ct).ConfigureAwait(false);
            Bm25Index.Remove(ctx.Metadata.DocumentId);
            DataManager?.Remove(ctx.Metadata.DocumentId);

            // Purged here for the same reason BM25 is: Overwrite promises the document is gone up
            // front WHATEVER HAPPENS NEXT, and StorageBehavior never runs when the replacement
            // fails to parse. Ingest_OverwriteThenUnparseableContent_LeavesNothingInBm25 pins the
            // reasoning for the BM25 half. #338. Without Overwrite a store's writer replaces its
            // own entries during the ingest; StorageBehavior no longer clears them (#1103).
            foreach (var store in DocumentScopedStores)
                await store.RemoveDocumentAsync(ctx.Metadata.DocumentId, ct).ConfigureAwait(false);
        }

        return await next(ctx, ct).ConfigureAwait(false);
    }
}
