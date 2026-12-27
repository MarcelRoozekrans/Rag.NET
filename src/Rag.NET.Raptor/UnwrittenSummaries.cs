using System.Collections.Concurrent;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>
/// Summaries a re-index read and has not written back yet, by document id.
/// </summary>
/// <remarks>
/// <see cref="RaptorSummaryReembedder"/> keeps them for a retry, and
/// <see cref="RaptorIngestionBehavior"/> forgets them once an ingest has stored the document again.
/// What the store holds cannot tell the two apart: a partial write and a newer, smaller tree over
/// the same leaves can look the same. Both run under the document's lock.
/// </remarks>
internal sealed class UnwrittenSummaries
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<TextChunk>> _byDocument = new(StringComparer.Ordinal);

    /// <summary>Keeps a document's summaries until <see cref="Forget"/>.</summary>
    internal void Keep(string documentId, IReadOnlyList<TextChunk> summaries) => _byDocument[documentId] = summaries;

    /// <summary>The summaries kept for a document, if any.</summary>
    internal IReadOnlyList<TextChunk>? Find(string documentId) => _byDocument.GetValueOrDefault(documentId);

    /// <summary>Forgets a document's summaries: they are written, or a newer version is stored.</summary>
    internal void Forget(string documentId) => _byDocument.TryRemove(documentId, out _);
}
