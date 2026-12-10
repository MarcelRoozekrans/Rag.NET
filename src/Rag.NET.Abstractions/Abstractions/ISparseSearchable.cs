using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Abstractions;

/// <summary>
/// Optional capability interface for <see cref="IVectorStore"/> implementations that can store
/// and search learned sparse vectors (e.g. SPLADE) alongside dense embeddings — the same
/// pattern as <see cref="IHybridSearchable"/>. Callers discover the capability with an
/// <c>is ISparseSearchable</c> check on the registered store and degrade to dense-only
/// behavior when it is absent.
/// </summary>
public interface ISparseSearchable
{
    /// <summary>
    /// Stores sparse vectors for the given chunks. Implementations key by
    /// <c>(DocumentId, ChunkIndex)</c>: re-storing the same chunk replaces its sparse vector
    /// rather than duplicating it. Chunks with an empty sparse vector are skipped.
    /// </summary>
    Task StoreSparseAsync(
        IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches by sparse-vector similarity (dot product of matching term weights), honoring
    /// <see cref="SearchOptions.TopK"/>, <see cref="SearchOptions.MinScore"/>, and
    /// <see cref="SearchOptions.MetadataFilter"/>.
    /// </summary>
    Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
        SparseVector query,
        SearchOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a dense <see cref="IVectorStore.StoreAsync"/> replaces the whole stored chunk,
    /// so a chunk written again has no sparse vector until <see cref="StoreSparseAsync"/> writes
    /// one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A document replaced by writing its new chunks first must not keep its previous version's
    /// sparse vectors on the rewritten indices. On a store where this is <see langword="true"/>
    /// the dense write has already dropped them, so the replacement writes first without
    /// <see cref="DeleteSparseVectorsAsync(string, int, int, CancellationToken)"/> (#1230).
    /// </para>
    /// <para>
    /// <see langword="false"/> by default: claim it only when every dense write replaces the
    /// record, sparse vector included. A decorator forwards its inner store's answer.
    /// </para>
    /// </remarks>
    bool DenseWriteReplacesSparseVectors => false;

    /// <summary>
    /// Whether the store implements
    /// <see cref="DeleteSparseVectorsAsync(string, int, int, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// <see langword="false"/> by default, so a store written before the member existed keeps
    /// compiling and is never asked for it. A store that implements the method returns
    /// <see langword="true"/>; a decorator forwards its inner store's answer.
    /// </remarks>
    bool SupportsDeleteSparseVectors => false;

    /// <summary>
    /// Removes the sparse vectors of the given document's chunks whose <c>ChunkIndex</c> lies
    /// between <paramref name="fromChunkIndex"/> and <paramref name="toChunkIndex"/>, both
    /// included, and keeps their dense vectors. A no-op, not an error, when there are none, and
    /// when the store has not been initialised yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it exists.</b> A dense <see cref="IVectorStore.StoreAsync"/> does not replace a
    /// chunk's sparse vector on every store. A document replaced by writing its new chunks first
    /// would keep its previous version's sparse vectors on the rewritten indices; this removes
    /// them after the dense write, so the replacement never deletes the document first (#1215).
    /// </para>
    /// <para>
    /// A chunk the store holds only through <see cref="StoreSparseAsync"/> has nothing left once
    /// its sparse vector goes, and is removed.
    /// </para>
    /// <para>
    /// The default throws <see cref="NotSupportedException"/>. Check
    /// <see cref="SupportsDeleteSparseVectors"/> first.
    /// </para>
    /// </remarks>
    /// <param name="documentId">The document whose sparse vectors are removed.</param>
    /// <param name="fromChunkIndex">The lowest chunk index cleared.</param>
    /// <param name="toChunkIndex">The highest chunk index cleared.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="fromChunkIndex"/> is greater than <paramref name="toChunkIndex"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">The store does not implement the method.</exception>
    Task DeleteSparseVectorsAsync(
        string documentId,
        int fromChunkIndex,
        int toChunkIndex,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"{GetType().Name} cannot delete sparse vectors; check {nameof(SupportsDeleteSparseVectors)} first.");
}
