using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>
/// Re-embeds a document's RAPTOR summaries when <c>ReindexStaleAsync</c> re-embeds the document.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> Under <see cref="RaptorTreeScope.PerDocument"/> the summaries are stored
/// under the document's own id, and the data manager never receives them. The re-index replaces the
/// document in the vector store with the data manager's chunks, so without this the summaries were
/// lost while the document was reported as re-indexed.
/// </para>
/// <para>
/// <b>Read by key.</b> Ingestion numbers the summaries without gaps from one past the highest leaf
/// index, and the data manager holds the leaves. Reading stops at the first index that holds no
/// summary. The re-embedding uses their stored text, so it calls no LLM.
/// </para>
/// <para>
/// <b>Summaries exist only in the vector store,</b> so they are handed to the run as
/// <see cref="IReindexWrite.DocumentChunks"/>, whose remarks say when the run overwrites them in
/// place. When it cannot, it deletes the document first, and a failed write then loses them.
/// </para>
/// <para>
/// The corpus tree of <see cref="RaptorTreeScope.Corpus"/> belongs to no document and is not
/// covered; <see cref="RaptorTreeRebuilder"/> rebuilds it.
/// </para>
/// </remarks>
/// <param name="options">The RAPTOR ingestion options.</param>
/// <param name="store">The document vector store, which holds the summaries.</param>
/// <param name="dataManager">Holds the leaves, whose indices the summaries follow.</param>
internal sealed class RaptorSummaryReembedder(
    RaptorOptions options, IVectorStore store, IRagDataManager? dataManager) : IReindexParticipant
{
    /// <summary>The metadata key every summary carries.</summary>
    private const string LevelKey = "raptor_level";

    /// <summary>How many keys one lookup asks for.</summary>
    private const int PageSize = 256;

    /// <inheritdoc/>
    public IVectorStore? DocumentStore => store;

    /// <inheritdoc/>
    public async Task<IReindexWrite?> PrepareDocumentAsync(
        string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(embedding);

        if (dataManager is null || IWriteTargetLookup.Of(store) is not { } lookup)
        {
            // Only per-document trees file summaries under a document's id, so nothing is at risk
            // without them.
            return options is { Enabled: true, TreeScope: RaptorTreeScope.PerDocument }
                ? throw new InvalidOperationException(CannotReadMessage())
                : null;
        }

        var leaves = await dataManager.GetChunksAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (leaves.Count == 0)
        {
            // The run has just read the document's chunks from its own data manager.
            throw new InvalidOperationException(
                $"The {nameof(IRagDataManager)} registered with RAPTOR holds no chunks of document '{documentId}', so its "
                + "summaries cannot be told from its own chunks. Run the re-index with that same data manager.");
        }

        var first = System.Math.Max(0, leaves.Max(l => l.ChunkIndex) + 1);
        var summaries = await ReadAsync(lookup, documentId, first, cancellationToken).ConfigureAwait(false);
        if (summaries.Count == 0)
        {
            return null;
        }

        if (!options.StoreLeafChunks && !store.SupportsDeleteChunkIndexRange)
        {
            throw new InvalidOperationException(
                $"Document '{documentId}' is stored as RAPTOR summaries only, because RaptorOptions.StoreLeafChunks is "
                + $"false. {store.GetType().Name} cannot delete a range of chunk indices, so the re-index could not "
                + "remove the leaf chunks it stores. Re-ingest the document instead.");
        }

        var vectors = await embedding.EmbedDocumentsAsync([.. summaries.Select(s => s.Text)], cancellationToken)
            .ConfigureAwait(false);
        var embedded = new List<EmbeddedChunk>(summaries.Count);
        for (var i = 0; i < summaries.Count; i++)
        {
            embedded.Add(new EmbeddedChunk { Chunk = summaries[i], Embedding = vectors[i] });
        }

        return new Write(store, documentId, options.StoreLeafChunks ? [] : leaves, embedded);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReindexOutcome>>([]);

    private string CannotReadMessage() =>
        dataManager is null
            ? $"RAPTOR's summaries cannot be re-embedded: no {nameof(IRagDataManager)} is registered to tell them from the "
                + "document's own chunks. The document is left as it is."
            : $"RAPTOR's summaries cannot be re-embedded: {store.GetType().Name} cannot read back every chunk it writes by "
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

    /// <summary>Hands the summaries to the run, and removes the leaves the host chose not to store.</summary>
    private sealed class Write(
        IVectorStore store,
        string documentId,
        IReadOnlyList<TextChunk> unwantedLeaves,
        IReadOnlyList<EmbeddedChunk> summaries) : IReindexWrite
    {
        public IReadOnlyList<EmbeddedChunk> DocumentChunks => summaries;

        public Task WriteAsync(CancellationToken cancellationToken = default) =>
            unwantedLeaves.Count == 0
                ? Task.CompletedTask
                : store.DeleteByDocumentIdAsync(
                    documentId,
                    unwantedLeaves.Min(l => l.ChunkIndex),
                    unwantedLeaves.Max(l => l.ChunkIndex),
                    cancellationToken);
    }
}
