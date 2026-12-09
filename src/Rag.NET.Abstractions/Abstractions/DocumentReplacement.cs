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
    /// Stores <paramref name="chunks"/>, replacing every document in
    /// <paramref name="replacedDocumentIds"/> wholesale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Write, then trim,</b> when the store reports
    /// <see cref="IVectorStore.SupportsDeleteFromChunkIndex"/> and each replaced document's new
    /// chunks hold exactly the indices <c>0..n-1</c>. The upsert on <c>(DocumentId, ChunkIndex)</c>
    /// replaces each of those, and the trim removes <c>n</c> and above, which only a longer previous
    /// version holds. A failed write deletes nothing; a failed trim leaves a stale tail, not a gap.
    /// It assumes the previous version held no negative indices, which the trim does not reach.
    /// That holds for the corpus RAPTOR tree, the only document replaced this way, which numbers
    /// from 0. Graph chunks are negative and would need another bound (#1213).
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

        if (store.SupportsDeleteFromChunkIndex && TryCountContiguous(chunks, replacedDocumentIds, out var counts))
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
