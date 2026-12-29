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

    /// <remarks>
    /// Auto-schema would tokenize the property by word, and two model identities that share words
    /// would then match each other's filter (#1104).
    /// </remarks>
    [Fact]
    public async Task ANewClass_DeclaresTheEmbeddingModelAsOneToken()
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: false);
        using var sut = CreateStore(http);

        await sut.StoreAsync([Stamped()], TestContext.Current.CancellationToken);

        Assert.Contains(requests, r => r.StartsWith("POST /v1/schema ", StringComparison.Ordinal) && r.Contains(ModelProperty, StringComparison.Ordinal));
        Assert.DoesNotContain(requests, r => r.StartsWith("POST /v1/schema/Docs/properties", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExistingClass_GainsTheEmbeddingModelBeforeTheFirstStampedWrite_Once()
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true);
        using var sut = CreateStore(http);

        await sut.StoreAsync([Chunk()], TestContext.Current.CancellationToken);
        Assert.DoesNotContain(requests, IsAddProperty);

        await sut.StoreAsync([Stamped()], TestContext.Current.CancellationToken);
        await sut.StoreAsync([Stamped()], TestContext.Current.CancellationToken);

        var added = Assert.Single(requests, IsAddProperty);
        Assert.Contains(ModelProperty, added, StringComparison.Ordinal);
        Assert.Equal(1, requests.Take(requests.IndexOf(added)).Count(IsBatch));
    }

    /// <remarks>Another host can add the property between this store's read and its own request.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedProperty_IsFineOnlyWhenTheClassHasItByThen(bool addedByAnother)
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true, refuseProperty: true, presentAfterRefusal: addedByAnother);
        using var sut = CreateStore(http);

        var write = sut.StoreAsync([Stamped()], TestContext.Current.CancellationToken);

        if (addedByAnother)
        {
            await write;
            Assert.Contains(requests, IsBatch);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => write);
            Assert.Contains("meta_embedding_model", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(requests, IsBatch);
        }
    }

    [Fact]
    public async Task AClassThatAlreadyHasTheProperty_IsNotChanged()
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true, present: true);
        using var sut = CreateStore(http);

        await sut.StoreAsync([Stamped()], TestContext.Current.CancellationToken);

        Assert.DoesNotContain(requests, IsAddProperty);
        Assert.Contains(requests, IsBatch);
    }

    /// <remarks>
    /// A host's own metadata can have made the property by auto-schema, tokenized by word, before
    /// Rag.NET used the key. A filter on one model then also matches another that shares its words.
    /// </remarks>
    [Theory]
    [InlineData("""{"name":"meta_embedding_model","dataType":["text"],"tokenization":"word"}""", false)]
    [InlineData("""{"name":"meta_embedding_model","dataType":["text"],"tokenization":"word"}""", true)]
    [InlineData("""{"name":"meta_embedding_model","dataType":["number"]}""", false)]
    public async Task AFilterOnTheModel_IsRefused_WhenThePropertyDoesNotCompareTheWholeValue(string property, bool hybrid)
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true, present: true, property: property);
        using var sut = CreateStore(http);

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => SearchAsync(sut, hybrid, "embedding_model"));

        Assert.Contains("meta_embedding_model", error.Message, StringComparison.Ordinal);
        Assert.Contains("recreate the class", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(requests, IsSearch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilterOnTheModel_MatchesNothing_WhileNoChunkNamesOne(bool hybrid)
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true);
        using var sut = CreateStore(http);

        Assert.Empty(await SearchAsync(sut, hybrid, "embedding_model"));

        Assert.DoesNotContain(requests, IsSearch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilterOnTheModel_ReadsTheSchemaOnce_WhenThePropertyIsExact(bool hybrid)
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true, present: true);
        using var sut = CreateStore(http);
        await sut.InitializeAsync(TestContext.Current.CancellationToken);
        requests.Clear();

        _ = await SearchAsync(sut, hybrid, "embedding_model");
        _ = await SearchAsync(sut, hybrid, "embedding_model");

        Assert.Single(requests, r => r.StartsWith("GET /v1/schema/Docs", StringComparison.Ordinal));
        Assert.Equal(2, requests.Count(IsSearch));
    }

    [Fact]
    public async Task AFilterOnAnotherKey_DoesNotReadTheSchema()
    {
        var requests = new List<string>();
        using var http = Schema(requests, exists: true);
        using var sut = CreateStore(http);
        await sut.InitializeAsync(TestContext.Current.CancellationToken);
        requests.Clear();

        _ = await SearchAsync(sut, hybrid: false, "tenant");

        Assert.True(IsSearch(Assert.Single(requests)));
    }

    private static Task<IReadOnlyList<SearchResult>> SearchAsync(WeaviateVectorStore sut, bool hybrid, string key)
    {
        var options = new SearchOptions
        {
            MetadataFilter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { [key] = "provider/model-a" },
        };
        var ct = TestContext.Current.CancellationToken;
        return hybrid
            ? sut.HybridSearchAsync("text", new float[] { 1f }, options, ct)
            : sut.SearchAsync(new float[] { 1f }, options, ct);
    }

    private static bool IsSearch(string request) => request.StartsWith("POST /v1/graphql ", StringComparison.Ordinal);

    private const string ModelProperty = """{"name":"meta_embedding_model","dataType":["text"],"tokenization":"field"}""";

    private static bool IsAddProperty(string request) =>
        request.StartsWith("POST /v1/schema/Docs/properties ", StringComparison.Ordinal);

    private static bool IsBatch(string request) => request.StartsWith("POST /v1/batch/objects ", StringComparison.Ordinal);

    private static EmbeddedChunk Stamped()
    {
        var chunk = Chunk();
        chunk.Chunk.Metadata["embedding_model"] = "provider/model-a";
        return chunk;
    }

    /// <summary>A server that keeps "METHOD path body" per request and knows one class.</summary>
    private static HttpClient Schema(
        List<string> requests, bool exists, bool present = false, bool refuseProperty = false, bool presentAfterRefusal = false,
        string property = ModelProperty)
    {
        return RestStubHandler.Client(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            requests.Add($"{request.Method} {path} {body}");
            if (path.EndsWith("/batch/objects", StringComparison.Ordinal))
                return RestStubHandler.Json("[]");
            if (path.EndsWith("/graphql", StringComparison.Ordinal))
                return RestStubHandler.Json("""{"data":{"Get":{"Docs":[]}}}""");
            if (path.EndsWith("/properties", StringComparison.Ordinal))
            {
                present = refuseProperty ? presentAfterRefusal : true;
                return refuseProperty
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
                    : RestStubHandler.Json(ModelProperty);
            }

            if (request.Method == HttpMethod.Get && !exists)
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            return RestStubHandler.Json(present ? $$"""{"class":"Docs","properties":[{{property}}]}""" : """{"class":"Docs"}""");
        });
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
