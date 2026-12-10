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
    /// <b>Write, then trim both sides,</b> when the store reports
    /// <see cref="IVectorStore.SupportsDeleteChunkIndexRange"/>, holds no sparse vectors or can
    /// clear them, and each replaced document's new chunks hold a contiguous run of indices
    /// <c>lo..hi</c>: <c>0..n-1</c> for document chunks and the corpus RAPTOR tree, <c>-n..-1</c>
    /// for graph chunks (#1213). The upsert on <c>(DocumentId, ChunkIndex)</c>
    /// replaces each of those, and the trims remove every index below <c>lo</c> and above
    /// <c>hi</c>, which only a previous version holds. A replaced document with no new chunks is
    /// deleted after the write. A failed write deletes nothing; a failed trim leaves stale
    /// chunks, not a gap.
    /// </para>
    /// <para>
    /// <b>Write, then trim the tail,</b> on a store that reports only
    /// <see cref="IVectorStore.SupportsDeleteFromChunkIndex"/>, when every replaced document is the
    /// corpus RAPTOR tree and its new chunks hold exactly <c>0..n-1</c>. The tail trim does not
    /// reach negative indices, so a previous version that held one would keep it. The library
    /// numbers the corpus tree from 0, every version of it; a document a custom behaviour adds to
    /// the purge ids carries no such promise (#1211).
    /// </para>
    /// <para>
    /// <b>On a sparse-capable store, only when it can clear sparse vectors.</b> A dense write does
    /// not replace a chunk's sparse vector on every store: PgVector leaves the column alone by
    /// design, and the in-memory store keeps sparse entries apart. Writing first would leave the
    /// previous version's sparse vectors on the rewritten indices, so after the write each run's
    /// sparse vectors are cleared with
    /// <see cref="ISparseSearchable.DeleteSparseVectorsAsync(string, int, int, CancellationToken)"/>,
    /// and the caller writes the new ones after. A store that holds sparse vectors, being
    /// <see cref="ISparseSearchable"/> or a federation or decorator over one, and cannot clear
    /// them deletes first (#1215). A failed clear leaves stale sparse vectors, not a gap. A store
    /// whose dense write replaces the whole chunk, as Pinecone and Qdrant do, reports
    /// <see cref="ISparseSearchable.DenseWriteReplacesSparseVectors"/>: the write has already
    /// dropped the previous sparse vectors, so it writes first with no clear (#1230).
    /// </para>
    /// <para>
    /// <b>Otherwise delete, then write.</b> A gap or a duplicate index would let a previous chunk
    /// survive inside the run, and a store without either overload has no other way to remove the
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

        // A dense write leaves the previous sparse vectors on the rewritten indices unless it
        // replaces the whole chunk; only then is there something to clear after writing first.
        var clearsSparse = HoldsSparseVectors(store) && !DenseWriteReplacesSparseVectors(store);
        if ((!clearsSparse || SupportsDeleteSparseVectors(store)) && TryFindRuns(chunks, replacedDocumentIds, out var runs))
        {
            if (store.SupportsDeleteChunkIndexRange)
            {
                await store.StoreAsync(chunks, cancellationToken).ConfigureAwait(false);
                if (clearsSparse)
                    await ClearSparseRunsAsync(store, runs, cancellationToken).ConfigureAwait(false);

                foreach (var documentId in replacedDocumentIds)
                    await TrimAroundAsync(store, documentId, runs, cancellationToken).ConfigureAwait(false);

                return;
            }

            if (store.SupportsDeleteFromChunkIndex
                && replacedDocumentIds.All(id => string.Equals(id, RaptorCorpusTreeId, StringComparison.Ordinal))
                && runs.Values.All(run => run.Lowest == 0))
            {
                await store.StoreAsync(chunks, cancellationToken).ConfigureAwait(false);
                if (clearsSparse)
                    await ClearSparseRunsAsync(store, runs, cancellationToken).ConfigureAwait(false);

                foreach (var documentId in replacedDocumentIds)
                {
                    var from = runs.TryGetValue(documentId, out var run) ? run.Highest + 1 : 0;
                    await store.DeleteByDocumentIdAsync(documentId, from, cancellationToken).ConfigureAwait(false);
                }

                return;
            }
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
    /// Whether <paramref name="store"/>, or the store its writes reach, can hold sparse vectors.
    /// </summary>
    internal static bool HoldsSparseVectors(IVectorStore store) =>
        store is ISparseSearchable or ISparseVectorHolder { HoldsSparseVectors: true };

    /// <summary>
    /// Whether a dense write to <paramref name="store"/>, or to the store its writes reach,
    /// replaces the whole chunk, sparse vector included.
    /// </summary>
    internal static bool DenseWriteReplacesSparseVectors(IVectorStore store) =>
        store is ISparseSearchable sparse
            ? sparse.DenseWriteReplacesSparseVectors
            : store is ISparseVectorHolder { DenseWriteReplacesSparseVectors: true };

    /// <summary>
    /// Whether <paramref name="store"/>, or the store its writes reach, can clear a range of
    /// sparse vectors.
    /// </summary>
    internal static bool SupportsDeleteSparseVectors(IVectorStore store) =>
        store is ISparseSearchable sparse
            ? sparse.SupportsDeleteSparseVectors
            : store is ISparseVectorHolder { SupportsDeleteSparseVectors: true };

    /// <summary>
    /// Clears a range of sparse vectors in <paramref name="store"/>, or in the store its writes
    /// reach. Called only where <see cref="SupportsDeleteSparseVectors"/> is true, so the store is
    /// one of the two.
    /// </summary>
    internal static Task DeleteSparseVectorsAsync(
        IVectorStore store, string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken) =>
        store is ISparseSearchable sparse
            ? sparse.DeleteSparseVectorsAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken)
            : ((ISparseVectorHolder)store).DeleteSparseVectorsAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);

    /// <summary>
    /// Clears the sparse vectors on each replaced document's rewritten indices, which the dense
    /// write left in place.
    /// </summary>
    private static async Task ClearSparseRunsAsync(
        IVectorStore store, Dictionary<string, Run> runs, CancellationToken cancellationToken)
    {
        foreach (var (documentId, run) in runs)
        {
            await DeleteSparseVectorsAsync(store, documentId, run.Lowest, run.Highest, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes the document's chunks outside its new run, or all of them when it has no new chunks.
    /// </summary>
    private static async Task TrimAroundAsync(
        IVectorStore store, string documentId, Dictionary<string, Run> runs, CancellationToken cancellationToken)
    {
        if (!runs.TryGetValue(documentId, out var run))
        {
            await store.DeleteByDocumentIdAsync(documentId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (run.Lowest > int.MinValue)
        {
            await store.DeleteByDocumentIdAsync(documentId, int.MinValue, run.Lowest - 1, cancellationToken)
                .ConfigureAwait(false);
        }

        if (run.Highest < int.MaxValue)
        {
            await store.DeleteByDocumentIdAsync(documentId, run.Highest + 1, int.MaxValue, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Finds each replaced document's lowest and highest new index, and reports whether every one
    /// of them holds each index between the two exactly once.
    /// </summary>
    private static bool TryFindRuns(
        IReadOnlyList<EmbeddedChunk> chunks,
        ICollection<string> replacedDocumentIds,
        out Dictionary<string, Run> runs)
    {
        runs = new Dictionary<string, Run>(StringComparer.Ordinal);
        var seen = new HashSet<ChunkKey>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i].Chunk;
            var documentId = chunk.DocumentId.Value;
            if (!replacedDocumentIds.Contains(documentId))
                continue;

            if (!seen.Add(new ChunkKey(documentId, chunk.ChunkIndex)))
                return false;

            ref var run = ref CollectionsMarshal.GetValueRefOrAddDefault(runs, documentId, out var exists);
            run = exists
                ? new Run(Math.Min(run.Lowest, chunk.ChunkIndex), Math.Max(run.Highest, chunk.ChunkIndex), run.Count + 1)
                : new Run(chunk.ChunkIndex, chunk.ChunkIndex, 1);
        }

        // Distinct, so n indices fill lo..hi exactly when hi - lo + 1 is n.
        foreach (var run in runs.Values)
        {
            if ((long)run.Highest - run.Lowest + 1 != run.Count)
                return false;
        }

        return true;
    }

    /// <summary>A replaced document's new indices: the lowest, the highest and how many.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Run(int Lowest, int Highest, int Count);
}
