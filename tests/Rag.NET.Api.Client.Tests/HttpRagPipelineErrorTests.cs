using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Api.DependencyInjection;
using Rag.NET.Mediator;
using Rag.NET.Mediator.Requests;
using Rag.NET.Models;
using Xunit;
using ZeroAlloc.Results;

namespace Rag.NET.Api.Client.Tests;

/// <summary>
/// A server error reaches the caller as the <see cref="RagError"/> that <c>IngestAsync</c> and
/// <c>RetrieveAsync</c> promise, not as an <see cref="HttpRequestException"/> (#1260).
/// </summary>
public sealed class HttpRagPipelineErrorTests : IAsyncLifetime
{
    private readonly IRagMediator _mediator = Substitute.For<IRagMediator>();
    private readonly TestServer _server;

    public HttpRagPipelineErrorTests()
    {
#pragma warning disable ASPDEPR004 // WebHostBuilder is deprecated — intentional for TestServer usage
#pragma warning disable ASPDEPR008 // TestServer(IWebHostBuilder) is deprecated — intentional for minimal test setup
        var builder = new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton(Substitute.For<IRagPipeline>());
                services.AddSingleton(_mediator);
                services.AddRagNetApi(o => o.ApiKeys = ["test-key"]);
                services.AddRouting();
            })
            .Configure(app =>
            {
                app.UseRagNetApiAuthentication();
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapRagNetApi());
            });
        _server = new TestServer(builder);
