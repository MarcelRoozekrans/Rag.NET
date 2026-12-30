using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Api.Contracts;
using Rag.NET.Api.DependencyInjection;
using Rag.NET.DependencyInjection;
using Rag.NET.Mediator;
using Rag.NET.Mediator.Requests;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Xunit;
using ZeroAlloc.Results;

namespace Rag.NET.Api.Tests.Integration;

/// <summary>
/// How a failed <see cref="RagError"/> reaches an HTTP caller. A refused call, such as a spent cost
/// budget, is 429 rather than a 500 that reads like a broken store (#937). A failed model call is
/// an upstream failure, 502, like the other upstream cases.
/// </summary>
public sealed class RagErrorStatusTests
{
    public static TheoryData<string, HttpStatusCode> Cases => new()
    {
        { "refused", HttpStatusCode.TooManyRequests },
        { "model", HttpStatusCode.BadGateway },
        { "storage", HttpStatusCode.InternalServerError },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Ingest_MapsTheErrorToItsStatus(string kind, HttpStatusCode expected)
    {
        RagError error = kind switch
        {
            "refused" => new RagError.CallRefused(new BudgetExceededException(CostWindow.Day, 1m, 1m)),
            "model" => new RagError.ModelCallFailed(new ModelCallException("rate limited", new InvalidOperationException("429"))),
            _ => new RagError.StorageFailed(new InvalidOperationException("store down")),
        };
        var mediator = Substitute.For<IRagMediator>();
        mediator.Send(Arg.Any<IngestCommand>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Result<IngestionResult, RagError>>(
                Result<IngestionResult, RagError>.Failure(error)));

        using var server = CreateServer(mediator);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync("/rag/ingest",
            new IngestRequest { Content = "hello", FileName = "test.txt" },
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    /// <summary>The body names the pattern, which a bare 500 would not (#1359).</summary>
    [Fact]
    public async Task Ingest_SanitisationFailed_Is500WithTheReason()
    {
        var mediator = Substitute.For<IRagMediator>();
        mediator.Send(Arg.Any<IngestCommand>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Result<IngestionResult, RagError>>(Result<IngestionResult, RagError>.Failure(
                new RagError.SanitisationFailed(new SanitisationFailedException("PII pattern '[BSN]' timed out")))));

        using var server = CreateServer(mediator);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync("/rag/ingest",
            new IngestRequest { Content = "hello", FileName = "test.txt" },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("[BSN]", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    /// <summary>
    /// AskAsync reports a refusal by throwing: the refusal itself, or an InvalidOperationException
    /// around it when retrieval was refused. Both ask endpoints answer 429 for either.
    /// </summary>
    [Theory]
    [InlineData("/rag/ask", false)]
    [InlineData("/rag/ask", true)]
    [InlineData("/rag/ask/stream", false)]
    [InlineData("/rag/ask/stream", true)]
    public async Task Ask_ARefusal_Is429(string path, bool wrapped)
    {
        var refusal = new BudgetExceededException(CostWindow.Day, 1m, 1m);
        Exception thrown = wrapped ? new InvalidOperationException("Retrieval failed", refusal) : refusal;
        var pipeline = Substitute.For<IRagPipeline>();
        pipeline.AskAsync(Arg.Any<string>(), Arg.Any<RagOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<RagResponse>>(_ => throw thrown);
        pipeline.AskStreamingAsync(Arg.Any<string>(), Arg.Any<RagOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Throwing(thrown));

        using var server = CreateServer(Substitute.For<IRagMediator>(), pipeline);
        using var client = server.CreateClient();

        using var response = await client.PostAsJsonAsync(path, new AskRequest { Query = "q" },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    /// <summary>
    /// Options the retrieval validator rejects are the caller's fault on the ask endpoints as well, and the
    /// body names the option, as it does for a retrieval. The pipeline is the real one.
    /// </summary>
    [Theory]
    [InlineData("/rag/ask", "timeWeightingHalfLife", "00:00:00", "TimeWeightingHalfLife")]
    [InlineData("/rag/ask", "timeWeightingHalfLife", "-1.00:00:00", "TimeWeightingHalfLife")]
    [InlineData("/rag/ask", "topK", 0, "TopK")]
    [InlineData("/rag/ask/stream", "timeWeightingHalfLife", "00:00:00", "TimeWeightingHalfLife")]
    [InlineData("/rag/ask/stream", "timeWeightingHalfLife", "-1.00:00:00", "TimeWeightingHalfLife")]
    [InlineData("/rag/ask/stream", "topK", 0, "TopK")]
    public async Task Ask_AnOptionTheRetrievalRejects_Is422NamingIt(string path, string option, object value, string property)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton(Substitute.For<IVectorStore>());
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddRagNet();
        await using var host = services.BuildServiceProvider();
        using var server = CreateServer(Substitute.For<IRagMediator>(), host.GetRequiredService<IRagPipeline>());
        using var client = server.CreateClient();
        var retrieval = new Dictionary<string, object>(StringComparer.Ordinal) { [option] = value };

        using var response = await client.PostAsJsonAsync(path, new { query = "q", options = new { retrieval } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains($"\"{property}\"", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<RagStreamingUpdate> Throwing(Exception ex)
    {
        await Task.Yield();
        throw ex;
#pragma warning disable CS0162 // Unreachable code: the yield makes this an iterator
        yield break;
#pragma warning restore CS0162
    }

    private static TestServer CreateServer(IRagMediator mediator, IRagPipeline? pipeline = null)
    {
#pragma warning disable ASPDEPR004 // WebHostBuilder is deprecated in favor of HostBuilder/WebApplicationBuilder — intentional for TestServer usage
#pragma warning disable ASPDEPR008 // TestServer(IWebHostBuilder) is deprecated — intentional for minimal test setup
        var builder = new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton(pipeline ?? Substitute.For<IRagPipeline>());
                services.AddSingleton(mediator);
                services.AddRagNetApi(o => o.AllowAnonymous = true);
                services.AddRouting();
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapRagNetApi());
            });
        return new TestServer(builder);
#pragma warning restore ASPDEPR008
#pragma warning restore ASPDEPR004
    }
}
