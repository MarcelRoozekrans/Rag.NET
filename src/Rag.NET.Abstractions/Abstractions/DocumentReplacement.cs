using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Writes a batch of chunks to an <see cref="IVectorStore"/> in which some documents are replaced,
/// so that none of their previous chunks survive (#1103), and, when the store allows it, so that
/// none of them is ever absent from search (#1211).
/// </summary>
internal static class DocumentReplacement
{
    /// <summary>
    /// The corpus RAPTOR tree's document id, <c>RaptorCorpusDocumentId.Value</c> in
    /// <c>Rag.NET.Raptor</c>, which takes its value from here.
    /// </summary>
    internal const string RaptorCorpusTreeId = "raptor://corpus-tree";

    /// <summary>
    /// The key in <c>IngestionContext.Extensions</c> of a write that has to follow storage's own, a
    /// <c>Func&lt;CancellationToken, Task&gt;</c>, because storage may delete the whole document
    /// first. <c>StorageBehavior</c> runs it before it updates any other store or stamps the
    /// document, so a failure does not leave the document looking current (#1368).
    /// </summary>
    internal const string AfterVectorsStoredKey = "ragnet.after_vectors_stored";

    /// <summary>
    /// Stores <paramref name="chunks"/>, replacing every document in
    /// <paramref name="replacedDocumentIds"/> wholesale.
    /// </summary>
    /// <inheritdoc cref="StoreReplacingAsync(IVectorStore, IReadOnlyList{EmbeddedChunk}, IReadOnlyList{ReplacedDocument}, CancellationToken)"/>
    /// <param name="store">The store written to.</param>
    /// <param name="chunks">Every chunk to write, replaced documents' and others'.</param>
    /// <param name="replacedDocumentIds">The documents whose previous chunks must all go.</param>
    /// <param name="cancellationToken">Cancels the writes and deletes.</param>
    public static Task StoreReplacingAsync(
        IVectorStore store,
        IReadOnlyList<EmbeddedChunk> chunks,
        ICollection<string> replacedDocumentIds,
        CancellationToken cancellationToken) =>
        StoreReplacingAsync(store, chunks, [.. replacedDocumentIds.Select(ReplacedDocument.Whole)], cancellationToken);

