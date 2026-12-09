using System.Runtime.InteropServices;
using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Writes a batch of chunks to an <see cref="IVectorStore"/> in which some documents are replaced
/// wholesale, so that none of their previous chunks survive (#1103), and, when the store allows
/// it, so that none of them is ever absent from search (#1211).
/// </summary>
internal static class DocumentReplacement
{
    /// <summary>
    /// The corpus RAPTOR tree's document id, <c>RaptorCorpusDocumentId.Value</c> in
    /// <c>Rag.NET.Raptor</c>, which takes its value from here.
    /// </summary>
    internal const string RaptorCorpusTreeId = "raptor://corpus-tree";

    /// <summary>
    /// Stores <paramref name="chunks"/>, replacing every document in
    /// <paramref name="replacedDocumentIds"/> wholesale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Write, then trim,</b> when every replaced document is the corpus RAPTOR tree, the store
    /// reports <see cref="IVectorStore.SupportsDeleteFromChunkIndex"/> and is not
    /// <see cref="ISparseSearchable"/>, and the new chunks hold exactly the indices <c>0..n-1</c>. The upsert on <c>(DocumentId, ChunkIndex)</c>
    /// replaces each of those, and the trim removes <c>n</c> and above, which only a longer previous
    /// version holds. A failed write deletes nothing; a failed trim leaves a stale tail, not a gap.
    /// </para>
    /// <para>
    /// <b>Why only the corpus tree.</b> The trim does not reach negative indices, so a previous
    /// version that held one would keep it. The library numbers the corpus tree from 0, every
    /// version of it; a document a custom behaviour adds to the purge ids carries no such promise,
    /// and graph chunks are negative (#1213).
    /// </para>
    /// <para>
    /// <b>Why not on a sparse-capable store.</b> A dense write does not replace a chunk's sparse
    /// vector on every store: PgVector leaves the column alone by design, and the in-memory store
    /// keeps sparse entries apart. Writing first would leave the previous tree's sparse vectors on
    /// the rewritten indices, where deleting first removed them.
    /// </para>
    /// <para>
    /// <b>Otherwise delete, then write.</b> A gap or a duplicate index would let a previous chunk
    /// survive below the bound, and a store without the overload has no other way to remove the
    /// surplus. The documents not being replaced are written before anything is deleted, so a store
    /// that does not initialise on delete is initialised by then.
    /// </para>
    /// </remarks>
    /// <param name="store">The store written to.</param>
    /// <param name="chunks">Every chunk to write, replaced documents' and others'.</param>
    /// <param name="replacedDocumentIds">The documents whose previous chunks must all go.</param>
    /// <param name="cancellationToken">Cancels the writes and deletes.</param>
    public static async Task StoreReplacingAsync(
        IVectorStore store,
        IReadOnlyList<EmbeddedChunk> chunks,
        ICollection<string> replacedDocumentIds,
        CancellationToken cancellationToken)
    {
        if (replacedDocumentIds.Count == 0)
        {
            await store.StoreAsync(chunks, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (store.SupportsDeleteFromChunkIndex
            && store is not ISparseSearchable
            && replacedDocumentIds.All(id => string.Equals(id, RaptorCorpusTreeId, StringComparison.Ordinal))
            && TryCountContiguous(chunks, replacedDocumentIds, out var counts))
        {
            await store.StoreAsync(chunks, cancellationToken).ConfigureAwait(false);
            foreach (var documentId in replacedDocumentIds)
            {
                await store.DeleteByDocumentIdAsync(
                    documentId, counts.GetValueOrDefault(documentId), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var own = new List<EmbeddedChunk>(chunks.Count);
        var replaced = new List<EmbeddedChunk>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            (replacedDocumentIds.Contains(chunk.Chunk.DocumentId.Value) ? replaced : own).Add(chunk);
        }

        if (own.Count > 0)
            await store.StoreAsync(own, cancellationToken).ConfigureAwait(false);

        foreach (var documentId in replacedDocumentIds)
            await store.DeleteByDocumentIdAsync(documentId, cancellationToken).ConfigureAwait(false);

        await store.StoreAsync(replaced, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts each replaced document's chunks, and reports whether every count <c>n</c> covers
    /// exactly the indices <c>0..n-1</c>.
    /// </summary>
    private static bool TryCountContiguous(
        IReadOnlyList<EmbeddedChunk> chunks,
        ICollection<string> replacedDocumentIds,
        out Dictionary<string, int> counts)
    {
        counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<ChunkKey>();
        var highest = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i].Chunk;
            var documentId = chunk.DocumentId.Value;
            if (!replacedDocumentIds.Contains(documentId))
                continue;

            if (chunk.ChunkIndex < 0 || !seen.Add(new ChunkKey(documentId, chunk.ChunkIndex)))
                return false;

            ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, documentId, out _);
            count++;
            ref var max = ref CollectionsMarshal.GetValueRefOrAddDefault(highest, documentId, out _);
            max = Math.Max(max, chunk.ChunkIndex);
        }

        // Distinct and non-negative, so n indices are 0..n-1 exactly when the largest is n-1.
        foreach (var (documentId, count) in counts)
        {
            if (highest[documentId] != count - 1)
                return false;
        }

        return true;
    }
}
