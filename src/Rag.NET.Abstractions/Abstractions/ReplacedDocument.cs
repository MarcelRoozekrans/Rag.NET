using System.Runtime.InteropServices;

namespace Rag.NET.Abstractions;

/// <summary>A document being replaced, and the range of chunk indices the writer is replacing.</summary>
/// <remarks>
/// GraphRAG files a document's graph chunks under the document's own id, below 0. Each of the two
/// writers replaces its own side, so neither removes what the other wrote to a store they share
/// (#1368).
/// </remarks>
/// <param name="DocumentId">The document.</param>
/// <param name="FromChunkIndex">The lowest index replaced.</param>
/// <param name="ToChunkIndex">The highest index replaced.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ReplacedDocument(string DocumentId, int FromChunkIndex, int ToChunkIndex)
{
    /// <summary>Whether every chunk under the id is replaced.</summary>
    public bool IsWhole => FromChunkIndex == int.MinValue && ToChunkIndex == int.MaxValue;

    /// <summary>Everything under the id.</summary>
    public static ReplacedDocument Whole(string documentId) => new(documentId, int.MinValue, int.MaxValue);

    /// <summary>The document's own chunks and RAPTOR summaries, from 0 up.</summary>
    public static ReplacedDocument OwnChunks(string documentId) => new(documentId, 0, int.MaxValue);

    /// <summary>The document's graph chunks, from -1 down.</summary>
    public static ReplacedDocument GraphChunks(string documentId) => new(documentId, int.MinValue, -1);
}
