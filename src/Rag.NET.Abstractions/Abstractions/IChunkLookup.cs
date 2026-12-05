using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Optional capability for an <see cref="IVectorStore"/> that can return chunks by identity rather
/// than by similarity.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a search-oriented store needs this at all.</b> GraphRAG's local search puts the source
/// chunks that produced its selected entities in front of the model, chosen by graph provenance —
/// <c>GraphEntity.SourceChunkIds</c> — and never by score. There is no query vector that reliably
/// returns exactly those chunks, and a metadata filter cannot express "any of these twenty
/// <c>(document, index)</c> pairs" on most backends. So the lookup is by key or it does not happen.
/// </para>
/// <para>
/// <b>Probed on the registered instance, like every other capability here.</b> A store that does
/// not implement this leaves local search's Sources section empty — half its token budget unspent —
/// which is why <see cref="SupportsChunkLookup"/> exists rather than an <c>is IChunkLookup</c>
/// test alone: a decorator has to implement the interface to be able to forward it, and would
/// otherwise claim a capability its inner store does not have. <c>ResilientVectorStore</c> does
/// exactly that, delegating this property, the same way it delegates
/// <see cref="IScoreScaleAware.ScoreScale"/>.
/// </para>
/// </remarks>
public interface IChunkLookup
{
    /// <summary>Whether this instance can actually serve lookups.</summary>
    /// <remarks>
    /// <see langword="true"/> for a store implementing the capability itself — the default. A
    /// decorator implements the interface unconditionally so that it can forward, and overrides
    /// this to report what its inner store can do.
    /// </remarks>
    bool SupportsChunkLookup => true;

    /// <summary>
    /// Whether a lookup on this instance resolves every chunk the store holds, not only some of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it exists.</b> <see cref="SupportsChunkLookup"/> may be true when only part of the
    /// store can be read: a federation reports it when any member can, which suits a reader that
    /// treats a missing chunk as deleted. <c>ChunkMetadataTagger</c> cannot. It writes metadata to
    /// the whole store and must read back every chunk it may have changed, to bring the keyword
    /// index in line (#1166).
    /// </para>
    /// <para>
    /// <b>The default.</b> It equals <see cref="SupportsChunkLookup"/>, except on an
    /// <see cref="IVectorStoreDecorator"/>, where it is <see langword="false"/>: a decorator written
    /// before this member existed cannot say what its inner store covers, so it is not trusted. A
    /// decorator overrides it to forward its inner store's answer, and a store that can read only
    /// part of its chunks overrides it to say so.
    /// </para>
    /// </remarks>
    bool SupportsLookupOfEveryChunk => SupportsChunkLookup && this is not IVectorStoreDecorator;

    /// <summary>
    /// Returns the chunks for the given keys. Keys with no stored chunk are absent from the result
    /// rather than an error, and the order of the result is not the order of the keys.
    /// </summary>
    /// <remarks>
    /// A missing key is ordinary: a document deleted since extraction leaves the graph naming
    /// chunks that no longer exist, and that is not a reason to fail a query. Callers that need the
    /// keys' order — local search does, since its source ordering is graph-derived — should
    /// re-associate by <see cref="ChunkKey"/> themselves.
    /// </remarks>
    /// <param name="keys">Chunk identities to fetch.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The chunks that exist, in unspecified order.</returns>
    Task<IReadOnlyList<TextChunk>> GetChunksAsync(
        IReadOnlyList<ChunkKey> keys,
        CancellationToken cancellationToken = default);
}
