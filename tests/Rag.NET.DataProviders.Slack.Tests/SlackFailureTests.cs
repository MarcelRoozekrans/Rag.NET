using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Testing;
using Xunit;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Slack.Tests;

public sealed class SlackFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new SlackDataProvider(
            new SlackApiClient(http, new SystemTextJsonSerializer(SlackJsonContext.Default)),
            new SlackOptions());

    protected override string ClientName => nameof(ISlackApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddSlackDataProvider("token");

    [Fact]
    public async Task UserLookupThatGetsNoResponse_FailsTheListing_InsteadOfIndexingTheRawUserId()
    {
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused");
        using var http = RestStubHandler.Client((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/conversations.list" => Task.FromResult(RestStubHandler.Json(
                """{"ok":true,"channels":[{"id":"C1","name":"general"}]}""")),
            "/api/conversations.history" => Task.FromResult(RestStubHandler.Json(
                """{"ok":true,"messages":[{"ts":"1700000000.000100","user":"U1","text":"hi"}]}""")),
            _ => throw refused,
        });

        var results = await CreateProvider(http).GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var error = Assert.IsType<RagError.TransportFailed>(Assert.Single(results).Error);
        Assert.Same(refused, error.Inner);
    }
}
