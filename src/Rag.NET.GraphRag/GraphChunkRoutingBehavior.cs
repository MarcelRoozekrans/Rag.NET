using System.Runtime.InteropServices;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Telemetry;

namespace Rag.NET.GraphRag;

/// <summary>
/// Moves the graph's own chunks out of the ingestion batch and into
/// <see cref="GraphChunkStore"/>, so they never reach the store holding your documents (#247).
/// </summary>
/// <remarks>
/// <para>
/// <b>One place, rather than three.</b> <see cref="GraphEntityExtractionBehavior"/> adds entity and
/// relationship chunks to the batch and <see cref="CommunityDetectionBehavior"/> adds report chunks;
/// neither needed changing. This runs after both and before storage, takes what is tagged, and
/// writes it elsewhere. A future kind of graph chunk is separated by being tagged, without a fourth
/// edit here.
/// </para>
/// <para>
/// <b>Why not route inside <c>StorageBehavior</c>.</b> That is the obvious single point, and it is in
/// the core package — it would mean core knowing what <c>graph_type</c> means. The separation is a
/// GraphRAG concern and belongs in the GraphRAG package.
/// </para>
/// <para>
/// <b><c>graph_type</c> is the discriminator and it already exists.</b> Every synthetic chunk has
/// carried it since it was written, so no re-tagging, no re-embedding and no schema change is
/// involved — only where the chunk is put.
/// </para>
/// <para>
/// <b>Breaking for an existing index.</b> A store filled before this change still holds the synthetic
/// chunks mixed in with the articles, and nothing here removes them: this routes what is being
/// ingested now. Re-ingest to get a clean split.
/// </para>
/// <para>
/// <b>It replaces rather than adds (#1112).</b> The document's earlier graph chunks go, and a batch
/// holding community reports replaces the whole report set, stored under
/// <see cref="GraphProjectionRebuilder.ReportDocumentId"/>. Through
/// <c>DocumentReplacement.StoreReplacingAsync</c>: on a store that can delete a range of chunk
/// indices and holds no sparse vectors or can clear them (#1215), the new chunks are written first
/// and the old surplus trimmed after, so a failed write leaves no graph chunk absent, only some not
/// yet replaced (#1213). Otherwise the old chunks are deleted before the new ones are written.
/// </para>
/// <para>
/// <b>Of the document's chunks, only those below 0 are replaced (#1368).</b> Extraction numbers
/// graph chunks down from -1, and the document's own chunks run from 0 under the same id. When the
/// graph chunk store is the document store too, those stay for storage to replace. A behaviour of
/// your own that tags a chunk with <c>graph_type</c> has to number it below 0 as well.
/// </para>
/// <para>
/// <b>Report chunks are published in generation order (#1129).</b> Given the graph store, the router
/// publishes a batch's report chunks the way <see cref="CommunityDetectionBehavior"/> does with a
/// report store: under their generation's document id, retiring older generations, so two ingests
/// storing report sets out of order leave the newer one.
/// </para>
/// </remarks>
public sealed class GraphChunkRoutingBehavior : IIngestionBehavior
{
    private readonly GraphChunkStore chunkStore;
    private readonly IGraphStore? graphStore;
    private readonly IVectorStore? documentStore;

    /// <summary>Creates the router without the graph store.</summary>
    /// <remarks>
    /// It cannot record a report set as published, so it refuses a batch holding report chunks
    /// with a generation, which detection writes over a graph store that keeps a version (#1129).
    /// Report chunks without one are stored as before, replacing the set under the shared id.
    /// </remarks>
    /// <param name="chunkStore">Where the graph's chunks go.</param>
    [Obsolete("Pass the graph store too, so report chunks are published in generation order (#1129).")]
    public GraphChunkRoutingBehavior(GraphChunkStore chunkStore)
    {
        ArgumentNullException.ThrowIfNull(chunkStore);
        this.chunkStore = chunkStore;
    }