    /// <summary>
    /// Stores <paramref name="chunks"/>, and removes from each document in
    /// <paramref name="replaced"/> the chunks in its range that the new version does not have.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Write, then trim,</b> when the store reports
    /// <see cref="IVectorStore.SupportsDeleteChunkIndexRange"/> and holds no sparse vectors or can
    /// clear them. The upsert on <c>(DocumentId, ChunkIndex)</c> replaces each index the new
    /// version has, and the trims remove the others in the range: those below the new chunks, above
    /// them, and in any gap between them, one delete each (#1213, #1368). A failed write deletes
    /// nothing; a failed trim leaves stale chunks, not a gap.
    /// </para>
    /// <para>
    /// <b>Write, then trim the tail,</b> on a store that reports only
    /// <see cref="IVectorStore.SupportsDeleteFromChunkIndex"/>, when the document's new chunks hold
    /// exactly <c>0..n-1</c> and nothing below 0 is to go: the range starts at 0, or the document is
    /// the corpus RAPTOR tree, which the library numbers from 0 in every version. A document a
    /// custom behaviour adds to the purge ids carries no such promise (#1211).
    /// </para>
    /// <para>
    /// <b>On a sparse-capable store, only when it can clear sparse vectors.</b> A dense write does
    /// not replace a chunk's sparse vector on every store: PgVector leaves the column alone by
    /// design, and the in-memory store keeps sparse entries apart. Writing first would leave the
    /// previous version's sparse vectors on the rewritten indices, so after the write their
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
    /// <b>Otherwise delete, then write,</b> after every chunk of the other documents is written, so
    /// a failure costs only the document being replaced. The delete keeps to the range where the
    /// store can; one with neither overload loses the whole document, chunks outside the range
    /// included.
    /// </para>
    /// </remarks>
    /// <param name="store">The store written to.</param>
    /// <param name="chunks">Every chunk to write, replaced documents' and others'.</param>
    /// <param name="replaced">The documents to replace, each id once, with the range that is replaced.</param>
    /// <param name="cancellationToken">Cancels the writes and deletes.</param>
    public static async Task StoreReplacingAsync(
        IVectorStore store,
        IReadOnlyList<EmbeddedChunk> chunks,
        IReadOnlyList<ReplacedDocument> replaced,
        CancellationToken cancellationToken)
    {
        var clearsSparse = LeavesSparseVectors(store);
        var indices = IndicesByDocument(chunks, replaced);

        var writtenFirst = new List<ReplacedDocument>(replaced.Count);
        var deletedFirst = new Dictionary<string, List<EmbeddedChunk>>(StringComparer.Ordinal);
        foreach (var document in replaced)
        {
            if (WritesFirst(store, document, indices[document.DocumentId]))
                writtenFirst.Add(document);
            else
                deletedFirst.Add(document.DocumentId, []);
        }

        var first = deletedFirst.Count == 0 ? chunks : SplitOff(chunks, deletedFirst);
        if (first.Count > 0 || deletedFirst.Count == 0)
            await store.StoreAsync(first, cancellationToken).ConfigureAwait(false);

        if (clearsSparse)
        {
            foreach (var document in writtenFirst)
                await ClearSparseAsync(store, document.DocumentId, indices[document.DocumentId], cancellationToken).ConfigureAwait(false);
        }

        foreach (var document in writtenFirst)
            await TrimAsync(store, document, indices[document.DocumentId], cancellationToken).ConfigureAwait(false);

        foreach (var document in replaced)
        {
            if (!deletedFirst.TryGetValue(document.DocumentId, out var own))
                continue;

            await DeleteAsync(store, document, cancellationToken).ConfigureAwait(false);
            if (own.Count > 0)
                await store.StoreAsync(own, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether <see cref="StoreReplacingAsync(IVectorStore, IReadOnlyList{EmbeddedChunk}, IReadOnlyList{ReplacedDocument}, CancellationToken)"/>
    /// writes the document before it removes anything of it. When it does not, a failed write loses
    /// what was stored, so a caller whose chunks exist nowhere else asks this first (#1386).
    /// </summary>
    /// <param name="store">The store written to.</param>
    /// <param name="document">The document to replace, with the range that is replaced.</param>
    /// <param name="indices">The chunk indices of the document's new version.</param>
    internal static bool WritesFirst(IVectorStore store, ReplacedDocument document, SortedSet<int> indices) =>
        (!LeavesSparseVectors(store) || SupportsDeleteSparseVectors(store)) && CanTrimAfterWrite(store, document, indices);

    /// <summary>
    /// Whether a dense write leaves the previous sparse vectors on the rewritten indices, so that
    /// they have to be cleared after writing first.
    /// </summary>
    private static bool LeavesSparseVectors(IVectorStore store) =>
        HoldsSparseVectors(store) && !DenseWriteReplacesSparseVectors(store);

    /// <summary>
    /// Removes the document's chunks in its range, or the whole document on a store that cannot
    /// delete that range.
    /// </summary>
    internal static Task DeleteAsync(IVectorStore store, ReplacedDocument document, CancellationToken cancellationToken)
    {
        if (!document.IsWhole && store.SupportsDeleteChunkIndexRange)
        {
            return store.DeleteByDocumentIdAsync(
                document.DocumentId, document.FromChunkIndex, document.ToChunkIndex, cancellationToken);
        }

        return !document.IsWhole && document.ToChunkIndex == int.MaxValue && store.SupportsDeleteFromChunkIndex
            ? store.DeleteByDocumentIdAsync(document.DocumentId, document.FromChunkIndex, cancellationToken)
            : store.DeleteByDocumentIdAsync(document.DocumentId, cancellationToken);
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

    /// <summary>Whether the document's surplus can be removed after its new chunks are written.</summary>
    private static bool CanTrimAfterWrite(IVectorStore store, ReplacedDocument document, SortedSet<int> indices)
    {
        if (store.SupportsDeleteChunkIndexRange)
            return true;

        var startsAtZero = document.FromChunkIndex == 0
            || (document.IsWhole && string.Equals(document.DocumentId, RaptorCorpusTreeId, StringComparison.Ordinal));
        if (!store.SupportsDeleteFromChunkIndex || !startsAtZero || document.ToChunkIndex != int.MaxValue)
            return false;

        // Distinct, so they fill 0..n-1 exactly when the lowest is 0 and the highest n-1.
        var inRange = InRange(document, indices);
        return inRange.Count == 0 || (inRange.Min == 0 && inRange.Max == inRange.Count - 1);
    }

    /// <summary>Clears the sparse vectors on the rewritten indices, which the dense write left in place.</summary>
    private static async Task ClearSparseAsync(
        IVectorStore store, string documentId, SortedSet<int> indices, CancellationToken cancellationToken)
    {
        int? from = null;
        var to = 0;
        foreach (var index in indices)
        {
            if (from is { } start && index != to + 1)
            {
                await DeleteSparseVectorsAsync(store, documentId, start, to, cancellationToken).ConfigureAwait(false);
                from = index;
            }

            from ??= index;
            to = index;
        }

        if (from is { } last)
            await DeleteSparseVectorsAsync(store, documentId, last, to, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes every index in the document's range that its new version does not have.</summary>
    private static async Task TrimAsync(
        IVectorStore store, ReplacedDocument document, SortedSet<int> indices, CancellationToken cancellationToken)
    {
        var kept = InRange(document, indices);
        if (!store.SupportsDeleteChunkIndexRange)
        {
            await store.DeleteByDocumentIdAsync(document.DocumentId, kept.Count, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (kept.Count == 0)
        {
            await DeleteAsync(store, document, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A long, because the index after int.MaxValue is where the last trim would start.
        long next = document.FromChunkIndex;
        foreach (var index in kept)
        {
            if (index > next)
            {
                await store.DeleteByDocumentIdAsync(document.DocumentId, (int)next, index - 1, cancellationToken)
                    .ConfigureAwait(false);
            }

            next = (long)index + 1;
        }

        if (next <= document.ToChunkIndex)
        {
            await store.DeleteByDocumentIdAsync(document.DocumentId, (int)next, document.ToChunkIndex, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static SortedSet<int> InRange(ReplacedDocument document, SortedSet<int> indices) =>
        document.IsWhole ? indices : indices.GetViewBetween(document.FromChunkIndex, document.ToChunkIndex);

    /// <summary>The distinct new indices of each replaced document, in order.</summary>
    private static Dictionary<string, SortedSet<int>> IndicesByDocument(
        IReadOnlyList<EmbeddedChunk> chunks, IReadOnlyList<ReplacedDocument> replaced)
    {
        var indices = new Dictionary<string, SortedSet<int>>(replaced.Count, StringComparer.Ordinal);
        foreach (var document in replaced)
            indices.Add(document.DocumentId, []);

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i].Chunk;
            if (indices.TryGetValue(chunk.DocumentId.Value, out var own))
                own.Add(chunk.ChunkIndex);
        }

        return indices;
    }

    /// <summary>
    /// Adds each chunk of a document in <paramref name="deletedFirst"/> to its list, and returns the
    /// other chunks.
    /// </summary>
    private static List<EmbeddedChunk> SplitOff(
        IReadOnlyList<EmbeddedChunk> chunks, Dictionary<string, List<EmbeddedChunk>> deletedFirst)
    {
        var others = new List<EmbeddedChunk>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            (deletedFirst.TryGetValue(chunk.Chunk.DocumentId.Value, out var own) ? own : others).Add(chunk);
        }

        return others;
    }
}
