namespace Rag.NET.GraphRag;

/// <summary>Keeps documents off the id the community report set is stored under (#1112).</summary>
/// <remarks>
/// The report set lives in <see cref="GraphChunkStore"/> under
/// <see cref="GraphProjectionRebuilder.ReportDocumentId"/>, and the graph's document cleanup deletes
/// by document id. A document ingested under that id would have its cleanup delete the report set,
/// leaving communities whose reports global search can no longer find.
/// </remarks>
internal static class ReservedDocumentId
{
    /// <summary>Reports whether an id is the report set's.</summary>
    /// <param name="documentId">The document id.</param>
    /// <returns><see langword="true"/> for <see cref="GraphProjectionRebuilder.ReportDocumentId"/>.</returns>
    internal static bool IsReserved(string documentId) =>
        string.Equals(documentId, GraphProjectionRebuilder.ReportDocumentId, StringComparison.Ordinal);

    /// <summary>Refuses a document stored under the report set's id.</summary>
    /// <param name="documentId">The document id.</param>
    /// <exception cref="ArgumentException">The id is reserved.</exception>
    internal static void ThrowIfReserved(string documentId)
    {
        if (IsReserved(documentId))
        {
            throw new ArgumentException(
                $"The document id '{documentId}' is reserved for GraphRAG's community reports. "
                + "Ingest the document under another id.",
                nameof(documentId));
        }
    }
}
