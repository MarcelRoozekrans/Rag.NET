using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Optional capability for a copy of chunk metadata, such as an <see cref="IBm25Index"/>, that can
/// report and set one key's value chunk by chunk, so it can be brought in line with another copy.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> A keyword index keeps its own copy of each chunk's metadata, and the copies
/// can disagree: a chunk tagged in the vector store but not in the index, or the other way round.
/// <c>ChunkMetadataTagger</c> treats the vector store as the source of truth. After writing the store
/// it reads the store's value of each indexed chunk and sets the index's copy to it, so dense and
/// keyword hits carry the same tag (#1166). <see cref="IChunkMetadataWritable"/> cannot do that, since
/// it sets one value on every chunk a filter selects.
/// </para>
/// <para>
/// <b>Probed on the registered instance.</b> A decorator implements the interface so that it can
/// forward, and overrides <see cref="SupportsMetadataSync"/> to report what its inner copy can do.
/// </para>
/// </remarks>
public interface IChunkMetadataSyncable
{
    /// <summary>Whether this instance can actually report and set values chunk by chunk.</summary>
    bool SupportsMetadataSync => true;

    /// <summary>Returns every chunk this copy holds, with its value for <paramref name="key"/>.</summary>
    /// <param name="key">The metadata key to read, such as <c>allowed_roles</c>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// One entry per chunk this copy holds, with <see langword="null"/> for a chunk that has no entry
    /// for the key. A copy that holds a chunk twice returns it twice.
    /// </returns>
    Task<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>> GetChunkMetadataValuesAsync(
        string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <paramref name="key"/> on each chunk named in <paramref name="values"/> to the value given
    /// for it, or removes the key where the value is <see langword="null"/>, keeping every other
    /// metadata entry.
    /// </summary>
    /// <param name="key">The metadata key to set or remove.</param>
    /// <param name="values">
    /// The value per chunk, <see langword="null"/> to remove the key. A chunk this copy does not hold
    /// is skipped, and every entry this copy holds for a named chunk is changed.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// The number of entries changed. An entry that already holds the value, or already lacks the key
    /// it is to lose, is not counted.
    /// </returns>
    Task<long> SetChunkMetadataValuesAsync(
        string key, IReadOnlyDictionary<ChunkKey, MetadataValue?> values, CancellationToken cancellationToken = default);
}
