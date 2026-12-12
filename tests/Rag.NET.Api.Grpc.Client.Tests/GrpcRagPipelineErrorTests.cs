using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Api.Grpc.DependencyInjection;
using Rag.NET.Api.Grpc.Proto;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Xunit;
using ZeroAlloc.Results;

namespace Rag.NET.Api.Grpc.Client.Tests;

/// <summary>
/// A server error reaches the caller as the <see cref="RagError"/> that <c>IngestAsync</c> and
/// <c>RetrieveAsync</c> promise, not as an <see cref="RpcException"/> (#1260).
/// </summary>
public sealed class GrpcRagPipelineErrorTests : IAsyncLifetime
{
    private readonly IRagPipeline _pipeline = Substitute.For<IRagPipeline>();
    private readonly TestServer _server;

    public GrpcRagPipelineErrorTests()
    {
#pragma warning disable ASPDEPR004 // WebHostBuilder deprecated — intentional for TestServer
#pragma warning disable ASPDEPR008 // TestServer(IWebHostBuilder) deprecated — intentional for minimal test setup
        var builder = new WebHostBuilder()
            .ConfigureKestrel(o => o.ConfigureEndpointDefaults(l => l.Protocols = HttpProtocols.Http2))
            .ConfigureServices(services =>
            {
                services.AddSingleton(_pipeline);
                services.AddRagNetGrpcApi(o => o.ApiKeys = ["test-key"]);
                services.AddRouting();
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapRagNetGrpcApi());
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

    private GrpcRagPipeline Client(string apiKey = "test-key")
    {
        var httpClient = _server.CreateClient();
        httpClient.DefaultRequestHeaders.Add("x-api-key", apiKey);
        var channel = GrpcChannel.ForAddress(httpClient.BaseAddress!, new GrpcChannelOptions { HttpClient = httpClient });
        return new GrpcRagPipeline(new RagService.RagServiceClient(channel));
    }

    private void IngestFails(RagError error) =>
        _pipeline.IngestAsync(
                Arg.Any<Stream>(), Arg.Any<DocumentMetadata>(),
                Arg.Any<IngestionOptions?>(), Arg.Any<IProgress<IngestionProgress>?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<IngestionResult, RagError>.Failure(error)));

    private void RetrieveFails(RagError error) =>
        _pipeline.RetrieveAsync(Arg.Any<string>(), Arg.Any<RetrievalOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<IReadOnlyList<SearchResult>, RagError>.Failure(error)));

    private static Task<Result<IngestionResult, RagError>> Ingest(GrpcRagPipeline client)
    {
        var stream = new MemoryStream("content"u8.ToArray());
        var metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "a.txt" };
        return client.IngestAsync(stream, metadata, cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task IngestAsync_ReturnsValidationFailed_WithEachFailure_OnInvalidArgument()
    {
        IngestFails(new RagError.ValidationFailed(
        [
            new ValidationFailure("MaxLlmCalls", "Needs UseCallBudgets."),
            new ValidationFailure("Tags[\"ü\"]", "Line one.\nLine two."),
        ]));

        var result = await Ingest(Client());

        Assert.False(result.IsSuccess);
        var failed = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Equal(
            [new ValidationFailure("MaxLlmCalls", "Needs UseCallBudgets."), new ValidationFailure("Tags[\"ü\"]", "Line one.\nLine two.")],
            failed.Failures);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsCallRefused_WithTheServersMessage_OnResourceExhausted()
    {
        RetrieveFails(new RagError.CallRefused(new CallRefusedException("Budget spent.")));

        var result = await Client().RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var refused = Assert.IsType<RagError.CallRefused>(result.Error);
        Assert.Contains("Budget spent.", refused.Inner.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IngestAsync_ReturnsHttpFailed_400_OnInvalidArgumentWithoutFailures()
    {
        IngestFails(new RagError.NoParserFound("application/x-unknown"));

        var result = await Ingest(Client());

        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Contains("application/x-unknown", failed.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsHttpFailed_500_OnInternal()
    {
        RetrieveFails(new RagError.StorageFailed(new InvalidOperationException("disk gone")));

        var result = await Client().RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Contains("disk gone", failed.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsHttpFailed_401_OnUnauthenticated()
    {
        var result = await Client(apiKey: "wrong").RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, Assert.IsType<RagError.HttpFailed>(result.Error).StatusCode);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsTransportFailed_WhenTheServerCannotBeReached()
    {
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new ThrowingHandler(new HttpRequestException("Connection refused")),
        });
        var client = new GrpcRagPipeline(new RagService.RagServiceClient(channel));

        var result = await client.RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var transport = Assert.IsType<RagError.TransportFailed>(result.Error);
        // grpc-dotnet reports a send that failed on the client as Internal, the cause in DebugException.
        Assert.IsType<HttpRequestException>(Assert.IsType<RpcException>(transport.Inner).Status.DebugException);
    }

    [Fact]
    public async Task RetrieveAsync_Throws_WhenTheCallerCancels()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var ex = await Record.ExceptionAsync(() => Client().RetrieveAsync("q", cancellationToken: cts.Token));

        Assert.True(
            ex is OperationCanceledException || ex is RpcException { StatusCode: StatusCode.Cancelled },
            $"Expected cancellation to propagate, got {ex?.GetType().Name ?? "no exception"}.");
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