    /// <summary>Creates the router, publishing report chunks in the order the graph store records.</summary>
    /// <param name="chunkStore">Where the graph's chunks go.</param>
    /// <param name="graphStore">The graph the report chunks were committed to.</param>
    /// <remarks>
    /// Pass the document store too when it is also the graph chunk store and cannot delete a range of
    /// chunk indices: without it storage removes the graph chunks this router has just written.
    /// </remarks>
    public GraphChunkRoutingBehavior(GraphChunkStore chunkStore, IGraphStore graphStore)
    {
        ArgumentNullException.ThrowIfNull(chunkStore);
        ArgumentNullException.ThrowIfNull(graphStore);
        this.chunkStore = chunkStore;
        this.graphStore = graphStore;
    }

    /// <summary>Creates the router, knowing the store the document's own chunks go to.</summary>
    /// <param name="chunkStore">Where the graph's chunks go.</param>
    /// <param name="graphStore">The graph the report chunks were committed to.</param>
    /// <param name="documentStore">
    /// The document vector store. When it is the graph chunk store too and can only delete whole
    /// documents, storage deletes the document's graph chunks, so they are written after it (#1368).
    /// </param>
    public GraphChunkRoutingBehavior(GraphChunkStore chunkStore, IGraphStore graphStore, IVectorStore documentStore)
        : this(chunkStore, graphStore)
    {
        ArgumentNullException.ThrowIfNull(documentStore);
        this.documentStore = documentStore;
    }

