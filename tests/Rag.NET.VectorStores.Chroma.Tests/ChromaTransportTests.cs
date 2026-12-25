using System.Text.Json;
using Rag.NET.Chroma;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Xunit;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.VectorStores.Chroma.Tests;

/// <summary>
/// What the store sends and throws through its real generated client, without a container: the
/// object-typed dictionaries are serialized by runtime type, and a failure without a response is
/// thrown as it is (#1298).
/// </summary>
public sealed class ChromaTransportTests
{
    private static ChromaVectorStore CreateStore(HttpClient http) => new(
        new ChromaApiClient(http, new SystemTextJsonSerializer(ChromaJsonContext.Default.Options)),
        new ChromaOptions { Endpoint = new Uri("https://example.com"), CollectionName = "docs" });

    [Fact]
    public async Task RefusedConnection_ThrowsTheOriginalException()
    {
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused");
        using var http = RestStubHandler.Client((_, _) => throw refused);
        using var sut = CreateStore(http);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.InitializeAsync(TestContext.Current.CancellationToken));

        Assert.Same(refused, thrown);
    }

    [Fact]
    public async Task UnreadableSuccessBody_ThrowsTheJsonException()
    {
        using var http = RestStubHandler.Client((_, _) => Task.FromResult(RestStubHandler.Json("<html>")));
        using var sut = CreateStore(http);

        await Assert.ThrowsAnyAsync<JsonException>(
            () => sut.CollectionExistsAsync("Docs", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StoreAsync_WritesEveryMetadataKind_WithItsNativeType()
    {
        var bodies = new List<string>();
        using var http = Recording(bodies);
        using var sut = CreateStore(http);

        await sut.StoreAsync([Chunk()], TestContext.Current.CancellationToken);

        using var upsert = JsonDocument.Parse(bodies[^1]);
        var metadata = upsert.RootElement.GetProperty("metadatas")[0];
        Assert.Equal("a", metadata.GetProperty("text").GetString());
        Assert.Equal(1.5, metadata.GetProperty("number").GetDouble());
        Assert.True(metadata.GetProperty("flag").GetBoolean());
        Assert.Equal(JsonValueKind.String, metadata.GetProperty("date").ValueKind);
        Assert.Equal(3, metadata.GetProperty("chunk_index").GetInt32());
    }

    [Fact]
    public async Task SearchAsync_WritesAComposedFilter()
    {
        var bodies = new List<string>();
        using var http = Recording(bodies);
        using var sut = CreateStore(http);

        await sut.SearchAsync(
            new float[] { 1f },
            new SearchOptions
            {
                MetadataFilter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
                {
                    ["number"] = 1.5,
                    ["flag"] = true,
                },
            },
            TestContext.Current.CancellationToken);

        using var query = JsonDocument.Parse(bodies[^1]);
        Assert.Equal(
            """{"$and":[{"number":{"$eq":1.5}},{"flag":{"$eq":true}}]}""",
            query.RootElement.GetProperty("where").GetRawText());
    }

    [Fact]
    public async Task DeleteByDocumentIdAsync_WritesAChunkIndexRange()
    {
        var bodies = new List<string>();
        using var http = Recording(bodies);
        using var sut = CreateStore(http);

        await sut.DeleteByDocumentIdAsync("d", 1, 2, TestContext.Current.CancellationToken);

        using var delete = JsonDocument.Parse(bodies[^1]);
        Assert.Equal(
            """{"$and":[{"document_id":{"$eq":"d"}},{"chunk_index":{"$gte":1}},{"chunk_index":{"$lte":2}}]}""",
            delete.RootElement.GetProperty("where").GetRawText());
    }

    private static EmbeddedChunk Chunk() => new()
    {
        Chunk = new TextChunk
        {
            Text = "t",
            DocumentId = new DocumentId("d"),
            ChunkIndex = 3,
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
            {
                ["text"] = "a",
                ["number"] = 1.5,
                ["flag"] = true,
                ["date"] = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            },
        },
        Embedding = new float[] { 1f },
    };

    /// <summary>A client that keeps every request body and answers as an empty server would.</summary>
    private static HttpClient Recording(List<string> bodies) => RestStubHandler.Client(async (request, ct) =>
    {
        if (request.Content is not null)
            bodies.Add(await request.Content.ReadAsStringAsync(ct));
        return RestStubHandler.Json(
            request.RequestUri!.AbsolutePath.EndsWith("/collections", StringComparison.Ordinal)
                || request.Method == HttpMethod.Get
                ? """{"id":"c1","name":"docs"}"""
                : "{}");
    });
}
