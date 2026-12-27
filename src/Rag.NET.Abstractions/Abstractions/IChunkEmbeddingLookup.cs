using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Optional capability for an <see cref="IVectorStore"/> that can return stored chunks together
/// with the embeddings it holds for them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> MMR and the redundancy filter compare the retrieved chunks with each
/// other, which takes a vector per chunk. The store already holds those vectors, but a search
/// result does not carry them, so without this capability every candidate goes through the embedding
/// model again on every query. A search does not return the vectors itself because most searches
/// have no use for them, and on a remote store they are the largest part of the row.
/// </para>
/// <para>
/// <b>The chunk comes back with its embedding</b> so that a caller can tell whether the vector
/// belongs to the text in hand. Parent-document retrieval and a rewriting retrieval guard both
/// change a result's text and keep its key; the stored vector then describes other text, and the
/// pipeline embeds that result instead.
/// </para>
/// <para>
/// <b>The vectors are not checked against the current embedding model.</b> A store does not record
/// which model wrote a vector. A different width is noticed and the candidates are embedded instead;
/// another model of the same width is not. The search compares the query with those same vectors, so
/// re-index after changing the model.
/// </para>
/// <para>
/// <b>Probed on the registered instance, like <see cref="IChunkLookup"/>.</b> A decorator
/// implements the interface so that it can forward, and overrides
/// <see cref="SupportsChunkEmbeddingLookup"/> to report what its inner store can do. Check that
/// property, not only the type.
/// </para>
/// </remarks>
public interface IChunkEmbeddingLookup
{
    /// <summary>Whether this instance can actually serve embedding lookups.</summary>
    /// <remarks>
    /// <see langword="true"/> for a store implementing the capability itself, the default. A
    /// decorator overrides it to report what its inner store can do.
    /// </remarks>
    bool SupportsChunkEmbeddingLookup => true;

    /// <summary>
    /// Returns the stored chunks for the given keys with their embeddings. Keys with no stored
    /// dense embedding are absent from the result rather than an error, and the order of the result
    /// is not the order of the keys.
    /// </summary>
    /// <param name="keys">Chunk identities to fetch.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The chunks that exist, with the embeddings they were stored with, in unspecified order.</returns>
    Task<IReadOnlyList<EmbeddedChunk>> GetEmbeddedChunksAsync(
        IReadOnlyList<ChunkKey> keys,
        CancellationToken cancellationToken = default);
}
