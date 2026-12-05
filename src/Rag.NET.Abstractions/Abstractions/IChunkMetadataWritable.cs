using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Optional capability for an <see cref="IVectorStore"/> or an <see cref="IBm25Index"/> that can set
/// a metadata value on stored chunks in place, without storing them again and without recomputing
/// their embeddings.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> Deny-by-default for untagged chunks hides every stored chunk without
/// <c>allowed_roles</c>, or treats one without <c>trust_level</c> as untrusted. Re-ingesting a
/// corpus only to add a tag costs a call to the embedding model per chunk; this capability tags it
/// where it is. The <c>ragnet tag</c> command uses it. It sits next to <see cref="IVectorStore"/>
/// rather than on it, so that existing implementations keep compiling.
/// </para>
/// <para>
/// <b>Which chunks change.</b> A chunk changes when it matches the filter and has no entry for the
/// key, or, with <c>overwrite</c>, has an entry with a different value. An entry with an equal
/// value is never counted.
/// </para>
/// <para>
/// <b>Only this instance's copy.</b> A keyword index such as an <see cref="IBm25Index"/> keeps its
/// own copy of each chunk's metadata, so a store's write does not reach it. The bundled indexes
/// implement this interface too, and <c>ChunkMetadataTagger</c> in the Rag.NET package writes the
/// store and brings the index in line with it, through <see cref="IChunkMetadataSyncable"/>.
/// </para>
/// <para>
/// <b>Probed on the registered instance, like <see cref="IChunkMetadataCountable"/>.</b> A
/// decorator implements the interface so that it can forward, and overrides
/// <see cref="SupportsMetadataWrite"/> to report what its inner store can do. Check that property,
/// not only the type.
/// </para>
/// </remarks>
public interface IChunkMetadataWritable
{
    /// <summary>Whether this instance can actually set metadata.</summary>
    /// <remarks>
    /// <see langword="true"/> for a store implementing the capability itself, the default. A
    /// decorator overrides it to report what its inner store can do.
    /// </remarks>
    bool SupportsMetadataWrite => true;

    /// <summary>
    /// Counts the stored chunks that <see cref="SetChunkMetadataAsync"/> would change with the same
    /// arguments, and changes nothing.
    /// </summary>
    /// <param name="key">The metadata key to set, such as <c>allowed_roles</c>.</param>
    /// <param name="value">The value to set.</param>
    /// <param name="filter">
    /// Restricts the count to chunks matching every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty counts the whole
    /// store.
    /// </param>
    /// <param name="overwrite">
    /// Whether a chunk that already holds a different value for <paramref name="key"/> counts.
    /// </param>
    /// <param name="cancellationToken">Cancels the count.</param>
    /// <returns>The number of chunks that would change.</returns>
    Task<long> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <paramref name="key"/> to <paramref name="value"/> on the stored chunks that match
    /// <paramref name="filter"/> and lack the key, or, with <paramref name="overwrite"/>, hold a
    /// different value.
    /// </summary>
    /// <param name="key">The metadata key to set, such as <c>allowed_roles</c>.</param>
    /// <param name="value">The value to set.</param>
    /// <param name="filter">
    /// Restricts the write to chunks matching every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty writes to the
    /// whole store.
    /// </param>
    /// <param name="overwrite">Whether a different existing value is replaced.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The number of chunks changed.</returns>
    Task<long> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default);
}
