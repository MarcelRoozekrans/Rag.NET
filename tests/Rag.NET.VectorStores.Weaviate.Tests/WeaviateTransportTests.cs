using System.Text.Json;
using Rag.NET.Weaviate;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Testing;
using Xunit;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.VectorStores.Weaviate.Tests;

/// <summary>
/// What the store sends and throws through its real generated client, without a container: the
/// object-typed dictionaries are serialized by runtime type, and a failure without a response is
/// thrown as it is (#1298).
/// </summary>
public sealed class WeaviateTransportTests
{
    private static WeaviateVectorStore CreateStore(HttpClient http) => new(
        new WeaviateApiClient(http, new SystemTextJsonSerializer(WeaviateJsonContext.Default.Options)),
        new WeaviateOptions { Endpoint = new Uri("https://example.com"), ClassName = "Docs" });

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

        using var batch = JsonDocument.Parse(bodies[^1]);
        var properties = batch.RootElement.GetProperty("objects")[0].GetProperty("properties");
        Assert.Equal("a", properties.GetProperty("meta_text").GetString());
        Assert.Equal(1.5, properties.GetProperty("meta_number").GetDouble());
        Assert.True(properties.GetProperty("meta_flag").GetBoolean());
        Assert.Equal(JsonValueKind.String, properties.GetProperty("meta_date").ValueKind);
        Assert.Equal(3, properties.GetProperty("chunk_index").GetInt32());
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
            request.RequestUri!.AbsolutePath.EndsWith("/batch/objects", StringComparison.Ordinal)
                ? "[]"
                : """{"class":"Docs"}""");
    });
}
