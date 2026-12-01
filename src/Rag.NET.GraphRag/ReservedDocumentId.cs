namespace Rag.NET.GraphRag;

/// <summary>Keeps documents off the ids the community report sets are stored under (#1112, #1129).</summary>
/// <remarks>
/// The report sets live in <see cref="GraphChunkStore"/> under
/// <see cref="GraphProjectionRebuilder.ReportDocumentId"/>, and since #1129 under that id followed by
/// <c>/</c> and a generation number. The graph's document cleanup deletes by document id. A document
/// ingested under one of those ids would have its cleanup delete a report set, leaving communities
/// whose reports global search can no longer find. Only those ids are reserved: another id below
/// <c>graphrag://communities/</c>, such as <c>graphrag://communities/customer</c>, was never
/// reserved and stays a document id.
/// </remarks>
internal static class ReservedDocumentId
{
    /// <summary>Reports whether an id is a report set's.</summary>
    /// <param name="documentId">The document id.</param>
    /// <returns>
    /// <see langword="true"/> for <see cref="GraphProjectionRebuilder.ReportDocumentId"/>, and for it
    /// followed by <c>/</c> and digits only.
    /// </returns>
    internal static bool IsReserved(string documentId)
    {
        const string Prefix = GraphProjectionRebuilder.ReportDocumentId + "/";
        if (string.Equals(documentId, GraphProjectionRebuilder.ReportDocumentId, StringComparison.Ordinal))
        {
            return true;
        }

        if (documentId.Length <= Prefix.Length || !documentId.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = Prefix.Length; i < documentId.Length; i++)
        {
            if (!char.IsAsciiDigit(documentId[i]))
            {
                return false;
            }
        }

        return true;
    }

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