#pragma warning restore ASPDEPR008
#pragma warning restore ASPDEPR004
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _server.Dispose();
        return ValueTask.CompletedTask;
    }

    private HttpRagPipeline Client(string apiKey = "test-key")
    {
        var httpClient = _server.CreateClient();
        httpClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return new HttpRagPipeline(httpClient);
    }

    private void IngestFails(RagError error)
    {
        _mediator.Send(Arg.Any<IngestCommand>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Result<IngestionResult, RagError>>(
                Result<IngestionResult, RagError>.Failure(error)));
    }

    private void RetrieveFails(RagError error)
    {
        _mediator.Send(Arg.Any<RetrieveQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Result<IReadOnlyList<SearchResult>, RagError>>(
                Result<IReadOnlyList<SearchResult>, RagError>.Failure(error)));
    }

    private static Task<Result<IngestionResult, RagError>> Ingest(HttpRagPipeline client)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("content"));
        var metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "a.txt" };
        return client.IngestAsync(stream, metadata, cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task IngestAsync_ReturnsValidationFailed_WithEachFailure_On422()
    {
        IngestFails(new RagError.ValidationFailed(
        [
            new ValidationFailure("MaxLlmCalls", "Needs UseCallBudgets."),
            new ValidationFailure("ChunkSize", "Must be positive."),
        ]));

        var result = await Ingest(Client());

        Assert.False(result.IsSuccess);
        var failed = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Equal(
            [new ValidationFailure("MaxLlmCalls", "Needs UseCallBudgets."), new ValidationFailure("ChunkSize", "Must be positive.")],
            failed.Failures);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsCallRefused_WithTheServersMessage_On429()
    {
        RetrieveFails(new RagError.CallRefused(new CallRefusedException("Budget spent.")));

        var result = await Client().RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var refused = Assert.IsType<RagError.CallRefused>(result.Error);
        Assert.Contains("Budget spent.", refused.Inner.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IngestAsync_ReturnsHttpFailed_WithStatusAndBody_On400()
    {
        IngestFails(new RagError.NoParserFound("application/x-unknown"));

        var result = await Ingest(Client());

        Assert.False(result.IsSuccess);
        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Contains("application/x-unknown", failed.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsHttpFailed_On500()
    {
        RetrieveFails(new RagError.StorageFailed(new InvalidOperationException("disk gone")));

        var result = await Client().RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Contains("disk gone", failed.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsHttpFailed_On401()
    {
        var result = await Client(apiKey: "wrong").RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        Assert.Equal("/rag/retrieve", failed.RequestUri?.AbsolutePath);
    }

    [Fact]
    public async Task IngestAsync_ReturnsHttpFailed_WhenA422BodyIsNotTheValidationShape()
    {
        var client = new HttpRagPipeline(new HttpClient(new StubHandler(
            _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("not json") }))
        {
            BaseAddress = new Uri("http://localhost"),
        });

        var result = await Ingest(client);

        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.Equal("not json", failed.Content);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsTransportFailed_WhenNoResponseArrives()
    {
        var refused = new HttpRequestException("Connection refused");
        var client = new HttpRagPipeline(new HttpClient(new StubHandler(_ => throw refused))
        {
            BaseAddress = new Uri("http://localhost"),
        });

        var result = await client.RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(refused, Assert.IsType<RagError.TransportFailed>(result.Error).Inner);
    }

    [Fact]
    public async Task IngestAsync_ReturnsTransportFailed_WhenTheClientTimesOut()
    {
        var client = new HttpRagPipeline(new HttpClient(new StubHandler(_ => throw new TaskCanceledException("timed out")))
        {
            BaseAddress = new Uri("http://localhost"),
        });

        var result = await Ingest(client);

        Assert.IsType<TaskCanceledException>(Assert.IsType<RagError.TransportFailed>(result.Error).Inner);
    }

    [Fact]
    public async Task RetrieveAsync_Throws_WhenTheCallerCancels()
    {
        using var cts = new CancellationTokenSource();
        var client = new HttpRagPipeline(new HttpClient(new StubHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException("cancelled", null, cts.Token);
        }))
        {
            BaseAddress = new Uri("http://localhost"),
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RetrieveAsync("q", cancellationToken: cts.Token));
    }

    private static HttpRagPipeline Answering(HttpStatusCode status, string body) =>
        new(new HttpClient(new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) }))
        {
            BaseAddress = new Uri("http://localhost"),
        });

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"errors\":{}}")]
    [InlineData("{\"errors\":[1]}")]
    public async Task RetrieveAsync_ReturnsHttpFailed_WhenA422BodyHasNoFailureList(string body)
    {
        var result = await Answering(HttpStatusCode.UnprocessableEntity, body)
            .RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.Equal(body, failed.Content);
    }

    [Fact]
    public async Task RetrieveAsync_ReadsMissingFailureFieldsAsEmpty()
    {
        var result = await Answering(HttpStatusCode.UnprocessableEntity, "{\"errors\":[{\"propertyName\":7}]}")
            .RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var failed = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Equal([new ValidationFailure(string.Empty, string.Empty)], failed.Failures);
    }

    [Theory]
    [InlineData("Slow down.", "Slow down.")]
    [InlineData("", "The server refused the call.")]
    [InlineData("[]", "The server refused the call.")]
    [InlineData("{\"title\":\"x\"}", "The server refused the call.")]
    public async Task RetrieveAsync_ReturnsCallRefused_WhatEverThe429BodyHolds(string body, string message)
    {
        var result = await Answering(HttpStatusCode.TooManyRequests, body)
            .RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(message, Assert.IsType<RagError.CallRefused>(result.Error).Inner.Message);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsHttpFailed_NoContent_WhenASuccessBodyIsNull()
    {
        var result = await Answering(HttpStatusCode.OK, "null")
            .RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.NoContent, failed.StatusCode);
        Assert.Equal(new Uri("http://localhost/rag/retrieve"), failed.RequestUri);
    }

    /// <summary>
    /// RequestUri is the URL the client asked for, not where the response says it came from, so a
    /// redirect does not change which URL the error names, as in the web connectors (#1299).
    /// </summary>
    [Fact]
    public async Task RetrieveAsync_HttpFailedNamesTheRequestedUrl_NotTheResponsesOwn()
    {
        var client = new HttpRagPipeline(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("upstream"),
            RequestMessage = new HttpRequestMessage(HttpMethod.Post, "http://elsewhere.example/moved"),
        }))
        {
            BaseAddress = new Uri("http://localhost"),
        });

        var result = await client.RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("http://localhost/rag/retrieve"), Assert.IsType<RagError.HttpFailed>(result.Error).RequestUri);
    }

    [Fact]
    public async Task IngestAsync_ReturnsTransportFailed_WhenTheBodyStopsArriving()
    {
        var client = new HttpRagPipeline(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BrokenStream()),
        }))
        {
            BaseAddress = new Uri("http://localhost"),
        });

        var result = await Ingest(client);

        // The client buffers the response, so the broken read surfaces as an HttpRequestException.
        var inner = Assert.IsType<HttpRequestException>(Assert.IsType<RagError.TransportFailed>(result.Error).Inner);
        Assert.IsType<IOException>(inner.InnerException);
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("reset");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("reset"));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(new IOException("reset"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
