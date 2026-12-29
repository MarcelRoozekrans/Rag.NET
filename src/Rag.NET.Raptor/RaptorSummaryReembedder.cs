using System.Globalization;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Raptor.Store;

namespace Rag.NET.Raptor;

/// <summary>
/// Re-embeds a document's RAPTOR summaries when <c>ReindexStaleAsync</c> re-embeds the document, and
/// the corpus tree and the leaf store once per run.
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
/// place. When it cannot, it would delete the document first, and a failed write would lose them
/// while the retry finds none and reports the document as re-indexed. A document with summaries is
/// therefore refused there, before anything is embedded or written, and has to be re-ingested (#1386).
/// </para>
/// <para>
/// <b>The corpus tree of <see cref="RaptorTreeScope.Corpus"/> and the leaves</b> belong to no document
/// the run knows. <see cref="ReindexCorpusAsync"/> re-embeds each when it names another model.
/// </para>
/// </remarks>
/// <param name="options">The RAPTOR ingestion options.</param>
/// <param name="store">The document vector store, which holds the summaries.</param>
/// <param name="dataManager">Holds the leaves, whose indices the summaries follow.</param>
/// <param name="leafStore">Holds the leaves the corpus tree is clustered from, if any.</param>
/// <param name="sparseGenerator">Regenerates the corpus tree's sparse vectors, if any.</param>
/// <param name="logger">Logs each corpus-level failure, if any.</param>
internal sealed partial class RaptorSummaryReembedder(
    RaptorOptions options,
    IVectorStore store,
    IRagDataManager? dataManager,
    IRaptorLeafStore? leafStore = null,
    ISparseEmbeddingGenerator? sparseGenerator = null,
    ILogger<RaptorSummaryReembedder>? logger = null) : IReindexParticipant
{
    /// <summary>The metadata key every summary carries.</summary>
    private const string LevelKey = "raptor_level";

    /// <summary>The metadata key listing the chunk indices a summary was written from.</summary>
    private const string ChildIdsKey = "raptor_child_ids";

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
        var stored = await ReadAsync(lookup, documentId, first, cancellationToken).ConfigureAwait(false);
        var summaries = CurrentTree(stored, leaves);
        if (summaries.Count == 0)
        {
            return null;
        }

        // The run replaces everything under the document's id with these chunks, and any that another
        // participant adds.
        var indices = new SortedSet<int>(leaves.Concat(summaries).Select(c => c.ChunkIndex));
        if (!DocumentReplacement.WritesFirst(store, ReplacedDocument.Whole(documentId), indices))
        {
            throw new InvalidOperationException(DeletesFirstMessage());
        }

        var vectors = await embedding.EmbedDocumentsAsync([.. summaries.Select(s => s.Text)], cancellationToken)
            .ConfigureAwait(false);
        var embedded = new List<EmbeddedChunk>(summaries.Count);
        for (var i = 0; i < summaries.Count; i++)
        {
            embedded.Add(new EmbeddedChunk { Chunk = summaries[i], Embedding = vectors[i] });
        }

        return new Write(embedded, summariesOnly: !options.StoreLeafChunks);
    }

    private string CannotReadMessage() =>
        dataManager is null
            ? $"RAPTOR's summaries cannot be re-embedded: no {nameof(IRagDataManager)} is registered to tell them from the "
                + "document's own chunks. The document is left as it is."
            : $"RAPTOR's summaries cannot be re-embedded: {store.GetType().Name} cannot read back every chunk it writes by "
                + $"key. It does not implement {nameof(IChunkLookup)}, or its "
                + $"{nameof(IChunkLookup.SupportsLookupOfEveryChunk)} is false. The document is left as it is rather than "
                + "stored without its summaries. Re-ingest it instead.";

    private string DeletesFirstMessage() =>
        $"RAPTOR's summaries cannot be re-embedded in place: {store.GetType().Name} cannot delete a range of chunk indices, "
        + "or holds sparse vectors it can neither clear nor replace, so the document would have to be deleted first, and a "
        + "failed write would lose the summaries. The document is left as it is. Re-ingest it instead.";

    /// <summary>
    /// The summaries of the tree over <paramref name="leaves"/>, without the tail of an older one.
    /// </summary>
    /// <remarks>
    /// Before #1368 an ingest without <c>Overwrite</c> whose tree had fewer summaries left the older
    /// tree's last ones behind it, without a gap, and a store filled then still holds them. Every level summarises each chunk of the level below exactly
    /// once, so the tree ends at the last level that covers the one below it. When the first level
    /// does not cover the leaves, the child ids cannot be relied on and every summary is kept:
    /// leaving one out deletes it. An older summary whose children all still exist by index looks
    /// current and is kept too; only another ingest removes it.
    /// </remarks>
    private static IReadOnlyList<TextChunk> CurrentTree(IReadOnlyList<TextChunk> stored, IReadOnlyList<TextChunk> leaves)
    {
        var below = new HashSet<int>(leaves.Select(l => l.ChunkIndex));
        var end = 0;
        while (TryReadLevel(stored, end, below) is { } level)
        {
            end += level.Count;
            below = level;
        }

        return end == 0 ? stored : [.. stored.Take(end)];
    }

    /// <summary>
    /// The indices of the summaries from <paramref name="start"/> that together cover
    /// <paramref name="below"/>, or <see langword="null"/> when they do not.
    /// </summary>
    private static HashSet<int>? TryReadLevel(IReadOnlyList<TextChunk> stored, int start, HashSet<int> below)
    {
        var uncovered = new HashSet<int>(below);
        var level = new HashSet<int>();
        for (var i = start; i < stored.Count && uncovered.Count > 0; i++)
        {
            if (!stored[i].Metadata.TryGetValue(ChildIdsKey, out var ids))
            {
                return null;
            }

            foreach (var id in ids.ToString().Split(','))
            {
                if (!int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var child) || !uncovered.Remove(child))
                {
                    return null;
                }
            }

            _ = level.Add(stored[i].ChunkIndex);
        }

        return uncovered.Count == 0 && level.Count > 0 ? level : null;
    }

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

    /// <summary>Hands the summaries to the run, which stores them; there is nothing else to write.</summary>
    private sealed class Write(IReadOnlyList<EmbeddedChunk> summaries, bool summariesOnly) : IReindexWrite
    {
        public IReadOnlyList<EmbeddedChunk> DocumentChunks => summaries;

        public bool ReplacesDocumentsOwnChunks => summariesOnly;

        public Task WriteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
