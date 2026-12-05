using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Storage;

/// <summary>
/// Sets a metadata value on stored chunks in place, in the vector store, and brings the keyword
/// index's copy in line with it, so that a dense hit and a keyword hit of the same chunk carry the
/// same tags (#1166).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> An <see cref="IBm25Index"/> keeps its own copy of each chunk's metadata,
/// and keyword and ensemble hits read that copy. Tagging only the store's copy, through its
/// <see cref="IChunkMetadataWritable"/>, leaves keyword hits untagged: with untagged chunks allowed
/// they reach every caller, with them denied they reach none. This service writes both, so a host
/// cannot forget the second. <c>AddRagNet</c> registers it over the registered
/// <see cref="IVectorStore"/> and <see cref="IBm25Index"/>, and the <c>ragnet tag</c> command uses
/// it.
/// </para>
/// <para>
/// <b>The store is the source of truth.</b> The store is written with the arguments' semantics.
/// Then, for every chunk the index holds, the index's value for the key is set to the store's, and
/// removed where the store has none. Copies that disagreed before the call agree after it: a value
/// only the index held is replaced or removed, and a value the store kept without <c>overwrite</c>
/// is copied to the index. The filter selects what the store writes, not what the index follows,
/// so a filter on the key being overwritten still reaches the index. An index chunk the store does
/// not hold is left alone. The store must report <see cref="IChunkLookup.SupportsLookupOfEveryChunk"/>:
/// a federated store needs lookups in every member, and a decorator must forward the answer. This reads the store through
/// <see cref="IChunkLookup"/> and the index through <see cref="IChunkMetadataSyncable"/>.
/// </para>
/// <para>
/// <b>Never writes one copy for lack of support in the other.</b> Before writing, it checks that
/// the store supports <see cref="IChunkMetadataWritable"/> and, with an index, that the store
/// supports <see cref="IChunkLookup"/> and the index <see cref="IChunkMetadataSyncable"/>. It throws
/// <see cref="NotSupportedException"/> naming what is missing.
/// </para>
/// <para>
/// <b>Not one transaction.</b> The store is written first, then the index. If the second write
/// fails, the same call again completes it: the store has nothing left to change, and the index
/// still follows the store.
/// </para>
/// <para>
/// <b>Concurrency.</b> Writes through one tagger run one at a time, so overlapping calls cannot
/// interleave between the store's write and the index's. A write that reaches a copy some other
/// way, such as the store's own <see cref="IChunkMetadataWritable"/>, is not serialized with it.
/// </para>
/// </remarks>
public sealed class ChunkMetadataTagger
{
    // Chunk keys per IChunkLookup request.
    private const int LookupBatchSize = 256;

    private readonly IVectorStore _store;
    private readonly IBm25Index? _keywordIndex;

    // Serializes the paired write, so no other write through this tagger runs between the store's
    // write and the index's: two overlapping overwrites with different values would otherwise
    // leave the store with one and the index with the other.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>Creates a tagger over a vector store and, optionally, a keyword index.</summary>
    /// <param name="store">The vector store, whose copy of the metadata is the source of truth.</param>
    /// <param name="keywordIndex">
    /// The keyword index brought in line with the store, or <see langword="null"/> to tag the store
    /// alone.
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
    /// Restricts the count to chunks whose store copy matches every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty counts every chunk.
    /// </param>
    /// <param name="overwrite">Whether a chunk that holds a different value in the store counts.</param>
    /// <param name="cancellationToken">Cancels the count.</param>
    /// <returns>The count in the store and in the keyword index.</returns>
    /// <exception cref="NotSupportedException">A copy lacks a capability the write needs.</exception>
    public async Task<ChunkMetadataTagResult> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var (store, lookup, index) = Capabilities();

