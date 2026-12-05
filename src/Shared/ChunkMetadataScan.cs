using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.VectorStores;

/// <summary>
/// Counts chunks missing a metadata key by reading every stored chunk, for the stores whose
/// backend cannot express "this key is absent" on data they already hold (#1162).
/// </summary>
/// <remarks>
/// <para>
/// Linked into the Weaviate, Chroma, Redis and Pinecone packages rather than published from a
/// shared one, as <c>VectorStoreInitialisationGate.cs</c> is: one definition, no new dependency,
/// and nothing added to any package's public surface.
/// </para>
/// <para>
/// Each store pages through its own records, which is the part that differs: a Weaviate cursor, a
/// Chroma <c>get</c> with an offset, a RediSearch aggregate cursor and a Pinecone <c>list</c> plus
/// <c>fetch</c>. This decides what counts, so the four cannot disagree with each other or with
/// the in-memory store: a chunk counts when its metadata has no entry for the key and it matches
/// the filter by <see cref="MetadataFilterMatcher.Matches"/>, the semantics
/// <see cref="IChunkMetadataCountable"/> names.
/// </para>
/// </remarks>
internal static class ChunkMetadataScan
{
    /// <summary>Counts the chunks in <paramref name="chunks"/> without <paramref name="key"/> that match <paramref name="filter"/>.</summary>
    /// <param name="chunks">Every stored chunk, read page by page by the store.</param>
    /// <param name="key">The metadata key whose absence is counted.</param>
    /// <param name="filter">The metadata filter; <see langword="null"/> or empty counts every chunk.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The number of counted chunks.</returns>
    public static async Task<long> CountMissingKeyAsync(
        IAsyncEnumerable<TextChunk> chunks,
        string key,
        IDictionary<string, MetadataValue>? filter,
        CancellationToken cancellationToken)
    {
        long count = 0;
        await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (!chunk.Metadata.ContainsKey(key) && MetadataFilterMatcher.Matches(chunk, filter))
                count++;
        }

        return count;
    }
}
