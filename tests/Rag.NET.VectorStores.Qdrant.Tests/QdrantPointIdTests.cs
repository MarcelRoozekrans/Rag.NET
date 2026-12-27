using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.Qdrant.Tests;

/// <summary>
/// The dense <see cref="QdrantVectorStore"/>'s point ids, against a real Qdrant (#1196): a chunk
/// stored again under its <c>(DocumentId, ChunkIndex)</c> replaces its point, and
/// <see cref="QdrantVectorStore.MigratePointIdsAsync"/> moves the random-id points earlier versions
/// stored. The legacy points are written through a raw client with the payload those versions wrote.
/// </summary>
public class QdrantPointIdTests : IAsyncLifetime
{
    private const string CollectionName = "point-id-collection";

    private readonly IContainer _qdrant = new ContainerBuilder(ContainerImages.For("qdrant/qdrant"))
        .WithPortBinding(6334, true)
        // Wait for the gRPC listener, not "Actix runtime found": that line is the REST server on 6333
        // and is logged 1-2 ms before gRPC on 6334 starts listening.
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Qdrant gRPC listening on 6334"))
        .Build();

    private int _port;
    private QdrantVectorStore _sut = null!;
    private QdrantClient _raw = null!;

    public async ValueTask InitializeAsync()
    {
        await _qdrant.StartAsync(TestContext.Current.CancellationToken);
        _port = _qdrant.GetMappedPublicPort(6334);
        _sut = new QdrantVectorStore("localhost", _port, CollectionName, vectorDimensions: 3);
        _raw = new QdrantClient("localhost", _port);
    }

    public async ValueTask DisposeAsync()
    {
        _raw.Dispose();
        _sut.Dispose();
        await _qdrant.DisposeAsync();
    }

    [Fact]
    public async Task StoringAChunkAgainReplacesItsPoint()
    {
        var token = TestContext.Current.CancellationToken;

        await _sut.StoreAsync([Chunk("doc-1", 0, "old text", [1f, 0f, 0f])], token);
        await _sut.StoreAsync([Chunk("doc-1", 0, "new text", [0f, 1f, 0f])], token);

        Assert.Equal(1UL, await _raw.CountAsync(CollectionName, exact: true, cancellationToken: token));
        var chunk = Assert.Single(await _sut.GetChunksAsync([new ChunkKey("doc-1", 0)], token));
        Assert.Equal("new text", chunk.Text);
    }

    [Fact]
    public async Task APointIsStoredUnderTheIdDerivedFromItsKey()
    {
        var token = TestContext.Current.CancellationToken;

        await _sut.StoreAsync([Chunk("doc-1", -3, "graph chunk", [1f, 0f, 0f])], token);

        var point = Assert.Single(await _raw.RetrieveAsync(
            CollectionName, QdrantVectorStore.DeterministicPointId("doc-1", -3), cancellationToken: token));
        Assert.Equal("graph chunk", point.Payload["text"].StringValue);
    }

