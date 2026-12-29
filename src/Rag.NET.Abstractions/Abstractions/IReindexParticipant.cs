using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// A store holding vectors derived from documents, which <c>ReindexStaleAsync</c> re-embeds together
/// with the documents (#1189).
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because a store outside <c>Rag.NET</c> had no way to be re-embedded.</b>
/// <c>ReindexStaleAsync</c> re-embedded a stale document's chunks in the main vector store and
/// stamped it. GraphRAG keeps entity, relationship and community-report vectors in a store of its
/// own, which core cannot reference, so after a model switch those vectors stayed in the old
/// embedding space while the stamp said the document was current. Implementations are resolved as
/// a collection, as <see cref="IDocumentScopedStore"/> is, so a package registers one without
/// coordinating with core.
/// </para>
/// <para>
/// <b>Two phases per document.</b> The run holds the document's lock, reads its chunks and checks its
/// stamp, then calls <see cref="PrepareDocumentAsync"/> on every participant, embeds the chunks,
/// replaces the document in the vector store with them and every write's
/// <see cref="IReindexWrite.DocumentChunks"/>, regenerates sparse vectors, calls
/// <see cref="IReindexWrite.WriteAsync"/> on every prepared write, and stamps the document. The
/// replacement removes whatever else is stored under the document's id. A
/// participant reads and embeds before it and writes after it, so its data survives
/// when its store is the document store. A failure in either phase fails the document, and the next
/// run retries it: before the replacement the document keeps its old stamp, and from then until the
/// end it has one that is stale for every model (#1367).
/// </para>
/// <para>
/// <b>Embedding goes through <see cref="ReindexEmbedding"/>.</b> It embeds as
/// <see cref="EmbeddingPurpose.Document"/> through the run's purpose hook, batched as the run's
/// chunks are, so a participant cannot embed differently from the vectors the stamp describes.
/// </para>
/// </remarks>
public interface IReindexParticipant
{
    /// <summary>
    /// The document store this participant returns <see cref="IReindexWrite.DocumentChunks"/> for, or
    /// <see langword="null"/> when it returns none.
    /// </summary>
    /// <remarks>
    /// The run writes those chunks to its own store, which a caller of the explicit overload chooses.
    /// When that is another store, the chunks would be copied from one to the other, so the run fails
    /// each stale document before it asks this participant for anything.
    /// </remarks>
    IVectorStore? DocumentStore => null;

    /// <summary>Reads and re-embeds what this participant holds for a stale document, without writing it.</summary>
    /// <param name="documentId">The document being re-indexed. The run holds its lock.</param>
    /// <param name="embedding">The run's embedding.</param>
    /// <param name="cancellationToken">Cancels the read and the embedding.</param>
    /// <returns>The write to run after the document is stored, or <see langword="null"/> when this
    /// participant holds nothing for the document.</returns>
    Task<IReindexWrite?> PrepareDocumentAsync(
        string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default);

    /// <summary>Re-embeds data that belongs to no single document, once per run, after the documents.</summary>
    /// <remarks>
    /// Each outcome names its data by an id that is listed in <see cref="ReindexResult"/> as a
    /// document id is. A participant reports a failure as a <see cref="ReindexOutcomeKind.Failed"/>
    /// outcome; an exception thrown from here is listed under the participant's type name.
    /// </remarks>
    /// <param name="embedding">The run's embedding.</param>
    /// <param name="mode">What the run may do: write, or only report.</param>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>One outcome per id that was not fresh.</returns>
    Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
        ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default);
}
