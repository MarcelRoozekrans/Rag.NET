using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>
/// Re-embeds a document's RAPTOR summaries when <c>ReindexStaleAsync</c> re-embeds the document.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> Under <see cref="RaptorTreeScope.PerDocument"/> the summaries are stored
/// under the document's own id, and the data manager never receives them. The re-index deletes the
/// document from the vector store and stores the data manager's chunks, so without this the
/// summaries were lost while the document was reported as re-indexed.
/// </para>
/// <para>
/// <b>Read by key.</b> Ingestion numbers the summaries without gaps from one past the highest leaf
/// index, and the data manager holds the leaves. Reading stops at the first index that holds no
/// summary. The re-embedding uses their stored text, so it calls no LLM.
/// </para>
/// <para>
/// <b>Summaries exist only in the vector store,</b> and the re-index deletes them before they are
/// written again. Those read are therefore kept until written: when a write fails or the run is
/// cancelled in between, the next run in this process writes them, provided the document's leaves are
/// unchanged and no later ingest stored another tree. After a restart they are gone, and re-ingesting the document builds them again.
/// </para>
/// <para>
/// The corpus tree of <see cref="RaptorTreeScope.Corpus"/> belongs to no document and is not
/// covered; <see cref="RaptorTreeRebuilder"/> rebuilds it.
/// </para>
/// </remarks>
internal sealed partial class RaptorSummaryReembedder : IReindexParticipant
{
    /// <summary>The metadata key every summary carries.</summary>
    private const string LevelKey = "raptor_level";

    /// <summary>How many keys one lookup asks for.</summary>
    private const int PageSize = 256;

    private readonly RaptorOptions _options;
    private readonly IVectorStore _store;
    private readonly IRagDataManager? _dataManager;
    private readonly ISparseEmbeddingGenerator? _sparseGenerator;
    private readonly ILogger _logger;

    /// <summary>Summaries read for a document and not yet written back, by document id.</summary>
    private readonly ConcurrentDictionary<string, Unwritten> _unwritten = new(StringComparer.Ordinal);

