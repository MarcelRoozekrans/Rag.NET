using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Optional capability for an <see cref="IVectorStore"/> or an <see cref="IBm25Index"/> that can
/// count its stored chunks by metadata without a query vector.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> The RBAC and trust-level guards can deny chunks that lack their metadata
/// key, and a startup check reports how many stored chunks that affects. A similarity search cannot
/// answer "how many chunks have no <c>allowed_roles</c>", so the count is a capability of its own,
/// next to <see cref="IVectorStore"/> rather than on it, so that existing implementations keep
/// compiling.
/// </para>
/// <para>
/// <b>Probed on the registered instance, like <see cref="IChunkLookup"/>.</b> A decorator
/// implements the interface so that it can forward, and overrides
/// <see cref="SupportsMetadataCount"/> to report what its inner store can do. Check that property,
/// not only the type.
/// </para>
/// </remarks>
public interface IChunkMetadataCountable
{
    /// <summary>Whether this instance can actually count.</summary>
    /// <remarks>
    /// <see langword="true"/> for a store implementing the capability itself, the default. A
    /// decorator overrides it to report what its inner store can do.
    /// </remarks>
    bool SupportsMetadataCount => true;

    /// <summary>
    /// Counts the stored chunks that have no metadata entry for <paramref name="key"/> and match
    /// <paramref name="filter"/>.
    /// </summary>
    /// <param name="key">The metadata key whose absence is counted, such as <c>allowed_roles</c>.</param>
    /// <param name="filter">
    /// Restricts the count to chunks matching every entry, with the semantics of
    /// <see cref="MetadataFilterMatcher.Matches"/>; <see langword="null"/> or empty counts the whole
    /// store.
    /// </param>
    /// <param name="cancellationToken">Cancels the count.</param>
    /// <returns>The number of matching chunks without <paramref name="key"/>.</returns>
    Task<long> CountChunksMissingKeyAsync(
        string key,
        IDictionary<string, MetadataValue>? filter,
        CancellationToken cancellationToken = default);
}