    /// <summary>
    /// Whether storage deletes the whole document from the store the graph chunks go to: a shared
    /// store that cannot delete part of a document. They are then written after it.
    /// </summary>
    private bool StorageDeletesGraphChunks =>
        documentStore is not null
        && IWriteTargetLookup.SameTarget(chunkStore.Store, documentStore)
        && !DocumentReplacement.CanSpareChunksBelowZero(documentStore);

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx,
        CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);

        // The cleanup below would delete the report set for a document under its id.
        ReservedDocumentId.ThrowIfReserved(ctx.Metadata.DocumentId.Value);

        var graphChunks = new List<EmbeddedChunk>();
        var keep = new List<EmbeddedChunk>(ctx.EmbeddedChunks.Count);

        foreach (ref readonly var chunk in CollectionsMarshal.AsSpan(ctx.EmbeddedChunks))
        {
            if (chunk.Chunk.Metadata.ContainsKey("graph_type"))
            {
                graphChunks.Add(chunk);
            }
            else
            {
                keep.Add(chunk);
            }
        }

        var reports = graphChunks.FindAll(c => ReservedDocumentId.IsReserved(c.Chunk.DocumentId.Value));
        var generation = reports.Count > 0 ? ReportPublication.GenerationOf(reports[0].Chunk) : 0;
        await ThrowIfUnpublishableAsync(generation, ct).ConfigureAwait(false);

        // Replaces what an earlier ingest of this document stored (#1112), also when this one
        // yields no graph chunks: the store upserts by key, so a new version with fewer entities
        // would leave the old version's surplus chunks searchable.
        var documentId = ctx.Metadata.DocumentId.Value;
        if (graphChunks.Count == 0)
        {
            if (!StorageDeletesGraphChunks)
                await DeleteGraphChunksAsync(documentId, ct).ConfigureAwait(false);

            return await next(ctx, ct).ConfigureAwait(false);
        }

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.graphrag.route");
        activity?.SetRagNetTag("ragnet.graphrag.route.graph_chunks", graphChunks.Count);
        activity?.SetRagNetTag("ragnet.graphrag.route.document_chunks", keep.Count);

        var afterStorage = await StoreGraphChunksAsync(documentId, graphChunks, reports, generation, ct).ConfigureAwait(false);

        // Rewritten in place: IngestionContext exposes EmbeddedChunks as a List the pipeline shares,
        // so the downstream StorageBehavior must see the reduced batch rather than a copy of it.
        ctx.EmbeddedChunks.Clear();
        ctx.EmbeddedChunks.AddRange(keep);

        // Storage runs it before it stamps the document, so a failure does not leave the document
        // looking current without its graph chunks.
        if (afterStorage.Count > 0)
        {
            Func<CancellationToken, Task> write = token => chunkStore.Store.StoreAsync(afterStorage, token);
            ctx.Extensions[DocumentReplacement.AfterVectorsStoredKey] = write;
        }

        return await next(ctx, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores the batch's graph chunks, and returns those storage has to write after its own.
    /// </summary>
    private async Task<List<EmbeddedChunk>> StoreGraphChunksAsync(
        string documentId, List<EmbeddedChunk> graphChunks, List<EmbeddedChunk> reports, long generation, CancellationToken ct)
    {
        var afterStorage = StorageDeletesGraphChunks
            ? graphChunks.FindAll(c => !ReservedDocumentId.IsReserved(c.Chunk.DocumentId.Value))
            : [];
        if (reports.Count > 0)
        {
            await StoreWithReportsAsync(documentId, afterStorage.Count > 0 ? reports : graphChunks, reports, generation, ct)
                .ConfigureAwait(false);
        }
        else if (afterStorage.Count == 0)
        {
            await DocumentReplacement.StoreReplacingAsync(
                chunkStore.Store, graphChunks, [ReplacedDocument.GraphChunks(documentId)], ct).ConfigureAwait(false);
        }

        return afterStorage;
    }

    /// <summary>Removes the document's earlier graph chunks, and not its own chunks in a shared store.</summary>
    private Task DeleteGraphChunksAsync(string documentId, CancellationToken ct) =>
        DocumentReplacement.DeleteAsync(chunkStore.Store, ReplacedDocument.GraphChunks(documentId), ct);

    /// <summary>Refuses report chunks with a generation this router cannot record as published.</summary>
    /// <remarks>
    /// Checked before any write. Without the graph store nothing records the generation as
    /// published, so detection would stay due and run again on every ingest (#1129).
    /// </remarks>
    /// <param name="generation">The batch's report generation; 0 when it has none.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The generation cannot be published here.</exception>
    private async Task ThrowIfUnpublishableAsync(long generation, CancellationToken ct)
    {
        if (generation > 0 && (graphStore is null || await graphStore.GetGraphVersionAsync(ct).ConfigureAwait(false) is null))
        {
            throw new InvalidOperationException(
                $"Community report chunks of generation {generation} need the graph store to be published. "
                + $"Construct {nameof(GraphChunkRoutingBehavior)} with the {nameof(IGraphStore)} the communities "
                + "were committed to, or give CommunityDetectionBehavior a report store.");
        }
    }

    /// <summary>Stores a batch that holds a detection run's report set.</summary>
    /// <remarks>
    /// A set stamped with a generation is published through the graph store's record when the
    /// router has the store. Otherwise the set replaces the one under the shared id, as before #1129.
    /// </remarks>
    /// <param name="documentId">The document being ingested, whose previous graph chunks are replaced.</param>
    /// <param name="graphChunks">Every graph chunk of the batch.</param>
    /// <param name="reports">The report chunks among them.</param>
    /// <param name="generation">Their generation; 0 for chunks written without one.</param>
    /// <param name="ct">Cancels the writes.</param>
    private async Task StoreWithReportsAsync(
        string documentId, List<EmbeddedChunk> graphChunks, List<EmbeddedChunk> reports, long generation, CancellationToken ct)
    {
        if (generation > 0 && graphStore is not null)
        {
            var others = graphChunks.FindAll(c => !ReservedDocumentId.IsReserved(c.Chunk.DocumentId.Value));
            if (others.Count > 0)
            {
                await DocumentReplacement.StoreReplacingAsync(
                    chunkStore.Store, others, [ReplacedDocument.GraphChunks(documentId)], ct).ConfigureAwait(false);
            }

            _ = await ReportPublication.PublishAsync(graphStore, chunkStore.Store, generation, reports, ct).ConfigureAwait(false);

            // A batch with reports but no graph chunks of its own document: the earlier ones go
            // only once the reports are published, so a failed publication leaves them.
            if (others.Count == 0)
            {
                await DeleteGraphChunksAsync(documentId, ct).ConfigureAwait(false);
            }

            return;
        }

        // A detection run's reports are the whole set, under one id, so the previous set goes.
        // Under the lock GraphChunkReembedder holds while it re-embeds that set (#1189).
        using var held = await DocumentLocks.Shared
            .AcquireAsync(GraphProjectionRebuilder.ReportDocumentId, ct).ConfigureAwait(false);
        await DocumentReplacement.StoreReplacingAsync(
            chunkStore.Store,
            graphChunks,
            [ReplacedDocument.GraphChunks(documentId), ReplacedDocument.Whole(GraphProjectionRebuilder.ReportDocumentId)],
            ct).ConfigureAwait(false);
    }
}
