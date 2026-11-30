using Rag.NET.Graph;
using Rag.NET.Ingestion;

namespace Rag.NET.GraphRag;

/// <summary>Removes an ingested document's earlier graph data once per ingest.</summary>
/// <remarks>
/// <para>
/// Two behaviours write a document's graph data during one ingest: <see cref="MindMapExtractionBehavior"/>,
/// placed before embedding, and <see cref="GraphEntityExtractionBehavior"/>, placed after it. Each
/// has to remove what an earlier ingest wrote before it writes (#1112), and each may run without the
/// other. Only the first to run may remove: if the second also did, GraphRAG extraction would delete
/// the mind map the same ingest had just written.
/// </para>
/// <para>
/// The record lives in <see cref="IngestionContext.Extensions"/>, per graph store, so it lasts one
/// ingest and two stores are each cleared once.
/// </para>
/// </remarks>
internal static class GraphDocumentRemoval
{
    private const string RemovedFromKey = "Rag.NET.GraphRag.DocumentRemovedFrom";

    /// <summary>Removes the context's document from the store, unless this ingest already did.</summary>
    /// <param name="ctx">The ingest.</param>
    /// <param name="graphStore">The store to remove it from.</param>
    /// <param name="ct">Cancels the removal.</param>
    internal static async ValueTask RemoveOnceAsync(
        IngestionContext ctx, IGraphStore graphStore, CancellationToken ct)
    {
        if (ctx.Extensions.TryGetValue(RemovedFromKey, out var value)
            && value is HashSet<IGraphStore> done
            && done.Contains(graphStore))
        {
            return;
        }

        await GraphStoreGate.RemoveDocumentAsync(graphStore, ctx.Metadata.DocumentId.Value, ct).ConfigureAwait(false);

        if (value is not HashSet<IGraphStore> removed)
        {
            removed = new HashSet<IGraphStore>(ReferenceEqualityComparer.Instance);
            ctx.Extensions[RemovedFromKey] = removed;
        }

        _ = removed.Add(graphStore);
    }
}