    [Fact]
    public async Task MigrationMovesRandomIdPointsKeepingTheirPayloadAndVector()
    {
        var token = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(token);
        var first = await StoreLegacyAsync("doc-1", 0, "cats", [1f, 0f, 0f], token, ("department", "hr"));
        var second = await StoreLegacyAsync("doc-1", -1, "graph entity", [0f, 1f, 0f], token);

        var result = await _sut.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 2, DuplicatesRemoved: 0), result);
        Assert.Empty(await _raw.RetrieveAsync(CollectionName, [first, second], cancellationToken: token));
        var moved = Assert.Single(await _raw.RetrieveAsync(
            CollectionName, QdrantVectorStore.DeterministicPointId("doc-1", 0), withVectors: true, cancellationToken: token));
        Assert.Equal([1f, 0f, 0f], moved.Vectors.Vector.GetDenseVector()!.Data);
        var hit = Assert.Single(await _sut.SearchAsync(
            new[] { 1f, 0f, 0f },
            new SearchOptions { TopK = 5, MetadataFilter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["department"] = "hr" } },
            token));
        Assert.Equal("cats", hit.Chunk.Text);
        Assert.Equal("hr", hit.Chunk.Metadata["department"]);
        Assert.Equal(2UL, await _raw.CountAsync(CollectionName, exact: true, cancellationToken: token));
    }

    [Fact]
    public async Task MigrationDropsARandomIdPointWhoseKeyAlreadyHasItsDerivedPoint()
    {
        var token = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(token);
        await StoreLegacyAsync("doc-1", 0, "old text", [1f, 0f, 0f], token);
        await _sut.StoreAsync([Chunk("doc-1", 0, "new text", [0f, 1f, 0f])], token);

        var result = await _sut.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 0, DuplicatesRemoved: 1), result);
        Assert.Equal(1UL, await _raw.CountAsync(CollectionName, exact: true, cancellationToken: token));
        Assert.Equal("new text", Assert.Single(await _sut.GetChunksAsync([new ChunkKey("doc-1", 0)], token)).Text);
    }

    [Fact]
    public async Task MigrationKeepsOnePointOfTwoRandomIdPointsWithOneKey()
    {
        var token = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(token);
        await StoreLegacyAsync("doc-1", 0, "first copy", [1f, 0f, 0f], token);
        await StoreLegacyAsync("doc-1", 0, "second copy", [0f, 1f, 0f], token);

        var result = await _sut.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 1, DuplicatesRemoved: 1), result);
        Assert.Equal(1UL, await _raw.CountAsync(CollectionName, exact: true, cancellationToken: token));
        Assert.Single(await _raw.RetrieveAsync(
            CollectionName, QdrantVectorStore.DeterministicPointId("doc-1", 0), cancellationToken: token));
    }

    [Fact]
    public async Task MigrationCrossesScrollPagesAndASecondRunFindsNothing()
    {
        var token = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(token);
        const int count = 600;
        var points = Enumerable.Range(0, count)
            .Select(i => LegacyPoint(Guid.NewGuid(), "doc-many", i, $"chunk {i}", [1f, i, 0f]))
            .ToList();
        await _raw.UpsertAsync(CollectionName, points, cancellationToken: token);

        var first = await _sut.MigratePointIdsAsync(token);
        var second = await _sut.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: count, DuplicatesRemoved: 0), first);
        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 0, DuplicatesRemoved: 0), second);
        Assert.Equal((ulong)count, await _raw.CountAsync(CollectionName, exact: true, cancellationToken: token));
        var derived = Enumerable.Range(0, count).Select(i => QdrantVectorStore.DeterministicPointId("doc-many", i)).ToList();
        Assert.Equal(count, (await _raw.RetrieveAsync(CollectionName, [.. derived.Select(id => (PointId)id)], cancellationToken: token)).Count);
    }

    [Fact]
    public async Task ALookupFindsEveryKeyBesideRandomIdCopies_AndReturnsTheDerivedPoint()
    {
        const int count = 40;
        var token = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(token);
        var legacy = Enumerable.Range(0, count)
            .SelectMany(i => Enumerable.Range(0, 3).Select(_ => LegacyPoint(Guid.NewGuid(), "doc-dup", i, $"old {i}", [1f, i, 0f])))
            .ToList();
        await _raw.UpsertAsync(CollectionName, legacy, cancellationToken: token);
        await _sut.StoreAsync(
            [.. Enumerable.Range(0, count).Select(i => new EmbeddedChunk
            {
                Chunk = new TextChunk { DocumentId = new DocumentId("doc-dup"), ChunkIndex = i, Text = $"new {i}" },
                Embedding = new[] { 1f, 0f, 0f },
            })],
            token);

        var found = await _sut.GetChunksAsync([.. Enumerable.Range(0, count).Select(i => new ChunkKey("doc-dup", i))], token);

        Assert.Equal(
            Enumerable.Range(0, count).Select(i => (i, $"new {i}")),
            found.OrderBy(c => c.ChunkIndex).Select(c => (c.ChunkIndex, c.Text)));
    }

    [Fact]
    public async Task MigrationLeavesAPointWithoutAChunkKeyAlone()
    {
        var token = TestContext.Current.CancellationToken;
        await _sut.InitializeAsync(token);
        var foreign = Guid.NewGuid();
        await _raw.UpsertAsync(CollectionName,
            [new PointStruct { Id = foreign, Vectors = new[] { 1f, 0f, 0f }, Payload = { ["note"] = "not a chunk" } }],
            cancellationToken: token);

        var result = await _sut.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 0, DuplicatesRemoved: 0), result);
        Assert.Single(await _raw.RetrieveAsync(CollectionName, foreign, cancellationToken: token));
    }

    [Fact]
    public async Task MigrationOfAMissingCollectionCreatesNothing()
    {
        var token = TestContext.Current.CancellationToken;

        var result = await _sut.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 0, DuplicatesRemoved: 0), result);
        Assert.False(await _raw.CollectionExistsAsync(CollectionName, token));
    }

    [Fact]
    public async Task MigrationMovesTheSparseVectorWithThePoint()
    {
        var token = TestContext.Current.CancellationToken;
        using var sparse = new QdrantSparseVectorStore("localhost", _port, "sparse-collection", vectorDimensions: 3);
        await sparse.InitializeAsync(token);
        var legacy = LegacyPoint(Guid.NewGuid(), "doc-s", 0, "sparse text", null);
        legacy.Vectors = new Dictionary<string, Vector>(StringComparer.Ordinal)
        {
            [""] = new[] { 1f, 0f, 0f },
            [QdrantSparseVectorStore.SparseVectorName] = (new[] { 0.5f }, new uint[] { 42 }),
        };
        await _raw.UpsertAsync("sparse-collection", [legacy], cancellationToken: token);

        var result = await sparse.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: 1, DuplicatesRemoved: 0), result);
        var hit = Assert.Single(await sparse.SearchSparseAsync(
            new Models.SparseVector { Indices = new[] { 42 }, Values = new[] { 0.5f } }, new SearchOptions { TopK = 5 }, token));
        Assert.Equal("sparse text", hit.Chunk.Text);
        Assert.Single(await sparse.SearchAsync(new[] { 1f, 0f, 0f }, new SearchOptions { TopK = 5 }, token));
        Assert.Single(await _raw.RetrieveAsync(
            "sparse-collection", QdrantVectorStore.DeterministicPointId("doc-s", 0), cancellationToken: token));
    }

    [Fact]
    public async Task MigrationReadsAPageLargerThanGrpcsDefaultReceiveLimit()
    {
        // 256 points of 4096 dimensions are 4 MiB of vector data plus payload, over the 4 MB
        // default of a plain gRPC channel. The Qdrant client's channel reads it; this pins that,
        // so a client upgrade that brings the default back fails here, not in a user's migration.
        var token = TestContext.Current.CancellationToken;
        const int dimensions = 4096;
        const int count = 300;
        using var wide = new QdrantVectorStore("localhost", _port, "wide-collection", vectorDimensions: dimensions);
        await wide.InitializeAsync(token);
        var legacy = Enumerable.Range(0, count)
            .Select(i => LegacyPoint(Guid.NewGuid(), "doc-wide", i, $"chunk {i}", Enumerable.Repeat(1f + i, dimensions).ToArray()))
            .ToList();
        foreach (var batch in legacy.Chunk(50))
            await _raw.UpsertAsync("wide-collection", batch, cancellationToken: token);

        // One response of a full page, as the migration requests it, is over 4 MiB and arrives whole.
        var page = await _raw.ScrollAsync(
            "wide-collection", limit: 256, payloadSelector: true, vectorsSelector: true, cancellationToken: token);
        Assert.Equal(256, page.Result.Count);
        Assert.True(page.CalculateSize() > 4 * 1024 * 1024, $"page was {page.CalculateSize()} bytes");

        var result = await wide.MigratePointIdsAsync(token);

        Assert.Equal(new QdrantPointIdMigrationResult(Moved: count, DuplicatesRemoved: 0), result);
        Assert.Equal((ulong)count, await _raw.CountAsync("wide-collection", exact: true, cancellationToken: token));
        var moved = Assert.Single(await _raw.RetrieveAsync(
            "wide-collection", QdrantVectorStore.DeterministicPointId("doc-wide", 7), withVectors: true, cancellationToken: token));
        Assert.Equal(dimensions, moved.Vectors.Vector.GetDenseVector()!.Data.Count);
    }

    /// <summary>Writes a chunk the way versions before #1196 did: a random point id.</summary>
    private async Task<Guid> StoreLegacyAsync(
        string documentId, int chunkIndex, string text, float[] vector, CancellationToken token,
        params (string Key, string Value)[] metadata)
    {
        var id = Guid.NewGuid();
        await _raw.UpsertAsync(CollectionName, [LegacyPoint(id, documentId, chunkIndex, text, vector, metadata)],
            cancellationToken: token);
        return id;
    }

    private static PointStruct LegacyPoint(
        Guid id, string documentId, int chunkIndex, string text, float[]? vector,
        params (string Key, string Value)[] metadata)
    {
        var serialized = System.Text.Json.JsonSerializer.Serialize(
            metadata.ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal));
        var point = new PointStruct
        {
            Id = id,
            Payload =
            {
                ["text"] = text,
                ["document_id"] = documentId,
                ["chunk_index"] = chunkIndex,
                ["metadata"] = serialized,
            },
        };
        if (vector is not null)
            point.Vectors = vector;
        foreach (var (key, value) in metadata)
            point.Payload[$"meta_{key}"] = value;
        return point;
    }

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex, string text, float[] embedding) => new()
    {
        Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex },
        Embedding = embedding,
    };
}
