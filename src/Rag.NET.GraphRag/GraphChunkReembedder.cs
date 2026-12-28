using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.GraphRag;

/// <summary>
/// Re-embeds the vectors in <see cref="GraphChunkStore"/> from the text they already store: entity
/// and relationship chunks, and the published community report set (#1189).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> <c>ReindexStaleAsync</c> re-embedded a stale document's chunks in the main
/// vector store only. After a model switch or a purpose-profile change, local and global search
/// embedded the query the new way and compared it with graph vectors embedded the old way, and the
/// only fix was to re-ingest every document, which ran entity extraction with the LLM again.
/// </para>
/// <para>
/// <b>Registered by <c>UseGraphRag</c> as an <see cref="IReindexParticipant"/>,</b> so
/// <c>ReindexStaleAsync(services)</c> re-embeds a stale document's entity and relationship chunks
/// with it, before its stamp, and re-embeds the report set when its stamp is stale. Nothing calls
/// the LLM.
/// </para>
/// <para>
/// <b><see cref="ReembedAllAsync"/> is the one-time catch-up</b> for installs that ran
/// <c>ReindexStaleAsync</c> before this release: their documents are stamped current while their
/// graph chunks were embedded the old way, and nothing recorded it.
/// </para>
/// <para>
/// <b>Chunks are read back by key.</b> Extraction stores a document's graph chunks under its own id
/// at contiguous indices from -1 down, entities first, then relationships; detection stores a report
/// set the same way under its set's id. The store therefore has to implement
/// <see cref="IChunkLookup"/>, as every bundled store does. A store need not replace a chunk
/// stored again under its key, as a Qdrant collection written by an earlier version did not, so
/// a write deletes
/// first, by the document's or the report set's id, then stores the chunks with their stored text
/// and metadata. When the graph chunk store is the document store, a document's graph chunks go to
/// the run as <see cref="IReindexWrite.DocumentChunks"/>, which stores them with the document's own.
/// </para>
/// <para>
/// <b>Missing graph chunks fail the document.</b> A document that contributed an extracted entity
/// to the graph, by <see cref="IGraphStore.GetDocumentContributionsAsync"/>, has entity chunks, also
/// when the merged entity names another document as its source. When none can be read, because a write after a delete failed
/// or the store cannot read them back, returning nothing would let the run stamp the document
/// current with its graph chunks gone. The document fails instead, with a message to re-ingest it.
/// </para>
/// </remarks>
public sealed partial class GraphChunkReembedder : IReindexParticipant
{
    /// <summary>How many keys one lookup asks for.</summary>
    private const int PageSize = 256;

    private readonly GraphChunkStore _chunkStore;
    private readonly IGraphStore _graphStore;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly EmbeddingPurposeOptions? _embeddingPurpose;
    private readonly EmbeddingVersioningOptions? _versioning;
    private readonly ILogger _logger;
    private readonly IVectorStore? _documentStore;

    /// <summary>Whether the graph store answers the contribution lookup itself, rather than by the default.</summary>
    private readonly bool _ownContributionLookup;

    /// <summary>
    /// The documents with an extracted entity, read once per run from the full graph, for a store
    /// whose contribution lookup is the default full-graph read.
    /// </summary>
    private readonly ConditionalWeakTable<ReindexEmbedding, Task<HashSet<string>>> _extracted = new();

