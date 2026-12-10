using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.Qdrant.Tests;

/// <summary>
/// <see cref="QdrantVectorStore"/>'s deletes, run against a real Qdrant: the tail delete that lets
/// a document be replaced without a window where it is absent (#1211), and both deletes against a
/// collection no store has written to yet (#1210).
/// </summary>
/// <remarks>
/// Each store's suite has a test class of this shape, so a divergence between two implementations
/// of one interface member shows up as a difference between two files that should match.
/// </remarks>
public class QdrantDeleteTests : IAsyncLifetime
{
    private readonly IContainer _qdrant = new ContainerBuilder(ContainerImages.For("qdrant/qdrant"))
        .WithPortBinding(6334, true)
        // The gRPC listener, not "Actix runtime found", which is the REST server on 6333.
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Qdrant gRPC listening on 6334"))
        .Build();

    private QdrantVectorStore _sut = null!;

    public async ValueTask InitializeAsync()
    {
        await _qdrant.StartAsync(TestContext.Current.CancellationToken);
        _sut = new QdrantVectorStore("localhost", _qdrant.GetMappedPublicPort(6334), "delete-collection", vectorDimensions: 3);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _qdrant.DisposeAsync();
    }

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

    /// <summary>
    /// A collection written before point ids were derived, and not yet migrated, holds a point
    /// under a random id for each chunk. Storing the document again adds a derived-id point beside
    /// it. The tail delete removes the random-id copy too, at any index.
    /// </summary>
    [Fact]
    public async Task DeletingFromAChunkIndex_AlsoRemovesPointsUnderARandomId()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", 0), Chunk("doc", 1)], ct);
        using var raw = new QdrantClient("localhost", _qdrant.GetMappedPublicPort(6334));
        await raw.UpsertAsync("delete-collection",
        [
            new PointStruct
            {
                Id = Guid.NewGuid(),
                Vectors = new[] { 1f, 0f, 0f },
                Payload = { ["text"] = "legacy copy", ["document_id"] = "doc", ["chunk_index"] = 0, ["metadata"] = "{}" },
            },
        ], wait: true, cancellationToken: ct);

        await _sut.DeleteByDocumentIdAsync("doc", 1, ct);

        var points = await raw.ScrollAsync(
            "delete-collection",
            filter: Conditions.MatchKeyword("document_id", "doc"),
            limit: 10,
            payloadSelector: true,
            cancellationToken: ct);
        var point = Assert.Single(points.Result);
        Assert.Equal("doc-0", point.Payload["text"].StringValue);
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

    /// <summary>The range delete removes the legacy copy too, at any index, as the tail delete does.</summary>
    [Fact]
    public async Task DeletingARange_AlsoRemovesPointsUnderARandomId()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", 0), Chunk("doc", 1)], ct);
        using var raw = new QdrantClient("localhost", _qdrant.GetMappedPublicPort(6334));
        await raw.UpsertAsync("delete-collection",
        [
            new PointStruct
            {
                Id = Guid.NewGuid(),
                Vectors = new[] { 1f, 0f, 0f },
                Payload = { ["text"] = "legacy copy", ["document_id"] = "doc", ["chunk_index"] = 0, ["metadata"] = "{}" },
            },
        ], wait: true, cancellationToken: ct);

        await _sut.DeleteByDocumentIdAsync("doc", 1, 1, ct);

        var points = await raw.ScrollAsync(
            "delete-collection",
            filter: Conditions.MatchKeyword("document_id", "doc"),
            limit: 10,
            payloadSelector: true,
            cancellationToken: ct);
        var point = Assert.Single(points.Result);
        Assert.Equal("doc-0", point.Payload["text"].StringValue);
    }
}
