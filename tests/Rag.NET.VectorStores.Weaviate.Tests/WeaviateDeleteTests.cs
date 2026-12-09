using Rag.NET.Abstractions;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Weaviate.Tests;

/// <summary>
/// <see cref="WeaviateVectorStore"/>'s deletes, run against a real Weaviate: the tail delete that
/// lets a document be replaced without a window where it is absent (#1211), and both deletes
/// against a class no store has written to yet (#1210).
/// </summary>
/// <remarks>
/// Each store's suite has a test class of this shape, so a divergence between two implementations
/// of one interface member shows up as a difference between two files that should match.
/// </remarks>
[Collection("Weaviate")]
public sealed class WeaviateDeleteTests(WeaviateContainerFixture fixture) : IDisposable
{
    private readonly WeaviateVectorStore _sut = new(new WeaviateOptions
    {
        Endpoint = fixture.Endpoint,
        ClassName = $"Delete{Guid.CreateVersion7():N}",
        VectorDimensions = 3,
    });

    public void Dispose() => _sut.Dispose();

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk
        {
            DocumentId = new DocumentId(documentId),
            ChunkIndex = chunkIndex,
            Text = $"{documentId}-{chunkIndex}",
        },
        Embedding = new ReadOnlyMemory<float>([1f, 0f, 0f]),
    };

    private async Task<int[]> StoredIndicesAsync(string documentId)
    {
        var keys = Enumerable.Range(-4, 12).Select(i => new ChunkKey(documentId, i)).ToArray();
        var chunks = await _sut.GetChunksAsync(keys, TestContext.Current.CancellationToken);
        return [.. chunks.Select(c => c.ChunkIndex).Order()];
    }

    [Fact]
    public void TheStoreReportsThatItCanDeleteFromAChunkIndex() =>
        Assert.True(((IVectorStore)_sut).SupportsDeleteFromChunkIndex);

    [Fact]
    public async Task DeletingAWholeDocumentFromAStoreNeverWrittenTo_DeletesNothingWithoutError() =>
        await _sut.DeleteByDocumentIdAsync("doc", TestContext.Current.CancellationToken);

    [Fact]
    public async Task DeletingFromAChunkIndexInAStoreNeverWrittenTo_DeletesNothingWithoutError() =>
        await _sut.DeleteByDocumentIdAsync("doc", 2, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DeletingFromAChunkIndex_RemovesThatIndexAndAbove_AndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
            [Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1), Chunk("doc", 2), Chunk("doc", 3), Chunk("other", 3)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", 2, ct);

        var kept = await StoredIndicesAsync("doc");
        var other = await StoredIndicesAsync("other");
        Assert.Equal(new[] { -1, 0, 1 }, kept);
        Assert.Equal(new[] { 3 }, other);
    }

    /// <summary>
    /// Chunk indices can be negative, graph chunks' are, and the whole-document delete takes those
    /// too.
    /// </summary>
    [Fact]
    public async Task DeletingTheWholeDocument_RemovesNegativeIndicesToo()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", -2), Chunk("doc", 0), Chunk("doc", 1)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", ct);

        Assert.Empty(await StoredIndicesAsync("doc"));
    }

    [Fact]
    public async Task ANegativeBound_RemovesTheNegativeIndicesAtOrAboveIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", -2), Chunk("doc", -1), Chunk("doc", 0)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", -1, ct);

        var kept = await StoredIndicesAsync("doc");
        Assert.Equal(new[] { -2 }, kept);
    }

    [Fact]
    public void TheStoreReportsThatItCanDeleteARangeOfChunkIndices() =>
        Assert.True(((IVectorStore)_sut).SupportsDeleteChunkIndexRange);

    [Fact]
    public async Task DeletingARangeInAStoreNeverWrittenTo_DeletesNothingWithoutError() =>
        await _sut.DeleteByDocumentIdAsync("doc", -3, -2, TestContext.Current.CancellationToken);

    /// <summary>
    /// The trims around a new version (#1213): below a graph chunk set's lowest index, and above a
    /// document's highest. Both bounds are included, and every other index stays.
    /// </summary>
    [Fact]
    public async Task DeletingARange_RemovesTheIndicesBetweenTheBounds_AndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
            [Chunk("doc", -4), Chunk("doc", -3), Chunk("doc", -2), Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1),
                Chunk("doc", 2), Chunk("other", -3)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", int.MinValue, -3, ct);
        await _sut.DeleteByDocumentIdAsync("doc", 2, int.MaxValue, ct);

        var kept = await StoredIndicesAsync("doc");
        var other = await StoredIndicesAsync("other");
        Assert.Equal(new[] { -2, -1, 0, 1 }, kept);
        Assert.Equal(new[] { -3 }, other);
    }

    [Fact]
    public async Task DeletingARangeWhoseBoundsAreReversed_Throws() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.DeleteByDocumentIdAsync("doc", 1, 0, TestContext.Current.CancellationToken));
}
