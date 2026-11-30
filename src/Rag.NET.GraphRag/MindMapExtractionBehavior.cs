using Rag.NET.Ingestion;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>
/// Ingestion behavior that extracts a mind-map from the full document text.
/// Only runs when MindMapOptions.ExtractAtIngestion is true.
/// </summary>
/// <remarks>
/// Before it writes, it removes what an earlier ingest of the document wrote to the graph store
/// (#1112), so a re-ingest replaces the map rather than appending to it. GraphRAG extraction later
/// in the same ingest then leaves the new map in place.
/// </remarks>
public sealed class MindMapExtractionBehavior(MindMapExtractor extractor, MindMapOptions options)
    : IIngestionBehavior
{
    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx,
        CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        if (options.ExtractAtIngestion && extractor.GraphStore is { } graphStore)
        {
            await GraphDocumentRemoval.RemoveOnceAsync(ctx, graphStore, ct).ConfigureAwait(false);
        }

        if (options.ExtractAtIngestion && ctx.Chunks.Count > 0)
        {
            var fullText = string.Join("\n\n", ctx.Chunks.Select(c => c.Text));
            var documentId = ctx.Metadata.DocumentId.ToString();
            // The whole document's chunks are the map's sources: it is written from all of them, and
            // GraphRAG's retrieval guards judge its nodes by them (#1111).
            var sourceChunkIds = new List<string>(ctx.Chunks.Count);
            foreach (var chunk in ctx.Chunks)
            {
                sourceChunkIds.Add(GraphChunkId.Format(chunk));
            }

            await extractor.ExtractAsync(fullText, documentId, sourceChunkIds, ct).ConfigureAwait(false);
        }

        return await next(ctx, ct).ConfigureAwait(false);
    }
}
