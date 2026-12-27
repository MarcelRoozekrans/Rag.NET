using System.Net;
using System.Text;
using Azure;
using Azure.Core.Pipeline;
using Azure.Search.Documents;
using Rag.NET.Models;
using Rag.NET.AzureAISearch;
using Xunit;

namespace Rag.NET.VectorStores.AzureAISearch.Tests;

/// <summary>
/// The service answers a batch it stored in part with 207 and a status per document, which the SDK
/// returns as a success unless told otherwise. No container: the simulator stores every document.
/// </summary>
public sealed class AzureAISearchPartialWriteTests
{
    /// <remarks>
    /// An ingest removes the chunks its new version no longer has after the write, so a write that
    /// lost a chunk has to fail before that (#1368).
    /// </remarks>
    [Fact]
    public async Task AWriteThatStoresOnlySomeChunks_Throws()
    {
        using var handler = new PartialWriteHandler();
        using var http = new HttpClient(handler);
        var options = new SearchClientOptions { Transport = new HttpClientTransport(http) };
        var store = new AzureAISearchVectorStore(
            new Uri("https://search.example.com"), "chunks", new AzureKeyCredential("key"), vectorDimensions: 1, options);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => store.StoreAsync(
            [
                new EmbeddedChunk
                {
                    Chunk = new TextChunk { Text = "text", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 },
                    Embedding = new float[] { 1f },
                },
            ],
            TestContext.Current.CancellationToken));

        Assert.Contains("rejected by the service", thrown.ToString(), StringComparison.Ordinal);
    }

    private sealed class PartialWriteHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                return Json(
                    HttpStatusCode.MultiStatus,
                    """{"value":[{"key":"k","status":false,"errorMessage":"rejected by the service","statusCode":422}]}""");
            }

            // Creating the index answers with its definition.
            return Json(
                HttpStatusCode.Created,
                request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
