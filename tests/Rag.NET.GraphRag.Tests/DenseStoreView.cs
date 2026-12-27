using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;

namespace Rag.NET.GraphRag.Tests;

/// <summary>A dense view of a store, with or without the ranged deletes.</summary>
internal sealed class DenseStoreView(InMemoryVectorStore inner) : IVectorStore, IChunkLookup
{
    public Task<IReadOnlyList<TextChunk>> GetChunksAsync(
        IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default) =>
        inner.GetChunksAsync(keys, cancellationToken);

    public bool Trims { get; init; }

    /// <summary>Makes a write that holds one of the document's own chunks throw.</summary>
    public bool FailOwnWrites { get; set; }

    /// <summary>Makes a write that holds a graph chunk throw.</summary>
    public bool FailGraphWrites { get; set; }

    public bool SupportsDeleteFromChunkIndex => Trims;

    public bool SupportsDeleteChunkIndexRange => Trims;

    public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        (FailOwnWrites && chunks.Any(c => c.Chunk.ChunkIndex >= 0)) || (FailGraphWrites && chunks.Any(c => c.Chunk.ChunkIndex < 0))
            ? throw new IOException("write failed")
            : inner.StoreAsync(chunks, cancellationToken);

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
        inner.SearchAsync(queryEmbedding, options, cancellationToken);

    public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
        inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

    public Task DeleteByDocumentIdAsync(string documentId, int fromChunkIndex, CancellationToken cancellationToken = default) =>
        Trims ? inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, cancellationToken) : throw new NotSupportedException();

    public Task DeleteByDocumentIdAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
        Trims
            ? inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken)
            : throw new NotSupportedException();
}
