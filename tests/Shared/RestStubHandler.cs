namespace Rag.NET.Testing;

/// <summary>
/// Answers every request with a delegate, so a test can drive a connector's real generated
/// ZeroAlloc.Rest client without a server. Linked into the connector test projects.
/// </summary>
/// <param name="respond">Answers one request.</param>
internal sealed class RestStubHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);

    /// <summary>A client whose requests <paramref name="respond"/> answers.</summary>
    /// <param name="respond">Answers one request.</param>
    /// <returns>The client.</returns>
    public static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
        new(new RestStubHandler(respond)) { BaseAddress = new Uri("https://example.com") };

    /// <summary>A 200 response with a JSON body.</summary>
    /// <param name="body">The body.</param>
    /// <returns>The response.</returns>
    public static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
    };
}