    /// <summary>Creates the re-embedder; <c>UseRaptor</c> registers one.</summary>
    /// <param name="options">The RAPTOR ingestion options.</param>
    /// <param name="store">The document vector store, which holds the summaries.</param>
    /// <param name="dataManager">Holds the leaves, whose indices the summaries follow.</param>
    /// <param name="sparseGenerator">Regenerates the summaries' sparse vectors, if registered.</param>
    /// <param name="logger">Logs a sparse failure, if any.</param>
    internal RaptorSummaryReembedder(
        RaptorOptions options,
        IVectorStore store,
        IRagDataManager? dataManager,
        ISparseEmbeddingGenerator? sparseGenerator,
        ILogger<RaptorSummaryReembedder>? logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        _options = options;
        _store = store;
        _dataManager = dataManager;
        _sparseGenerator = sparseGenerator;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc/>
    public async Task<IReindexWrite?> PrepareDocumentAsync(
        string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(embedding);

        if (_dataManager is null || _store is not IChunkLookup { SupportsLookupOfEveryChunk: true } lookup)
        {
            // Only per-document trees file summaries under a document's id, so nothing is at risk
            // without them.
            return _options is { Enabled: true, TreeScope: RaptorTreeScope.PerDocument }
                ? throw new InvalidOperationException(CannotReadMessage())
                : null;
        }

        var leaves = await _dataManager.GetChunksAsync(documentId, cancellationToken).ConfigureAwait(false);
        var first = leaves.Count == 0 ? 0 : System.Math.Max(0, leaves.Max(l => l.ChunkIndex) + 1);
        var summaries = await ReadAsync(lookup, documentId, first, cancellationToken).ConfigureAwait(false);
        if (_unwritten.TryGetValue(documentId, out var kept)
            && kept.Summaries.Count > summaries.Count
            && kept.Follows(leaves)
            && kept.Covers(summaries))
        {
            summaries = kept.Summaries;
        }

        if (summaries.Count == 0)
        {
            _ = _unwritten.TryRemove(documentId, out _);
            return null;
        }

        if (!_options.StoreLeafChunks && !_store.SupportsDeleteChunkIndexRange)
        {
            throw new InvalidOperationException(
                $"Document '{documentId}' is stored as RAPTOR summaries only, because RaptorOptions.StoreLeafChunks is "
                + $"false. {_store.GetType().Name} cannot delete a range of chunk indices, so the re-index could not "
                + "remove the leaf chunks it stores. Re-ingest the document instead.");
        }

        var vectors = await embedding.EmbedDocumentsAsync([.. summaries.Select(s => s.Text)], cancellationToken)
            .ConfigureAwait(false);
        var embedded = new List<EmbeddedChunk>(summaries.Count);
        for (var i = 0; i < summaries.Count; i++)
        {
            embedded.Add(new EmbeddedChunk { Chunk = summaries[i], Embedding = vectors[i] });
        }

        var sparse = await SummarySparseVectors.GenerateAsync(
            _sparseGenerator, _store, embedded, ex => LogSparseFailed(_logger, documentId, ex), cancellationToken)
            .ConfigureAwait(false);

        _unwritten[documentId] = new Unwritten([.. leaves.Select(l => l.Text)], summaries);
        return new Write(this, documentId, leaves, embedded, sparse);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReindexOutcome>>([]);

    private string CannotReadMessage() =>
        _dataManager is null
            ? $"RAPTOR's summaries cannot be re-embedded: no {nameof(IRagDataManager)} is registered to tell them from the "
                + "document's own chunks. The document is left as it is."
            : $"RAPTOR's summaries cannot be re-embedded: {_store.GetType().Name} cannot read back every chunk it holds by "
                + $"key. It does not implement {nameof(IChunkLookup)}, or its "
                + $"{nameof(IChunkLookup.SupportsLookupOfEveryChunk)} is false. The document is left as it is rather than "
                + "stored without its summaries. Re-ingest it instead.";

    /// <summary>Reads the summaries stored from <paramref name="first"/> up to the first index without one.</summary>
    private static async Task<IReadOnlyList<TextChunk>> ReadAsync(
        IChunkLookup lookup, string documentId, int first, CancellationToken ct)
    {
        var found = new List<TextChunk>();
        for (var start = first; ; start += PageSize)
        {
            var keys = new ChunkKey[PageSize];
            for (var i = 0; i < PageSize; i++)
            {
                keys[i] = new ChunkKey(documentId, start + i);
            }

            var page = new Dictionary<int, TextChunk>(PageSize);
            foreach (var chunk in await lookup.GetChunksAsync(keys, ct).ConfigureAwait(false))
            {
                page[chunk.ChunkIndex] = chunk;
            }

            for (var i = 0; i < PageSize; i++)
            {
                if (!page.TryGetValue(start + i, out var chunk) || !chunk.Metadata.ContainsKey(LevelKey))
                {
                    return found;
                }

                found.Add(chunk);
            }
        }
    }

    /// <summary>Summaries waiting to be written, with the leaf texts they were built from.</summary>
    private sealed record Unwritten(IReadOnlyList<string> LeafTexts, IReadOnlyList<TextChunk> Summaries)
    {
        /// <summary>Whether the document still has the leaves these summaries describe.</summary>
        public bool Follows(IReadOnlyList<TextChunk> leaves) =>
            LeafTexts.SequenceEqual(leaves.Select(l => l.Text), StringComparer.Ordinal);

        /// <summary>
        /// Whether what the store holds is a part of these summaries, as after a partial write. A
        /// summary that is not among them comes from a later ingest, whose tree replaces this one.
        /// </summary>
        public bool Covers(IReadOnlyList<TextChunk> stored)
        {
            var kept = Summaries.ToDictionary(s => s.ChunkIndex);
            return stored.All(s => kept.TryGetValue(s.ChunkIndex, out var same)
                && string.Equals(s.Text, same.Text, StringComparison.Ordinal)
                && string.Equals(ChildIds(s), ChildIds(same), StringComparison.Ordinal));
        }

        private static string? ChildIds(TextChunk summary) =>
            summary.Metadata.TryGetValue("raptor_child_ids", out var ids) ? ids.ToString() : null;
    }

    private sealed class Write(
        RaptorSummaryReembedder owner,
        string documentId,
        IReadOnlyList<TextChunk> leaves,
        IReadOnlyList<EmbeddedChunk> summaries,
        IReadOnlyList<SparseVector>? sparse) : IReindexWrite
    {
        public async Task WriteAsync(CancellationToken cancellationToken = default)
        {
            var store = owner._store;
            await store.StoreAsync(summaries, cancellationToken).ConfigureAwait(false);

            // The re-index stored the leaves the host chose not to keep. They go only now that the
            // summaries are stored, so a failed write leaves the document searchable.
            if (!owner._options.StoreLeafChunks && leaves.Count > 0)
            {
                await store.DeleteByDocumentIdAsync(
                    documentId, leaves.Min(l => l.ChunkIndex), leaves.Max(l => l.ChunkIndex), cancellationToken)
                    .ConfigureAwait(false);
            }

            await SummarySparseVectors.StoreAsync(
                store, summaries, sparse, ex => LogSparseFailed(owner._logger, documentId, ex), cancellationToken)
                .ConfigureAwait(false);
            _ = owner._unwritten.TryRemove(documentId, out _);
        }
    }

    [LoggerMessage(
        EventName = "raptor_reembed_sparse_failed",
        Level = LogLevel.Warning,
        Message = "Writing the sparse vectors of the RAPTOR summaries of '{DocumentId}' failed; they stay searchable dense-only")]
    private static partial void LogSparseFailed(ILogger logger, string documentId, Exception exception);
}
