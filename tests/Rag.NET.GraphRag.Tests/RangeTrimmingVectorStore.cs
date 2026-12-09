using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// A dense-only store that can delete a range of chunk indices, as every shipped store without
/// sparse vectors can (#1213). It forwards to an <see cref="InMemoryVectorStore"/>, hiding its
/// <see cref="ISparseSearchable"/>, and fails writes on request.
/// </summary>
internal sealed class RangeTrimmingVectorStore : IVectorStore, IChunkLookup, IDisposable
{
    private readonly InMemoryVectorStore _inner = new();

    /// <summary>Makes every write throw, before it stores anything.</summary>
    public bool FailWrites { get; set; }

    public bool SupportsDeleteFromChunkIndex => true;

    public bool SupportsDeleteChunkIndexRange => true;

    public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        FailWrites ? throw new IOException("write failed") : _inner.StoreAsync(chunks, cancellationToken);

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
        _inner.SearchAsync(queryEmbedding, options, cancellationToken);

    public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
        _inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

    public Task DeleteByDocumentIdAsync(string documentId, int fromChunkIndex, CancellationToken cancellationToken = default) =>
        _inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, cancellationToken);

    public Task DeleteByDocumentIdAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
        _inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);

    public Task<IReadOnlyList<TextChunk>> GetChunksAsync(
        IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default) =>
        _inner.GetChunksAsync(keys, cancellationToken);

    /// <summary>The text of every chunk stored, in no particular order.</summary>
    public async Task<List<string>> TextsAsync()
    {
        var stored = await _inner.SearchAsync(
            new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 100 }, TestContext.Current.CancellationToken);
        return [.. stored.Select(r => r.Chunk.Text)];
    }

    public void Dispose() => _inner.Dispose();
}
