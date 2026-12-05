using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Qdrant.Client;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Xunit;
using static Rag.NET.Qdrant.Tests.QdrantMetadataCountTests;

namespace Rag.NET.Qdrant.Tests;

/// <summary>
/// <see cref="QdrantVectorStore"/>'s in-place metadata write (#1162), against a real Qdrant,
/// because the work is keeping the serialized <c>metadata</c> field and the typed
/// <c>meta_*</c> copy in step.
/// </summary>
public class QdrantMetadataWriteTests : IAsyncLifetime
{
    private readonly IContainer _qdrant = new ContainerBuilder(ContainerImages.For("qdrant/qdrant"))
        .WithPortBinding(6334, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Qdrant gRPC listening on 6334"))
        .Build();

    private const string CollectionName = "write-collection";

    private QdrantVectorStore _sut = null!;
    private int _port;

    public async ValueTask InitializeAsync()
    {
        await _qdrant.StartAsync(TestContext.Current.CancellationToken);
        _port = _qdrant.GetMappedPublicPort(6334);
        _sut = new QdrantVectorStore("localhost", _port, CollectionName, vectorDimensions: 3);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _qdrant.DisposeAsync();
    }

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private async Task<Dictionary<string, string?>> RolesByChunk(CancellationToken ct)
    {
        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 100 }, ct);
        return results.ToDictionary(
            r => $"{r.Chunk.DocumentId.Value}/{r.Chunk.ChunkIndex}",
            r => r.Chunk.Metadata.TryGetValue("allowed_roles", out var v) ? v.ToString() : null,
            StringComparer.Ordinal);
    }

    [Fact]
    public async Task SetChunkMetadata_FillsOnlyChunksWithoutTheKey_AndKeepsOtherMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source", "wiki")), Chunk("a", 1, ("allowed_roles", "sales"))], ct);

        IChunkMetadataWritable writable = _sut;

        Assert.True(writable.SupportsMetadataWrite);
        Assert.Equal(1L, await writable.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 100 }, ct);
        var a0 = Assert.Single(results, r => r.Chunk.ChunkIndex == 0).Chunk;
        Assert.Equal("hr", a0.Metadata["allowed_roles"].ToString());
        Assert.Equal("wiki", a0.Metadata["source"].ToString());
        Assert.Equal("sales", (await RolesByChunk(ct))["a/1"]);
    }

    [Fact]
    public async Task SetChunkMetadata_WritesTheFilterableCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0), Chunk("b", 0, ("allowed_roles", "sales"))], ct);

        await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        var filtered = await _sut.SearchAsync(
            new float[] { 1f, 0f, 0f },
            new SearchOptions { TopK = 100, MetadataFilter = Filter("allowed_roles", "hr") },
            ct);
        var hit = Assert.Single(filtered);
        Assert.Equal("a", hit.Chunk.DocumentId.Value);
        Assert.Equal(0L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_WithOverwrite_ReplacesADifferentValueButNotAnEqualOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
            [Chunk("a", 0, ("allowed_roles", "sales")), Chunk("a", 1, ("allowed_roles", "hr")), Chunk("b", 0)], ct);

        Assert.Equal(2L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
        Assert.All((await RolesByChunk(ct)).Values, v => Assert.Equal("hr", v));
    }

    [Fact]
    public async Task SetChunkMetadata_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("provider_id", "wiki")), Chunk("b", 0, ("provider_id", "mail"))], ct);

        Assert.Equal(1L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), false, ct));

        var roles = await RolesByChunk(ct);
        Assert.Equal("hr", roles["a/0"]);
        Assert.Null(roles["b/0"]);
    }

    [Fact]
    public async Task SetChunkMetadata_ChangesMoreChunksThanOneScrollPage()
    {
        var ct = TestContext.Current.CancellationToken;
        var chunks = Enumerable.Range(0, 600).Select(i => Chunk("a", i)).ToArray();
        await _sut.StoreAsync(chunks, ct);

        Assert.Equal(600L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct));
        Assert.Equal(0L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_WithADottedKey_LeavesAnExistingValue()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source.store", "wiki")), Chunk("b", 0)], ct);

        Assert.Equal(1L, await _sut.CountChunksToSetAsync("source.store", "mail", null, overwrite: false, ct));
        Assert.Equal(1L, await _sut.SetChunkMetadataAsync("source.store", "mail", null, overwrite: false, ct));

        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 100 }, ct);
        Assert.Equal("wiki", Assert.Single(results, r => string.Equals(r.Chunk.DocumentId.Value, "a", StringComparison.Ordinal)).Chunk.Metadata["source.store"].ToString());
        Assert.Equal("mail", Assert.Single(results, r => string.Equals(r.Chunk.DocumentId.Value, "b", StringComparison.Ordinal)).Chunk.Metadata["source.store"].ToString());
        Assert.Equal(1L, await _sut.CountChunksToSetAsync("source.store", "mail", null, overwrite: true, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_KeepsMetadataWrittenBetweenItsReadAndItsWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source", "old"))], ct);
        using var client = new QdrantClient("localhost", _port);

        _sut.MetadataPageReadForTesting = async token =>
        {
            _sut.MetadataPageReadForTesting = null;
            // What a concurrent re-store of the chunk with source=new leaves behind.
            var points = await client.ScrollAsync(CollectionName, limit: 10, cancellationToken: token);
            var point = Assert.Single(points.Result);
            var id = point.Id;
            var restored = point.Payload["metadata"].StringValue.Replace("\"old\"", "\"new\"", StringComparison.Ordinal);
            Assert.False(string.Equals(point.Payload["metadata"].StringValue, restored, StringComparison.Ordinal));
            await client.SetPayloadAsync(
                CollectionName,
                new Dictionary<string, global::Qdrant.Client.Grpc.Value>(StringComparer.Ordinal)
                {
                    ["metadata"] = restored,
                    ["meta_source"] = "new",
                },
                id.Uuid is { Length: > 0 } uuid ? Guid.Parse(uuid) : throw new InvalidOperationException("expected a GUID id"),
                cancellationToken: token);
        };

        Assert.Equal(1L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        var chunk = Assert.Single(await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 10 }, ct)).Chunk;
        Assert.Equal("new", chunk.Metadata["source"].ToString());
        Assert.Equal("hr", chunk.Metadata["allowed_roles"].ToString());
    }

    [Fact]
    public async Task SetChunkMetadata_OverlappingWritesOfTwoKeys_KeepBoth()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0), Chunk("a", 1)], ct);

        _sut.MetadataPageReadForTesting = async token =>
        {
            _sut.MetadataPageReadForTesting = null;
            Assert.Equal(2L, await _sut.SetChunkMetadataAsync("trust_level", "internal", null, overwrite: false, token));
        };

        Assert.Equal(2L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal(2, results.Count);
        Assert.All(results, r =>
        {
            Assert.Equal("hr", r.Chunk.Metadata["allowed_roles"].ToString());
            Assert.Equal("internal", r.Chunk.Metadata["trust_level"].ToString());
        });
        Assert.Equal(0L, await _sut.CountChunksMissingKeyAsync("trust_level", null, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_CountsAPointAnotherWriteChangedAfterItsUpdate()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0), Chunk("a", 1)], ct);

        _sut.MetadataPageWrittenForTesting = async token =>
        {
            _sut.MetadataPageWrittenForTesting = null;
            Assert.Equal(2L, await _sut.SetChunkMetadataAsync("trust_level", "internal", null, overwrite: false, token));
        };

        Assert.Equal(2L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        var results = await _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 10 }, ct);
        Assert.All(results, r =>
        {
            Assert.Equal("hr", r.Chunk.Metadata["allowed_roles"].ToString());
            Assert.Equal("internal", r.Chunk.Metadata["trust_level"].ToString());
        });
    }

    [Fact]
    public async Task SetChunkMetadata_WhenEveryPassLosesToAConcurrentWrite_ThrowsAfterFivePasses()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source", "0"))], ct);
        using var client = new QdrantClient("localhost", _port);
        var passes = 0;

        _sut.MetadataPageReadForTesting = async token =>
        {
            passes++;
            var point = Assert.Single((await client.ScrollAsync(CollectionName, limit: 10, cancellationToken: token)).Result);
            var changed = point.Payload["metadata"].StringValue.Replace(
                $"\"{passes - 1}\"", $"\"{passes}\"", StringComparison.Ordinal);
            await client.SetPayloadAsync(
                CollectionName,
                new Dictionary<string, global::Qdrant.Client.Grpc.Value>(StringComparer.Ordinal) { ["metadata"] = changed },
                Guid.Parse(point.Id.Uuid),
                cancellationToken: token);
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains("concurrent writes", ex.Message, StringComparison.Ordinal);
        Assert.Equal(5, passes);
        Assert.Equal(1L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Theory]
    [InlineData("a\"b")]
    [InlineData("a\\b")]
    public async Task KeysAQdrantPathCannotQuote_AreRejected(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0)], ct);
        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { [key] = "x" };

        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.SetChunkMetadataAsync(key, "hr", null, overwrite: false, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.CountChunksToSetAsync(key, "hr", null, overwrite: false, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.CountChunksMissingKeyAsync(key, null, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.SearchAsync(new float[] { 1f, 0f, 0f }, new SearchOptions { TopK = 1, MetadataFilter = filter }, ct));
    }

    [Fact]
    public async Task KeysAQdrantPathCannotQuote_AreRejectedBeforeTheCollectionExists()
    {
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.SetChunkMetadataAsync("a\"b", "hr", null, overwrite: false, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.CountChunksToSetAsync("a\"b", "hr", null, overwrite: false, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _sut.CountChunksMissingKeyAsync("a\"b", null, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_CountsAPointOnceAcrossPasses()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("a", 0, ("source", "x")), Chunk("b", 0, ("source", "x"))], ct);
        using var client = new QdrantClient("localhost", _port);

        async Task<global::Qdrant.Client.Grpc.RetrievedPoint> PointOf(string documentId, CancellationToken token) =>
            Assert.Single((await client.ScrollAsync(CollectionName, limit: 10, cancellationToken: token)).Result,
                p => string.Equals(p.Payload["document_id"].StringValue, documentId, StringComparison.Ordinal));

        async Task ReplaceMetadata(global::Qdrant.Client.Grpc.RetrievedPoint point, string from, string to, CancellationToken token)
        {
            var metadata = point.Payload["metadata"].StringValue;
            var replaced = metadata.Replace(from, to, StringComparison.Ordinal);
            Assert.False(string.Equals(metadata, replaced, StringComparison.Ordinal));
            await client.SetPayloadAsync(
                CollectionName,
                new Dictionary<string, global::Qdrant.Client.Grpc.Value>(StringComparer.Ordinal) { ["metadata"] = replaced },
                Guid.Parse(point.Id.Uuid),
                cancellationToken: token);
        }

        // Pass one: b changes an unrelated key before its update, so only a applies.
        _sut.MetadataPageReadForTesting = async token =>
        {
            _sut.MetadataPageReadForTesting = null;
            await ReplaceMetadata(await PointOf("b", token), "\"x\"", "\"y\"", token);
        };

        // After pass one counted a, a's tag is changed to another value, so pass two selects and
        // applies a again.
        _sut.MetadataPassWrittenForTesting = async token =>
        {
            _sut.MetadataPassWrittenForTesting = null;
            var a = await PointOf("a", token);
            await ReplaceMetadata(a, "\"hr\"", "\"sales\"", token);
            await client.SetPayloadAsync(
                CollectionName,
                new Dictionary<string, global::Qdrant.Client.Grpc.Value>(StringComparer.Ordinal) { ["meta_allowed_roles"] = "sales" },
                Guid.Parse(a.Id.Uuid),
                cancellationToken: token);
        };

        Assert.Equal(2L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
        Assert.Equal(0L, await _sut.CountChunksToSetAsync("allowed_roles", "hr", null, overwrite: true, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountChunksToSet_MatchesWhatTheWriteThenChanges_AndChangesNothing(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
        [
            Chunk("a", 0, ("provider_id", "wiki")),
            Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")),
            Chunk("a", 2, ("provider_id", "wiki"), ("allowed_roles", "hr")),
            Chunk("b", 0, ("provider_id", "mail")),
        ], ct);
        var filter = Filter("provider_id", "wiki");

        var predicted = await _sut.CountChunksToSetAsync("allowed_roles", "hr", filter, overwrite, ct);

        Assert.Equal(overwrite ? 2L : 1L, predicted);
        Assert.Equal(2L, await _sut.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(predicted, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", filter, overwrite, ct));
        Assert.Equal(0L, await _sut.CountChunksToSetAsync("allowed_roles", "hr", filter, overwrite, ct));
    }

    [Fact]
    public async Task CountAndSet_BeforeTheCollectionExists_AreZeroAndCreateNothing()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(0L, await _sut.CountChunksToSetAsync("allowed_roles", "hr", null, false, ct));
        Assert.Equal(0L, await _sut.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct));

        using var client = new QdrantClient("localhost", _port);
        Assert.False(await client.CollectionExistsAsync(CollectionName, ct));
    }
}