        var storeChunks = await store.CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken)
            .ConfigureAwait(false);
        if (index is null)
            return new ChunkMetadataTagResult(storeChunks, null);

        // The value each store copy will hold after the write, as the write itself decides it.
        var (_, entries) = await IndexTargetsAsync(
            key, lookup!, index,
            chunk => Search.InMemoryBm25Index.WouldChange(chunk, key, value, filter, overwrite)
                ? value
                : chunk.Metadata.TryGetValue(key, out var existing) ? existing : (MetadataValue?)null,
            cancellationToken).ConfigureAwait(false);
        return new ChunkMetadataTagResult(storeChunks, entries);
    }

    /// <summary>
    /// Sets <paramref name="key"/> to <paramref name="value"/> on the store's copy of the chunks that
    /// match <paramref name="filter"/> and lack the key, or, with <paramref name="overwrite"/>, hold a
    /// different value; then sets the keyword index's copy of those chunks to the store's value.
    /// </summary>
    /// <param name="key">The metadata key to set, such as <c>allowed_roles</c>.</param>
    /// <param name="value">The value to set.</param>
    /// <param name="filter">
    /// Restricts the write to chunks whose store copy matches every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty writes every chunk.
    /// </param>
    /// <param name="overwrite">Whether a different existing value in the store is replaced.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The chunks changed in the store and in the keyword index.</returns>
    /// <exception cref="NotSupportedException">
    /// A copy lacks a capability the write needs; neither copy was written.
    /// </exception>
    public async Task<ChunkMetadataTagResult> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var (store, lookup, index) = Capabilities();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var storeChunks = await store.SetChunkMetadataAsync(key, value, filter, overwrite, cancellationToken)
                .ConfigureAwait(false);
            if (index is null)
                return new ChunkMetadataTagResult(storeChunks, null);

            // Read back what the store now holds, so the index follows the store as it is.
            var (targets, _) = await IndexTargetsAsync(
                key, lookup!, index,
                chunk => chunk.Metadata.TryGetValue(key, out var held) ? held : (MetadataValue?)null,
                cancellationToken).ConfigureAwait(false);
            var indexChunks = await index.SetChunkMetadataValuesAsync(key, targets, cancellationToken)
                .ConfigureAwait(false);
            return new ChunkMetadataTagResult(storeChunks, indexChunks);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // The value each index chunk must take to match its store copy, null to lose the key, for every
    // chunk the index holds and the store resolves, whatever the filter: the store is the truth for
    // the key, and selecting by the filter after the write would miss a chunk whose filtered key the
    // write just changed. Also the number of index entries that differ, since an index can hold a
    // chunk twice and the write changes each entry.
    private static async Task<(Dictionary<ChunkKey, MetadataValue?> Targets, long Entries)> IndexTargetsAsync(
        string key,
        IChunkLookup lookup,
        IChunkMetadataSyncable index,
        Func<TextChunk, MetadataValue?> storeValue,
        CancellationToken cancellationToken)
    {
        var indexValues = new Dictionary<ChunkKey, List<MetadataValue?>>();
        foreach (var (chunkKey, indexValue) in await index.GetChunkMetadataValuesAsync(key, cancellationToken).ConfigureAwait(false))
        {
            if (!indexValues.TryGetValue(chunkKey, out var entries))
                indexValues[chunkKey] = entries = [];
            entries.Add(indexValue);
        }

        var targets = new Dictionary<ChunkKey, MetadataValue?>();
        long changedEntries = 0;
        foreach (var batch in indexValues.Keys.Chunk(LookupBatchSize))
        {
            foreach (var chunk in await lookup.GetChunksAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                var chunkKey = new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex);
                if (!indexValues.TryGetValue(chunkKey, out var entries) || targets.ContainsKey(chunkKey))
                    continue;

                var target = storeValue(chunk);
                var differing = 0;
                foreach (var current in entries)
                {
                    if (current != target)
                        differing++;
                }
                if (differing == 0)
                    continue;

                targets[chunkKey] = target;
                changedEntries += differing;
            }
        }

        return (targets, changedEntries);
    }

    private (IChunkMetadataWritable Store, IChunkLookup? Lookup, IChunkMetadataSyncable? Index) Capabilities()
    {
        var storeType = _store is IVectorStoreDecorator decorator ? decorator.InnerStoreType : _store.GetType();
        if (_store is not IChunkMetadataWritable { SupportsMetadataWrite: true } store)
            throw Missing("vector store", storeType, nameof(IChunkMetadataWritable));

        if (_keywordIndex is null)
            return (store, null, null);

        if (_store is not IChunkLookup { SupportsChunkLookup: true } lookup)
            throw Missing("vector store", storeType, nameof(IChunkLookup));

        if (!lookup.SupportsLookupOfEveryChunk)
        {
            throw new NotSupportedException(
                $"The vector store, {_store.GetType().Name}, cannot look up every chunk it holds: its " +
                $"{nameof(IChunkLookup)}.{nameof(IChunkLookup.SupportsLookupOfEveryChunk)} is false. A federated " +
                "store needs lookups in every member, and a decorator must forward its inner store's answer. " +
                "No copy was changed.");
        }

        if (_keywordIndex is not IChunkMetadataSyncable { SupportsMetadataSync: true } index)
            throw Missing("keyword index", _keywordIndex.GetType(), nameof(IChunkMetadataSyncable));

        return (store, lookup, index);
    }

    private static NotSupportedException Missing(string copy, Type type, string capability) =>
        new($"The {copy}, {type.Name}, does not implement {capability}, or a store it federates does not, " +
            "which tagging chunk metadata in place needs. No copy was changed.");
}