    /// <summary>Creates the re-embedder; <c>UseGraphRag</c> registers one.</summary>
    /// <param name="chunkStore">The graph's chunk store.</param>
    /// <param name="graphStore">The graph store, for the documents it names and the published report generation.</param>
    /// <param name="embedder">The current embedding generator, for <see cref="ReembedAllAsync"/>.</param>
    /// <param name="embeddingPurpose">The purpose hook, if registered.</param>
    /// <param name="versioning">The versioning options, if registered.</param>
    /// <param name="logger">Logs each failure, if any.</param>
    /// <param name="documentStore">
    /// The document vector store, compared with the graph chunk store to tell whether the re-index has
    /// to store a document's graph chunks together with its own.
    /// </param>
    internal GraphChunkReembedder(
        GraphChunkStore chunkStore,
        IGraphStore graphStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        EmbeddingVersioningOptions? versioning,
        ILogger<GraphChunkReembedder>? logger = null,
        IVectorStore? documentStore = null)
    {
        ArgumentNullException.ThrowIfNull(chunkStore);
        ArgumentNullException.ThrowIfNull(graphStore);
        ArgumentNullException.ThrowIfNull(embedder);
        _chunkStore = chunkStore;
        _graphStore = graphStore;
        _embedder = embedder;
        _embeddingPurpose = embeddingPurpose;
        _versioning = versioning;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _documentStore = documentStore;
        _ownContributionLookup = OverridesContributionLookup(graphStore);
    }

    /// <summary>Whether the graph chunk store is the document store.</summary>
    private bool Shared => _documentStore is not null && IWriteTargetLookup.SameTarget(_chunkStore.Store, _documentStore);

    /// <summary>
    /// Runs after a report set is read and re-embedded and before it is stored, so a test can
    /// publish a newer generation in between.
    /// </summary>
    internal Func<CancellationToken, Task>? ReportSetEmbeddedForTesting { get; set; }

    /// <inheritdoc/>
    public async Task<IReindexWrite?> PrepareDocumentAsync(
        string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(embedding);

        var chunks = await ReadAsync(Lookup(), documentId, cancellationToken).ConfigureAwait(false);
        if (chunks.Count == 0)
        {
            if (await ExtractedEntitiesAsync(documentId, embedding, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"GraphRAG's chunk store holds no entity or relationship chunks for document '{documentId}', "
                    + "although the graph records entities extracted from it. They were lost, or the store cannot "
                    + "read them back by key. Re-ingest the document to write them again.");
            }

            return null;
        }

        var embedded = await EmbedAsync(chunks, embedding, reportStamp: false, cancellationToken).ConfigureAwait(false);

        // In a shared store the run stores them in the same replacement as the document's own chunks,
        // so a failed write loses neither (#1104).
        if (Shared)
        {
            return new WrittenByTheRun(embedded);
        }

        // Two store objects can reach one collection without looking shared, and the document's own
        // chunks were just stored there, so only the chunks below 0 are replaced (#1368). A store that
        // cannot delete those alone loses the document's own chunks in that case; the delete stays,
        // because such a store may not replace by key.
        return new Write(_chunkStore.Store, ReplacedDocument.GraphChunks(documentId), embedded);
    }

    /// <inheritdoc/>
    /// <remarks>The document store when the graph chunks are kept in it, and none otherwise.</remarks>
    public IVectorStore? DocumentStore => Shared ? _documentStore : null;

    /// <inheritdoc/>
    /// <remarks>
    /// Re-embeds the published community report set when its stamp differs from the run's model or
    /// dimension, under the id it is stored under, which is the id listed in the result.
    /// </remarks>
    public Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        ArgumentNullException.ThrowIfNull(mode);

