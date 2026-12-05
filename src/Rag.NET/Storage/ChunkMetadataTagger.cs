using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Storage;

/// <summary>
/// Sets a metadata value on stored chunks in place, in the vector store and in the keyword index
/// together, so that a dense hit and a keyword hit of the same chunk carry the same tags (#1166).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> An <see cref="IBm25Index"/> keeps its own copy of each chunk's metadata,
/// and keyword and ensemble hits read that copy. Tagging only the store's copy, through its
/// <see cref="IChunkMetadataWritable"/>, leaves keyword hits untagged: with untagged chunks allowed
/// they reach every caller, with them denied they reach none. This service writes both copies, so a
/// host cannot forget the second. <c>AddRagNet</c> registers it over the registered
/// <see cref="IVectorStore"/> and <see cref="IBm25Index"/>, and the <c>ragnet tag</c> command uses
/// it.
/// </para>
/// <para>
/// <b>Never tags one copy and not the other for lack of support.</b> Before writing, it checks that
/// every copy implements <see cref="IChunkMetadataWritable"/> and supports the write, and throws
/// <see cref="NotSupportedException"/> naming the one that does not.
/// </para>
/// <para>
/// <b>Not one transaction.</b> The store is written first, then the index. If the second write
/// fails, the same call again completes it: without <c>overwrite</c> it changes only chunks still
/// missing the key, and with it an equal value is not changed again.
/// </para>
/// </remarks>
public sealed class ChunkMetadataTagger
{
    private readonly IVectorStore _store;
    private readonly IBm25Index? _keywordIndex;

    /// <summary>Creates a tagger over a vector store and, optionally, a keyword index.</summary>
    /// <param name="store">The vector store whose copy of the metadata is written.</param>
    /// <param name="keywordIndex">
    /// The keyword index whose copy is written too, or <see langword="null"/> to tag the store alone.
    /// </param>
    public ChunkMetadataTagger(IVectorStore store, IBm25Index? keywordIndex = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _keywordIndex = keywordIndex;
    }

    /// <summary>
    /// Counts, in each copy, the chunks <see cref="SetChunkMetadataAsync"/> would change with the same
    /// arguments, and changes nothing.
    /// </summary>
    /// <param name="key">The metadata key to set, such as <c>allowed_roles</c>.</param>
    /// <param name="value">The value to set.</param>
    /// <param name="filter">
    /// Restricts the count to chunks matching every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty counts every chunk.
    /// </param>
    /// <param name="overwrite">Whether a chunk that holds a different value counts.</param>
    /// <param name="cancellationToken">Cancels the count.</param>
    /// <returns>The count in the store and in the keyword index.</returns>
    /// <exception cref="NotSupportedException">The store or the keyword index cannot set metadata.</exception>
    public async Task<ChunkMetadataTagResult> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var (store, index) = Writables();

        var storeChunks = await store.CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken)
            .ConfigureAwait(false);
        long? indexChunks = index is null
            ? null
            : await index.CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken).ConfigureAwait(false);
        return new ChunkMetadataTagResult(storeChunks, indexChunks);
    }

    /// <summary>
    /// Sets <paramref name="key"/> to <paramref name="value"/> in the store's and the keyword index's
    /// copy of the chunks that match <paramref name="filter"/> and lack the key, or, with
    /// <paramref name="overwrite"/>, hold a different value.
    /// </summary>
    /// <param name="key">The metadata key to set, such as <c>allowed_roles</c>.</param>
    /// <param name="value">The value to set.</param>
    /// <param name="filter">
    /// Restricts the write to chunks matching every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty writes every chunk.
    /// </param>
    /// <param name="overwrite">Whether a different existing value is replaced.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The chunks changed in the store and in the keyword index.</returns>
    /// <exception cref="NotSupportedException">
    /// The store or the keyword index cannot set metadata; neither copy was written.
    /// </exception>
    public async Task<ChunkMetadataTagResult> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var (store, index) = Writables();

        var storeChunks = await store.SetChunkMetadataAsync(key, value, filter, overwrite, cancellationToken)
            .ConfigureAwait(false);
        long? indexChunks = index is null
            ? null
            : await index.SetChunkMetadataAsync(key, value, filter, overwrite, cancellationToken).ConfigureAwait(false);
        return new ChunkMetadataTagResult(storeChunks, indexChunks);
    }

    private (IChunkMetadataWritable Store, IChunkMetadataWritable? Index) Writables()
    {
        if (_store is not IChunkMetadataWritable { SupportsMetadataWrite: true } store)
        {
            var storeType = _store is IVectorStoreDecorator decorator ? decorator.InnerStoreType : _store.GetType();
            throw NotWritable("vector store", storeType);
        }

        if (_keywordIndex is null)
            return (store, null);

        if (_keywordIndex is not IChunkMetadataWritable { SupportsMetadataWrite: true } index)
            throw NotWritable("keyword index", _keywordIndex.GetType());

        return (store, index);
    }

    private static NotSupportedException NotWritable(string copy, Type type) =>
        new($"The {copy}, {type.Name}, cannot set chunk metadata in place: it does not implement " +
            $"{nameof(IChunkMetadataWritable)}. No copy was changed.");
}
