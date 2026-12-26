using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Qdrant.Client;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.Qdrant.Tests;

/// <summary>
/// <see cref="QdrantSparseVectorStore.DeleteSparseVectorsAsync"/> against a real Qdrant (#1230):
/// the range's "splade" vectors go and its points keep their dense vectors, so a replaced document
/// is written first rather than deleted first.
/// </summary>
public class QdrantSparseClearTests : IAsyncLifetime
{
    private const string CollectionName = "sparse-clear-collection";

    private readonly IContainer _qdrant = new ContainerBuilder(ContainerImages.For("qdrant/qdrant"))
        .WithPortBinding(6334, true)
        // Wait for the gRPC listener, not "Actix runtime found": that line is the REST server on 6333
        // and is logged 1-2 ms before gRPC on 6334 starts listening.
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Qdrant gRPC listening on 6334"))
        .Build();

    private QdrantSparseVectorStore _sut = null!;
    private QdrantClient _raw = null!;

    public async ValueTask InitializeAsync()
    {
        await _qdrant.StartAsync(TestContext.Current.CancellationToken);
        var port = _qdrant.GetMappedPublicPort(6334);
        _sut = new QdrantSparseVectorStore("localhost", port, CollectionName, vectorDimensions: 3);
        _raw = new QdrantClient("localhost", port);
    }

    public async ValueTask DisposeAsync()
    {
        _raw.Dispose();
        _sut.Dispose();
        await _qdrant.DisposeAsync();
    }

    /// <summary>
    /// Both bounds are included, a negative index is cleared like any other, and the points stay
    /// with their dense vectors: the replacement has just written them. A point in the range with
    /// no sparse vector, here index 0, is no error.
    /// </summary>
    [Fact]
    public async Task ClearsTheRangesSparseVectorsAndKeepsThePoints()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(ct);
        var chunks = new[]
        {
            Chunk("clear-range", -2, "a"), Chunk("clear-range", -1, "b"), Chunk("clear-range", 0, "c"),
            Chunk("clear-range", 1, "d"), Chunk("clear-range", 2, "e"), Chunk("clear-other", 0, "f"),
        };
        await _sut.StoreAsync(chunks, ct);
        await _sut.StoreSparseAsync([.. chunks.Where(c => !string.Equals(c.Chunk.Text, "c", StringComparison.Ordinal)).Select(c => (c, Sparse()))], ct);

        Assert.True(_sut.SupportsDeleteSparseVectors);
        await _sut.DeleteSparseVectorsAsync("clear-range", -1, 1, ct);

        using var recorder = new SpanRecorder();
        var hits = await _sut.SearchSparseAsync(Sparse(), new SearchOptions { TopK = 20 }, ct);
        string[] found = [.. hits.Select(h => $"{h.Chunk.DocumentId.Value}#{h.Chunk.ChunkIndex}").Order(StringComparer.Ordinal)];
        Assert.Equal(["clear-other#0", "clear-range#-2", "clear-range#2"], found);
        Assert.Equal($"retrieval {CollectionName}", Assert.Single(recorder.Spans).DisplayName);

        var dense = await _sut.SearchAsync(new[] { 1f, 0f, 0f }, new SearchOptions { TopK = 20 }, ct);
        Assert.Equal(6, dense.Count);
        Assert.Equal(6UL, await _raw.CountAsync(CollectionName, exact: true, cancellationToken: ct));
    }

    /// <summary>
    /// Pins what <see cref="QdrantSparseVectorStore.DenseWriteReplacesSparseVectors"/> claims: a
    /// dense upsert replaces the whole point, so the point's "splade" vector is gone after it.
    /// </summary>
    [Fact]
    public async Task ADenseWriteDropsThePointsSparseVector()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(ct);
        var chunk = Chunk("rewritten", 0, "old");
        await _sut.StoreAsync([chunk], ct);
        await _sut.StoreSparseAsync([(chunk, Sparse())], ct);

        await _sut.StoreAsync([Chunk("rewritten", 0, "new")], ct);

        Assert.Empty(await _sut.SearchSparseAsync(Sparse(), new SearchOptions { TopK = 20 }, ct));
        Assert.Single(await _sut.SearchAsync(new[] { 1f, 0f, 0f }, new SearchOptions { TopK = 20 }, ct));
    }

    [Fact]
    public async Task ReversedBounds_Throw() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.DeleteSparseVectorsAsync("doc", 1, 0, TestContext.Current.CancellationToken));

    /// <summary>Before <c>InitializeAsync</c> there is no collection, so nothing to clear and no error.</summary>
    [Fact]
    public async Task BeforeInitialisation_IsANoOp()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.DeleteSparseVectorsAsync("doc", int.MinValue, int.MaxValue, ct);

        Assert.False(await _raw.CollectionExistsAsync(CollectionName, ct));
    }

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, string text) => new()
    {
        Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex },
        Embedding = new[] { 1f, 0f, 0f },
    };

    private static Models.SparseVector Sparse() => new() { Indices = new[] { 9 }, Values = new[] { 1f } };
}