        return ReembedReportsAsync(embedding, mode, force: false, cancellationToken);
    }

    /// <summary>
    /// Re-embeds every graph chunk of every document the graph names, and the published report set,
    /// whatever their stamps say. The one-time step after upgrading an install that already ran
    /// <c>ReindexStaleAsync</c> after a model switch.
    /// </summary>
    /// <remarks>
    /// The documents are those the graph names: each entity's and relationship's
    /// <see cref="GraphEntity.SourceDocumentId"/>, and the documents of an entity's
    /// <see cref="GraphEntity.SourceChunkIds"/>, which keep every document that contributed to a
    /// merged entity while its source document id names only one. Each is re-embedded under its
    /// document lock, so an ingest or a delete of it waits. A failure is listed with the document's id
    /// and the run continues. Document stamps are not changed. When the graph chunk store is the
    /// document store, a document's graph chunks are stored again without a delete, which would also
    /// remove the document's own chunks; on a store that does not replace a chunk by its key, such as
    /// a Qdrant collection with points from an earlier version until <c>MigratePointIdsAsync</c>
    /// moves them, the old vectors then stay beside the new ones.
    /// </remarks>
    /// <param name="ingestionOptions">Sets the embedding batch size, if any.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>
    /// The documents and the report set re-embedded, in <see cref="ReindexResult.Reindexed"/>, and
    /// those that failed, in <see cref="ReindexResult.Failed"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The embedding model identity is unresolvable, as <c>ReindexStaleAsync</c> reports it.
    /// </exception>
    public async Task<ReindexResult> ReembedAllAsync(
        IngestionOptions? ingestionOptions = null, CancellationToken cancellationToken = default)
    {
        var modelId = EmbeddingModelIdentity.Resolve(_embedder, _versioning, _embeddingPurpose)
            ?? throw new InvalidOperationException(
                "Cannot re-embed the graph: the embedding model identity is unresolvable. The embedding generator "
                + "exposes no EmbeddingGeneratorMetadata with a model id — set EmbeddingVersioningOptions.ModelId "
                + "explicitly (UseEmbeddingVersioning(o => o.ModelId = \"...\")).");
        var embedding = new ReindexEmbedding(
            _embedder, modelId, _embeddingPurpose, (ingestionOptions ?? new IngestionOptions()).EmbedBatchSize);

        var reindexed = new List<string>();
        var failed = new List<(string DocumentId, string Error)>();

        var sources = await ReadSourcesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var documentId in sources.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await ReembedDocumentAsync(documentId, embedding, cancellationToken).ConfigureAwait(false))
                {
                    reindexed.Add(documentId);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogReembedFailed(_logger, documentId, ex);
                failed.Add((documentId, ex.Message));
            }
        }

        var reports = await ReembedReportsAsync(
            embedding, new ReindexCorpusMode { IncludeUnstamped = true }, force: true, cancellationToken).ConfigureAwait(false);
        foreach (var outcome in reports)
        {
            if (outcome.Kind == ReindexOutcomeKind.Reindexed)
            {
                reindexed.Add(outcome.DocumentId);
            }
            else
            {
                failed.Add((outcome.DocumentId, outcome.Error ?? "Re-embedding failed."));
            }
        }

        return new ReindexResult { Reindexed = reindexed, ReportedStale = [], Failed = failed };
    }

    private async Task<bool> ReembedDocumentAsync(string documentId, ReindexEmbedding embedding, CancellationToken ct)
    {
        using var held = await DocumentLocks.Shared.AcquireAsync(documentId, ct).ConfigureAwait(false);
        var write = await PrepareDocumentAsync(documentId, embedding, ct).ConfigureAwait(false);
        if (write is null)
        {
            return false;
        }

        // No run replaces the document here, so its graph chunks are stored over the old ones.
        if (write is WrittenByTheRun shared)
        {
            await _chunkStore.Store.StoreAsync(shared.DocumentChunks, ct).ConfigureAwait(false);
        }
        else
        {
            await write.WriteAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Re-embeds the report set global search reads: the current generation's, or the shared id's.</summary>
    private async Task<IReadOnlyList<ReindexOutcome>> ReembedReportsAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, bool force, CancellationToken ct)
    {
        var state = await _graphStore.GetReportPublicationAsync(ct).ConfigureAwait(false);
        var generation = state?.Generation ?? 0;
        if (generation > 0)
        {
            return await ReembedSetAsync(
                ReportPublication.DocumentIdFor(generation), generation, embedding, mode, force, ct).ConfigureAwait(false);
        }

        // The shared id has no generation to compare against, so the publish path and this one take
        // the same lock instead (#1189). Like the document lock, it orders writers in one process.
        using var held = await DocumentLocks.Shared
            .AcquireAsync(GraphProjectionRebuilder.ReportDocumentId, ct).ConfigureAwait(false);
        return await ReembedSetAsync(GraphProjectionRebuilder.ReportDocumentId, 0, embedding, mode, force, ct)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ReindexOutcome>> ReembedSetAsync(
        string setId, long generation, ReindexEmbedding embedding, ReindexCorpusMode mode, bool force, CancellationToken ct)
    {
        try
        {
            var chunks = await ReadAsync(Lookup(), setId, ct).ConfigureAwait(false);
            if (chunks.Count == 0)
            {
                return [];
            }

            if (!force)
            {
                var status = await StatusAsync(chunks, embedding, ct).ConfigureAwait(false);
                if (status == SetStatus.Fresh)
                {
                    return [];
                }

                if (status == SetStatus.Unstamped && (!mode.IncludeUnstamped || mode.ReportOnly))
                {
                    return [new ReindexOutcome(setId, ReindexOutcomeKind.Unstamped)];
                }

                if (mode.ReportOnly)
                {
                    return [new ReindexOutcome(setId, ReindexOutcomeKind.ReportedStale)];
                }
            }

            var embedded = await EmbedAsync(chunks, embedding, reportStamp: true, ct).ConfigureAwait(false);
            if (ReportSetEmbeddedForTesting is { } hook)
            {
                await hook(ct).ConfigureAwait(false);
            }

            // The set's id holds only the set, so replacing everything under it replaces the set on
            // any store.
            await new Write(_chunkStore.Store, ReplacedDocument.Whole(setId), embedded).WriteAsync(ct).ConfigureAwait(false);

            if (!await StillCurrentAsync(generation, ct).ConfigureAwait(false))
            {
                // A newer generation was committed while this set was re-embedded. Its publisher
                // deletes this set, and may already have done so before the store above put it back.
                // That holds for the shared id too: a versioned publisher deletes it without its lock.
                await _chunkStore.Store.DeleteByDocumentIdAsync(setId, ct).ConfigureAwait(false);
                return [];
            }

            return [new ReindexOutcome(setId, ReindexOutcomeKind.Reindexed)];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogReembedFailed(_logger, setId, ex);
            return [new ReindexOutcome(setId, ReindexOutcomeKind.Failed, ex.Message)];
        }
    }

    /// <summary>
    /// Whether the set is still the one global search reads. A graph store that keeps no publication
    /// state has only the shared id, which stays current.
    /// </summary>
    private async Task<bool> StillCurrentAsync(long generation, CancellationToken ct)
    {
        var state = await _graphStore.GetReportPublicationAsync(ct).ConfigureAwait(false);
        return state is null ? generation == 0 : state.Generation == generation;
    }

    private enum SetStatus
    {
        Fresh,
        Stale,
        Unstamped,
    }

    private static async Task<SetStatus> StatusAsync(
        IReadOnlyList<TextChunk> chunks, ReindexEmbedding embedding, CancellationToken ct)
    {
        var status = SetStatus.Fresh;
        foreach (var chunk in chunks)
        {
            if (!GraphEmbeddingStamp.TryRead(chunk, out var modelId, out var dimension))
            {
                return SetStatus.Unstamped;
            }

            if (status == SetStatus.Fresh
                && (!string.Equals(modelId, embedding.ModelId, StringComparison.Ordinal)
                    || dimension != await embedding.GetDimensionAsync(ct).ConfigureAwait(false)))
            {
                status = SetStatus.Stale;
            }
        }

        return status;
    }

    /// <summary>
    /// The chunk store's lookup, which must read back every chunk it holds: a write deletes by id
    /// before it stores what was read, so a chunk the lookup cannot return would be lost. Of a
    /// federation that is the primary's, or a chunk only a secondary holds would be copied into it.
    /// </summary>
    private IChunkLookup Lookup() =>
        IWriteTargetLookup.Of(_chunkStore.Store) is { } lookup
            ? lookup
            : throw new InvalidOperationException(
                $"GraphRAG's chunk store, {_chunkStore.Store.GetType().Name}, cannot read back every chunk it holds by key: "
                + $"it does not implement {nameof(IChunkLookup)}, or its {nameof(IChunkLookup.SupportsLookupOfEveryChunk)} is false. "
                + "Its entity, relationship and community report chunks are left as they are rather than deleted and "
                + $"partly rewritten. Use a vector store whose {nameof(IChunkLookup)} covers every chunk for UseGraphRag(chunks: ...).");

    /// <summary>
    /// Reads the graph chunks stored under one id, from index -1 down, a page at a time until a page
    /// comes back short. Graph chunk indices are contiguous by construction.
    /// </summary>
    private static async Task<IReadOnlyList<TextChunk>> ReadAsync(IChunkLookup lookup, string id, CancellationToken ct)
    {
        var found = new List<TextChunk>();
        for (var start = 1; ; start += PageSize)
        {
            var keys = new ChunkKey[PageSize];
            for (var i = 0; i < PageSize; i++)
            {
                keys[i] = new ChunkKey(id, -(start + i));
            }

            var page = await lookup.GetChunksAsync(keys, ct).ConfigureAwait(false);
            foreach (var chunk in page)
            {
                if (chunk.ChunkIndex < 0 && chunk.Metadata.ContainsKey("graph_type"))
                {
                    found.Add(chunk);
                }
            }

            if (page.Count < PageSize)
            {
                break;
            }
        }

        found.Sort((a, b) => b.ChunkIndex.CompareTo(a.ChunkIndex));
        return found;
    }

    /// <summary>
    /// Embeds stored chunks and names the new model in <see cref="ReservedMetadataKeys.EmbeddingModel"/>,
    /// because the metadata read back can name the old one (#1104).
    /// </summary>
    private static async Task<IReadOnlyList<EmbeddedChunk>> EmbedAsync(
        IReadOnlyList<TextChunk> chunks, ReindexEmbedding embedding, bool reportStamp, CancellationToken ct)
    {
        var vectors = await embedding.EmbedDocumentsAsync([.. chunks.Select(c => c.Text)], ct).ConfigureAwait(false);
        var embedded = new List<EmbeddedChunk>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = reportStamp
                ? chunks[i] with { Metadata = GraphEmbeddingStamp.With(chunks[i].Metadata, embedding.ModelId, vectors[i].Length) }
                : chunks[i];
            embedded.Add(new EmbeddedChunk { Chunk = chunk, Embedding = vectors[i] });
        }

        return EmbeddingModelStamp.Apply(embedded, embedding.ModelId);
    }

    /// <summary>
    /// Whether the graph records an entity extracted from the document, which then has entity chunks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asks the graph store per document (#1197): a merged entity takes its type and source document
    /// from its last write, so the full graph loses every earlier contributor. A contribution counts
    /// when its type is known and is not a mind-map node's, as mind maps write no graph chunks.
    /// </para>
    /// <para>
    /// A store that keeps the default lookup would answer each document with a full graph read, and
    /// a run meets every mind-map-only document here. For such a store the run reads the graph once
    /// and answers every document from it, as the default would.
    /// </para>
    /// </remarks>
    private async Task<bool> ExtractedEntitiesAsync(string documentId, ReindexEmbedding embedding, CancellationToken ct)
    {
        if (!_ownContributionLookup)
        {
            var extracted = await _extracted.GetValue(embedding, _ => ReadExtractedAsync(ct)).ConfigureAwait(false);
            return extracted.Contains(documentId);
        }

        var contributions = await _graphStore.GetDocumentContributionsAsync(documentId, ct).ConfigureAwait(false);
        return contributions.Any(c => IsExtracted(c.Type));
    }

    /// <summary>Reads the documents the default contribution lookup reports an extracted entity for.</summary>
    private async Task<HashSet<string>> ReadExtractedAsync(CancellationToken ct)
    {
        var graph = await _graphStore.GetFullGraphAsync(ct).ConfigureAwait(false);
        var extracted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in graph.Entities)
        {
            if (!string.IsNullOrEmpty(entity.SourceDocumentId) && IsExtracted(entity.Type))
            {
                extracted.Add(entity.SourceDocumentId);
            }
        }

        return extracted;
    }

    private static bool IsExtracted(string? type) =>
        type is not null && !string.Equals(type, MindMapNodeType, StringComparison.Ordinal);

    /// <summary>Whether the store's type implements the contribution lookup, rather than inheriting the default.</summary>
    private static bool OverridesContributionLookup(IGraphStore store)
    {
        var map = store.GetType().GetInterfaceMap(typeof(IGraphStore));
        for (var i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (string.Equals(map.InterfaceMethods[i].Name, nameof(IGraphStore.GetDocumentContributionsAsync), StringComparison.Ordinal))
            {
                return map.TargetMethods[i].DeclaringType != typeof(IGraphStore);
            }
        }

        return true;
    }

    /// <summary>Reads which documents the graph names: every one an entity or relationship records.</summary>
    /// <remarks>
    /// A merged entity keeps the chunk ids of every document that contributed, extraction and mind
    /// maps alike, while its source document id names only its last writer, so both are read.
    /// </remarks>
    private async Task<HashSet<string>> ReadSourcesAsync(CancellationToken ct)
    {
        var graph = await _graphStore.GetFullGraphAsync(ct).ConfigureAwait(false);
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in graph.Entities)
        {
            AddSource(all, entity.SourceDocumentId);
            AddChunkSources(all, entity.SourceChunkIds);
        }

        foreach (var relationship in graph.Relationships)
        {
            AddSource(all, relationship.SourceDocumentId);
            AddChunkSources(all, relationship.SourceChunkIds);
        }

        return all;
    }

    private static void AddChunkSources(HashSet<string> sources, IReadOnlyList<string> chunkIds)
    {
        foreach (var chunkId in chunkIds)
        {
            if (GraphChunkId.TryParse(chunkId, out var key))
            {
                AddSource(sources, key.DocumentId);
            }
        }
    }

    private static void AddSource(HashSet<string> sources, string? documentId)
    {
        if (!string.IsNullOrEmpty(documentId) && !ReservedDocumentId.IsReserved(documentId))
        {
            sources.Add(documentId);
        }
    }

    /// <summary>The entity type mind-map nodes are written with; mind maps write no graph chunks.</summary>
    private const string MindMapNodeType = "mind_map_node";

    /// <summary>
    /// Replaces the graph chunks <paramref name="replaced"/> covers with these. On
    /// a store that can delete a range of chunk indices and holds no sparse vectors or can clear them
    /// (#1215), they are written first and the rest trimmed after, so a failed write leaves no chunk
    /// absent, only some still on their old vectors (#1213). Otherwise the old ones are deleted
    /// first.
    /// </summary>
    private sealed class Write(IVectorStore store, ReplacedDocument replaced, IReadOnlyList<EmbeddedChunk> chunks) : IReindexWrite
    {
        public Task WriteAsync(CancellationToken cancellationToken = default) =>
            DocumentReplacement.StoreReplacingAsync(store, chunks, [replaced], cancellationToken);
    }

    /// <summary>Hands a shared store's graph chunks to the run; there is nothing else to write.</summary>
    private sealed class WrittenByTheRun(IReadOnlyList<EmbeddedChunk> chunks) : IDenseOnlyReindexWrite
    {
        public IReadOnlyList<EmbeddedChunk> DocumentChunks => chunks;

        public Task WriteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [LoggerMessage(
        EventName = "graph_reembed_failed",
        Level = LogLevel.Warning,
        Message = "Re-embedding GraphRAG's chunks of '{Id}' failed; it keeps its old vectors and the run continues")]
    private static partial void LogReembedFailed(ILogger logger, string id, Exception exception);
}
