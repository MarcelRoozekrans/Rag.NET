using System.Net;
using Grpc.Core;
using Grpc.Core.Interceptors;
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

    // A client whose every call fails with this status, as if the service had sent it.
    private GrpcRagPipeline FailingWith(StatusCode code, string detail = "detail", Metadata? trailers = null) =>
        Throwing(new RpcException(new Status(code, detail), trailers ?? []));

    private GrpcRagPipeline Throwing(Exception exception)
    {
        var httpClient = _server.CreateClient();
        var channel = GrpcChannel.ForAddress(httpClient.BaseAddress!, new GrpcChannelOptions { HttpClient = httpClient });
        var invoker = channel.Intercept(new ThrowingInterceptor(exception));
        return new GrpcRagPipeline(new RagService.RagServiceClient(invoker));
    }

    // With ThrowOperationCanceledOnCancellation set, a passed deadline throws this, not an RpcException.
    [Fact]
    public async Task IngestAndRetrieve_ReturnTransportFailed_WhenADeadlinePassesAsACancellation()
    {
        var client = Throwing(new OperationCanceledException("deadline"));

        var ingested = await Ingest(client);
        var retrieved = await client.RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.IsType<OperationCanceledException>(Assert.IsType<RagError.TransportFailed>(ingested.Error).Inner);
        Assert.IsType<OperationCanceledException>(Assert.IsType<RagError.TransportFailed>(retrieved.Error).Inner);
    }

    [Fact]
    public async Task IngestAsync_Throws_WhenTheCallerCancels_OnAChannelThatThrowsCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var stream = new MemoryStream("content"u8.ToArray());
        var metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "a.txt" };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Throwing(new OperationCanceledException(cts.Token)).IngestAsync(stream, metadata, cancellationToken: cts.Token));
    }

    [Theory]
    [InlineData(StatusCode.InvalidArgument, HttpStatusCode.BadRequest)]
    [InlineData(StatusCode.FailedPrecondition, HttpStatusCode.BadRequest)]
    [InlineData(StatusCode.OutOfRange, HttpStatusCode.BadRequest)]
    [InlineData(StatusCode.Unauthenticated, HttpStatusCode.Unauthorized)]
    [InlineData(StatusCode.PermissionDenied, HttpStatusCode.Forbidden)]
    [InlineData(StatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData(StatusCode.AlreadyExists, HttpStatusCode.Conflict)]
    [InlineData(StatusCode.Aborted, HttpStatusCode.Conflict)]
    [InlineData(StatusCode.Cancelled, (HttpStatusCode)499)]
    [InlineData(StatusCode.Unimplemented, HttpStatusCode.NotImplemented)]
    [InlineData(StatusCode.Internal, HttpStatusCode.InternalServerError)]
    [InlineData(StatusCode.Unknown, HttpStatusCode.InternalServerError)]
    [InlineData(StatusCode.DataLoss, HttpStatusCode.InternalServerError)]
    public async Task RetrieveAsync_ReturnsHttpFailed_WithTheMatchingHttpStatus(StatusCode code, HttpStatusCode expected)
    {
        var result = await FailingWith(code).RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var failed = Assert.IsType<RagError.HttpFailed>(result.Error);
        Assert.Equal(expected, failed.StatusCode);
        Assert.Equal("detail", failed.Content);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    public async Task IngestAsync_ReturnsTransportFailed_WhenNoAnswerCame(StatusCode code)
    {
        var result = await Ingest(FailingWith(code));

        Assert.Equal(code, Assert.IsType<RpcException>(Assert.IsType<RagError.TransportFailed>(result.Error).Inner).StatusCode);
    }

    [Fact]
    public async Task RetrieveAsync_ReturnsCallRefused_WithADefaultMessage_WhenTheDetailIsEmpty()
    {
        var result = await FailingWith(StatusCode.ResourceExhausted, detail: "")
            .RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("The server refused the call.", Assert.IsType<RagError.CallRefused>(result.Error).Inner.Message);
    }

    [Fact]
    public async Task RetrieveAsync_ReadsOnlyTheValidationTrailers()
    {
        var trailers = new Metadata
        {
            { "rag-validation-failure", "plain text is not a failure" },
            { "other-bin", "x"u8.ToArray() },
            { "rag-validation-failure-bin", "no separator"u8.ToArray() },
        };

        var result = await FailingWith(StatusCode.InvalidArgument, trailers: trailers)
            .RetrieveAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        var failed = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Equal([new ValidationFailure(string.Empty, "no separator")], failed.Failures);
    }

    private sealed class ThrowingInterceptor(Exception exception) : Interceptor
    {
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation) =>
            throw exception;
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
