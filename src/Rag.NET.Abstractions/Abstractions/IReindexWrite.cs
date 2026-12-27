using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>The write half of <see cref="IReindexParticipant.PrepareDocumentAsync"/>.</summary>
public interface IReindexWrite
{
    /// <summary>
    /// The re-embedded chunks this participant keeps in the document store, under the document's own
    /// id and at indices the document's own chunks do not use.
    /// </summary>
    /// <remarks>
    /// The run stores them together with the document's chunks and regenerates their sparse vectors
    /// with them, so <see cref="WriteAsync"/> does not store them again. On a store that can delete a
    /// range of chunk indices the run writes in place and removes what is left over afterwards, so a
    /// failed run never leaves the store without them. Empty by default: a participant that keeps
    /// its chunks elsewhere has none.
    /// </remarks>
    IReadOnlyList<EmbeddedChunk> DocumentChunks => [];

    /// <summary>Stores the re-embedded vectors that are not in <see cref="DocumentChunks"/>. Runs after the document's own chunks are stored.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when written.</returns>
    Task WriteAsync(CancellationToken cancellationToken = default);
}
