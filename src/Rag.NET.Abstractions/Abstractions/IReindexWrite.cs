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
    /// <para>
    /// The run stores them together with the document's chunks and regenerates their sparse vectors
    /// with them, except for GraphRAG's own, which have none, so <see cref="WriteAsync"/> does not store them again. Empty by default: a
    /// participant that keeps its chunks elsewhere has none. A chunk of another document fails the
    /// document before anything is written.
    /// </para>
    /// <para>
    /// <b>When the run writes in place.</b> It writes first and removes leftovers after, so a failed
    /// write never leaves the store without these chunks, when the store reports
    /// <see cref="IVectorStore.SupportsDeleteChunkIndexRange"/>, and when a store that holds sparse
    /// vectors can clear them, <see cref="ISparseSearchable.SupportsDeleteSparseVectors"/>, or
    /// replaces them on a dense write, <see cref="ISparseSearchable.DenseWriteReplacesSparseVectors"/>.
    /// Otherwise it deletes the document first, and a failed write can lose them. A participant that
    /// could not tell afterwards that they are gone throws from
    /// <see cref="IReindexParticipant.PrepareDocumentAsync"/> instead, as RAPTOR does for its
    /// summaries (#1386): the document then fails with nothing changed.
    /// </para>
    /// </remarks>
    IReadOnlyList<EmbeddedChunk> DocumentChunks => [];

    /// <summary>
    /// Whether <see cref="DocumentChunks"/> are all the document store holds of this document, so the
    /// run neither embeds nor stores the document's own chunks.
    /// </summary>
    /// <remarks>
    /// For a document whose ingestion stored something in place of its chunks, such as RAPTOR
    /// summaries without their leaves. Ignored when <see cref="DocumentChunks"/> is empty.
    /// </remarks>
    bool ReplacesDocumentsOwnChunks => false;

    /// <summary>Stores the re-embedded vectors that are not in <see cref="DocumentChunks"/>. Runs after the document's own chunks are stored.</summary>
    /// <remarks>
    /// The run writes <see cref="ReservedMetadataKeys.EmbeddingModel"/> on <see cref="DocumentChunks"/>.
    /// A chunk written here keeps the metadata it is given, so a participant that read it back from a
    /// store sets that key to <see cref="ReindexEmbedding.ModelId"/>, or the old model's name stays.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when written.</returns>
    Task WriteAsync(CancellationToken cancellationToken = default);
}
