namespace Rag.NET.Abstractions;

/// <summary>Is told when a document is deleted, and only then.</summary>
/// <remarks>
/// <para>
/// <b>Why not <see cref="IDocumentScopedStore"/>.</b> A scoped store is purged on the delete path
/// and also on every ingest, by <c>StorageBehavior</c> before it writes the new chunks. Data an
/// ingest writes before that point, such as the graph GraphRAG extracts, would be deleted straight
/// after it was written. A store like that handles re-ingest itself and needs to hear about deletes
/// only (#1112).
/// </para>
/// <para>
/// Only <c>PipelineIngestor.DeleteAsync</c> calls it, after the document-scoped stores.
/// Implementations are resolved as a collection, so several may coexist.
/// </para>
/// <para>
/// <b>It must be idempotent.</b> A document that was never ingested is not an error.
/// </para>
/// </remarks>
public interface IDocumentDeletionHook
{
    /// <summary>Removes what the implementation holds for a deleted document.</summary>
    /// <param name="documentId">The deleted document.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task OnDocumentDeletedAsync(string documentId, CancellationToken cancellationToken = default);
}
