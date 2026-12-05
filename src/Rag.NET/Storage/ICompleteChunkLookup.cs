using Rag.NET.Abstractions;

namespace Rag.NET.Storage;

/// <summary>
/// Reports whether an <see cref="IChunkLookup"/> can resolve every chunk the store holds, not only
/// some of them.
/// </summary>
/// <remarks>
/// Internal, for <see cref="ChunkMetadataTagger"/>. A <see cref="FederatedVectorStore"/> reports
/// lookup support when any member has it, which suits a reader that can live with a missing chunk.
/// The tagger cannot: it writes metadata to every member and must read back every chunk it may
/// have changed. The federation answers this recursively, and a decorator such as
/// <c>ResilientVectorStore</c> forwards it, so the answer does not depend on the outermost type.
/// </remarks>
internal interface ICompleteChunkLookup
{
    /// <summary>Whether a lookup resolves every chunk this store holds.</summary>
    bool SupportsLookupOfEveryChunk { get; }

    /// <summary>
    /// Whether <paramref name="store"/> can resolve every chunk it holds: its own answer when it
    /// implements this interface, otherwise whether it supports <see cref="IChunkLookup"/> at all.
    /// </summary>
    static bool CanLookUpEveryChunk(object store) =>
        store is ICompleteChunkLookup complete
            ? complete.SupportsLookupOfEveryChunk
            : store is IChunkLookup { SupportsChunkLookup: true };
}
