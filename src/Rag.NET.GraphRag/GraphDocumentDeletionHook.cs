using Rag.NET.Abstractions;
using Rag.NET.Graph;

namespace Rag.NET.GraphRag;

/// <summary>Removes a deleted document from the graph and from <see cref="GraphChunkStore"/>.</summary>
/// <remarks>
/// <para>
/// Registered once by <c>UseGraphRag</c> and <c>UseMindMapExtraction</c>, and called by
/// <c>IIngestor.DeleteAsync</c> (#1112). Before,
/// a delete never reached the graph: the document's entities, edges and graph chunks stayed
/// searchable, and community reports kept quoting them.
/// </para>
/// <para>
/// A deletion hook rather than an <see cref="IDocumentScopedStore"/>, because
/// <c>StorageBehavior</c> purges scoped stores on every ingest after graph extraction has written.
/// Re-ingest is handled in the pipeline: <see cref="GraphEntityExtractionBehavior"/> removes the
/// document's graph and <see cref="GraphChunkRoutingBehavior"/> replaces its graph chunks.
/// </para>
/// </remarks>
/// <param name="graphStore">The graph; absent when only a mind map without a store is registered.</param>
/// <param name="chunkStore">Where the graph's chunks are stored; absent without <c>UseGraphRag</c>.</param>
internal sealed class GraphDocumentDeletionHook(IGraphStore? graphStore = null, GraphChunkStore? chunkStore = null)
    : IDocumentDeletionHook
{
    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The communities the document touched lose their report until the next ingest runs
    /// community detection again, or <see cref="GraphProjectionRebuilder"/> runs.
    /// </para>
    /// <para>
    /// The report set's own id is passed over: no document can be ingested under it, so it has no
    /// graph data, and the report set is not a document's to delete.
    /// </para>
    /// </remarks>
    public async Task OnDocumentDeletedAsync(string documentId, CancellationToken cancellationToken = default)
    {
        if (ReservedDocumentId.IsReserved(documentId))
        {
            return;
        }

        if (graphStore is not null)
        {
            await GraphStoreGate.RemoveDocumentAsync(graphStore, documentId, cancellationToken).ConfigureAwait(false);
        }

        if (chunkStore is not null)
        {
            await chunkStore.Store.DeleteByDocumentIdAsync(documentId, cancellationToken).ConfigureAwait(false);
        }
    }
}
