using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Abstractions;

/// <summary>
/// The minimal contract a vector database backend must implement to store and search embedded
/// chunks. Implementations that also support sparse/keyword search additionally implement
/// <see cref="IHybridSearchable"/>; the retrieval pipeline detects that capability rather than
/// requiring it here.
/// </summary>
public interface IVectorStore
{
    /// <summary>
    /// Prepares the backend for use — creating the index or collection with the schema this store
    /// needs, if it is not already there. <b>Idempotent and cheap once already initialised</b>, so
    /// callers may invoke it defensively rather than tracking initialisation state themselves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every other storage abstraction in the library already declares this member —
    /// <see cref="IBm25Index"/>, <see cref="ICostLedger"/>, <see cref="IEmbeddingVersionStore"/>,
    /// <see cref="IParentChunkStore"/> and <see cref="IRagDataManager"/> — with the same signature
    /// and the same idempotence contract. <see cref="IVectorStore"/> was the one that did not, so
    /// the method existed on the concrete stores where no interface could reach it (#353).
    /// </para>
    /// <para>
    /// <b>Calling it is optional.</b> Every store in this library initialises itself on first use,
    /// so a caller who never calls this still gets a working first ingest. It remains public for
    /// callers who want the cost paid at a moment of their choosing — provisioning at startup
    /// rather than inside the first request — and for re-creating a collection after
    /// <see cref="ICollectionManageable.DeleteCollectionAsync"/>.
    /// </para>
    /// <para>
    /// <b><see cref="StoreAsync"/> and <see cref="SearchAsync"/> initialise;
    /// <see cref="DeleteByDocumentIdAsync"/> does not.</b> Those two cannot do their job without the
    /// collection, whereas a delete against a collection that does not exist has nothing to delete —
    /// provisioning one to satisfy it would be waste, and on pgvector an inline index build under a
    /// write-blocking lock, set off by a delete.
    /// </para>
    /// <para>
    /// <b>The default implementation does nothing</b>, which is why adding this member is not a
    /// breaking change: an existing external <see cref="IVectorStore"/> that provisions its own
    /// backend keeps behaving exactly as it did. Implementations that create a collection should
    /// override it.
    /// </para>
    /// </remarks>
    Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Upserts chunks and their embeddings. Implementations that key records by
    /// <c>(DocumentId, ChunkIndex)</c> replace an existing record on re-store rather than
    /// duplicating it; whether re-storing a document also removes chunks it no longer has (a
    /// shrinking document) is implementation-specific.
    /// </summary>
    Task StoreAsync(
        IReadOnlyList<EmbeddedChunk> chunks,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the chunks nearest <paramref name="queryEmbedding"/>, most similar first, subject
    /// to <paramref name="options"/>'s <c>TopK</c>, <c>MinScore</c>, and <c>MetadataFilter</c>.
    /// A round trip to the store; does not itself call an embedding model.
    /// </summary>
    Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every chunk belonging to the given document. A no-op, not an error, when the
    /// document has no chunks in the store, and when the store has not been initialised yet.
    /// </summary>
    Task DeleteByDocumentIdAsync(
        string documentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <see cref="DeleteByDocumentIdAsync(string, int, CancellationToken)"/> is
    /// implemented by this instance.
    /// </summary>
    /// <remarks>
    /// <see langword="false"/> by default, so an <see cref="IVectorStore"/> written before the
    /// member existed keeps compiling and is never asked for it. A store that implements the
    /// overload returns <see langword="true"/>; a decorator forwards its inner store's answer.
    /// Callers that replace a document check this and, when it is <see langword="false"/>, fall
    /// back to deleting the whole document before writing it.
    /// </remarks>
    bool SupportsDeleteFromChunkIndex => false;

    /// <summary>
    /// Removes the given document's chunks whose <c>ChunkIndex</c> is
    /// <paramref name="fromChunkIndex"/> or higher, and keeps the ones below it. A no-op, not an
    /// error, when there are none, and when the store has not been initialised yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it exists.</b> Replacing a document with a delete followed by a write leaves the
    /// document absent if the write fails. Writing first upserts indices <c>0..n-1</c> on
    /// <c>(DocumentId, ChunkIndex)</c>; this call then removes the surplus a longer previous
    /// version left at <c>n</c> and above. A failure at any step leaves the document searchable:
    /// at worst with a stale tail, never with nothing (#1211).
    /// </para>
    /// <para>
    /// A store that can hold a chunk under a superseded key, such as a random one from an earlier
    /// version, may remove those records too, at any index: a write never replaces them, so once
    /// the document is stored again they are stale copies.
    /// </para>
    /// <para>
    /// The default throws <see cref="NotSupportedException"/>. Check
    /// <see cref="SupportsDeleteFromChunkIndex"/> first.
    /// </para>
    /// </remarks>
    /// <param name="documentId">The document whose tail is removed.</param>
    /// <param name="fromChunkIndex">
    /// The lowest chunk index removed. It may be negative: chunk indices can be, graph chunks' are,
    /// so only <see cref="int.MinValue"/> is sure to remove the whole document.
    /// </param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <exception cref="NotSupportedException">The store does not implement the overload.</exception>
    Task DeleteByDocumentIdAsync(
        string documentId,
        int fromChunkIndex,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"{GetType().Name} cannot delete from a chunk index; check {nameof(SupportsDeleteFromChunkIndex)} first.");

    /// <summary>
    /// Whether <see cref="DeleteByDocumentIdAsync(string, int, int, CancellationToken)"/> is
    /// implemented by this instance.
    /// </summary>
    /// <remarks>
    /// <see langword="false"/> by default, so an <see cref="IVectorStore"/> written before the
    /// member existed keeps compiling and is never asked for it. A store that implements the
    /// overload returns <see langword="true"/>; a decorator forwards its inner store's answer.
    /// </remarks>
    bool SupportsDeleteChunkIndexRange => false;

    /// <summary>
    /// Removes the given document's chunks whose <c>ChunkIndex</c> lies between
    /// <paramref name="fromChunkIndex"/> and <paramref name="toChunkIndex"/>, both included, and
    /// keeps the others. A no-op, not an error, when there are none, and when the store has not
    /// been initialised yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it exists.</b> <see cref="DeleteByDocumentIdAsync(string, int, CancellationToken)"/>
    /// trims above a new version, which serves chunks numbered from 0. Graph chunks are numbered
    /// down from -1, so a new version of them is written first and the surplus a longer previous
    /// version left below it is trimmed after; this takes either bound (#1213).
    /// </para>
    /// <para>
    /// A store that can hold a chunk under a superseded key, such as a random one from an earlier
    /// version, may remove those records too, at any index, as the tail delete does.
    /// </para>
    /// <para>
    /// The default throws <see cref="NotSupportedException"/>. Check
    /// <see cref="SupportsDeleteChunkIndexRange"/> first.
    /// </para>
    /// </remarks>
    /// <param name="documentId">The document whose chunks are removed.</param>
    /// <param name="fromChunkIndex">The lowest chunk index removed.</param>
    /// <param name="toChunkIndex">The highest chunk index removed.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="fromChunkIndex"/> is greater than <paramref name="toChunkIndex"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">The store does not implement the overload.</exception>
    Task DeleteByDocumentIdAsync(
        string documentId,
        int fromChunkIndex,
        int toChunkIndex,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"{GetType().Name} cannot delete a range of chunk indices; check {nameof(SupportsDeleteChunkIndexRange)} first.");
}
