using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>
/// Refuses the report set's id, then removes the document's graph data up front when an ingest
/// sets <c>Overwrite</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>Overwrite</c> promises the old document is gone whatever happens next, and
/// <c>OverwriteBehavior</c> keeps that promise for the document stores. A replacement that fails to
/// parse or yields no chunks never reaches graph extraction or <see cref="GraphChunkRoutingBehavior"/>,
/// so without this the old graph and graph chunks stayed searchable (#1112).
/// </para>
/// <para>
/// Placed straight before <c>OverwriteBehavior</c> by <c>UseGraphRag</c> and
/// <c>UseMindMapExtraction</c>, so a document under
/// <see cref="GraphProjectionRebuilder.ReportDocumentId"/> is refused before anything is written
/// or deleted; see <see cref="ReservedDocumentId"/>.
/// </para>
/// <para>
/// Without <c>Overwrite</c> the graph is replaced when it is written, as BM25 is, so a re-ingest
/// that yields nothing leaves the old graph in place.
/// </para>
/// </remarks>
/// <param name="graphStore">The graph; absent when only a mind map without a store is registered.</param>
/// <param name="chunkStore">Where the graph's chunks are stored; absent without <c>UseGraphRag</c>.</param>
internal sealed class GraphOverwriteBehavior(IGraphStore? graphStore = null, GraphChunkStore? chunkStore = null)
    : IIngestionBehavior
{
    /// <inheritdoc/>
    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx,
        CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);
        ReservedDocumentId.ThrowIfReserved(ctx.Metadata.DocumentId.Value);

        if (ctx.Options?.Overwrite == true)
        {
            if (graphStore is not null)
            {
                await GraphDocumentRemoval.RemoveOnceAsync(ctx, graphStore, ct).ConfigureAwait(false);
            }

            if (chunkStore is not null)
            {
                await chunkStore.Store
                    .DeleteByDocumentIdAsync(ctx.Metadata.DocumentId.Value, ct)
                    .ConfigureAwait(false);
            }
        }

        return await next(ctx, ct).ConfigureAwait(false);
    }
}
