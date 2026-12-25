using System.Text;
using Rag.NET.DataProviders.Asana;
using Rag.NET.DataProviders.Linear;
using Rag.NET.DataProviders.Notion;
using Rag.NET.DataProviders.Slack;
using Rag.NET.DataProviders.Zendesk;
using Rag.NET.Models;
using Rag.NET.Testing;
using Xunit;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.IntegrationTests;

/// <summary>
/// A success response without the list it should carry says nothing about what the service holds.
/// Read as an empty list it would end the listing normally, and full cleanup would then delete
/// every document the run did not see. The provider must yield a failure instead.
/// </summary>
public sealed class RestMalformedListingTests
{
    [Theory]
    [InlineData("""{"data":null}""", "{}")]
    [InlineData("{}", "{}")]
    [InlineData("""{"data":[{"gid":"1","name":"a"}]}""", """{"data":null}""")]
    [InlineData("""{"data":[{"gid":"1","name":"a"}]}""", "{}")]
    public Task Asana(string tasks, string subtasks) => AssertFailsAsync(
        http => new AsanaDataProvider(
            new AsanaApiClient(http, new SystemTextJsonSerializer(AsanaJsonContext.Default.Options)),
            new AsanaOptions { WorkspaceGid = "ws" }),
        path => path.EndsWith("/subtasks", StringComparison.Ordinal) ? subtasks : tasks);

    [Theory]
    [InlineData("""{"results":null}""", "{}")]
    [InlineData("{}", "{}")]
    [InlineData("""{"results":[{"id":"1"}]}""", """{"results":null}""")]
    [InlineData("""{"results":[{"id":"1"}]}""", "{}")]
    public Task Notion(string pages, string blocks) => AssertFailsAsync(
        http => new NotionDataProvider(
            new NotionApiClient(http, new SystemTextJsonSerializer(NotionJsonContext.Default.Options)),
            new NotionOptions()),
        path => path.EndsWith("/children", StringComparison.Ordinal) ? blocks : pages);

    [Theory]
    [InlineData("""{"ok":true,"channels":null}""", "{}", "{}")]
    [InlineData("""{"ok":true}""", "{}", "{}")]
    [InlineData(Channels, """{"ok":true,"messages":null}""", "{}")]
    [InlineData(Channels, """{"ok":true}""", "{}")]
    [InlineData(Channels, Thread, """{"ok":true,"messages":null}""")]
    [InlineData(Channels, Thread, """{"ok":true}""")]
    public Task Slack(string channels, string history, string replies) => AssertFailsAsync(
        CreateSlack,
        path => path switch
        {
            "/api/conversations.list" => channels,
            "/api/conversations.history" => history,
            _ => replies,
        });

    [Theory]
    [InlineData("""{"data":{"issues":null}}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":{"issues":{"nodes":null,"pageInfo":{"hasNextPage":false}}}}""")]
    [InlineData("""{"data":{"issues":{"pageInfo":{"hasNextPage":false}}}}""")]
    [InlineData("""{"data":{"issues":{"nodes":[{"identifier":"E-1","updatedAt":"2026-07-01T00:00:00Z"}],"pageInfo":null}}}""")]
    [InlineData("""{"data":{"issues":{"nodes":[{"identifier":"E-1","updatedAt":"2026-07-01T00:00:00Z"}]}}}""")]
    [InlineData("""{"data":{"issues":{"nodes":[{"identifier":"E-1","updatedAt":"2026-07-01T00:00:00Z","comments":{"nodes":null}}],"pageInfo":{"hasNextPage":false}}}}""")]
    [InlineData("""{"data":{"issues":{"nodes":[{"identifier":"E-1","updatedAt":"2026-07-01T00:00:00Z","comments":{}}],"pageInfo":{"hasNextPage":false}}}}""")]
    public async Task Linear_AlsoWithholdsTheDeltaToken(string page)
    {
        LinearDataProvider? sut = null;
        await AssertFailsAsync(
            http => sut = new LinearDataProvider(
                new LinearApiClient(http, new SystemTextJsonSerializer(LinearJsonContext.Default.Options)),
                new LinearOptions()),
            _ => page);

        Assert.Null(sut!.GetDeltaToken());
    }

    [Theory]
    [InlineData("""{"tickets":null,"end_of_stream":true}""", "{}")]
    [InlineData("""{"end_of_stream":true}""", "{}")]
    [InlineData("""{"tickets":[{"id":1}],"end_of_stream":true}""", """{"comments":null}""")]
    [InlineData("""{"tickets":[{"id":1}],"end_of_stream":true}""", "{}")]
    public Task ZendeskTickets(string tickets, string comments) => AssertFailsAsync(
        http => new ZendeskTicketsDataProvider(
            new ZendeskApiClient(http, new SystemTextJsonSerializer(ZendeskJsonContext.Default.Options)),
            new ZendeskTicketsOptions { Subdomain = "s", Email = "a@example.com" }),
        path => path.EndsWith("/comments", StringComparison.Ordinal) ? comments : tickets);

    [Theory]
    [InlineData("""{"articles":null,"count":0}""")]
    [InlineData("""{"count":0}""")]
    public Task ZendeskArticles(string articles) => AssertFailsAsync(
        http => new ZendeskArticlesDataProvider(
            new ZendeskApiClient(http, new SystemTextJsonSerializer(ZendeskJsonContext.Default.Options)),
            new ZendeskArticlesOptions { Subdomain = "s", Email = "a@example.com" }),
        _ => articles);

    [Theory]
    [InlineData("""{"ok":true,"user":{"real_name":null}}""")]
    [InlineData("""{"ok":true,"user":{"real_name":""}}""")]
    [InlineData("""{"ok":true,"user":{}}""")]
    public async Task Slack_UserWithoutAName_IsShownByItsId(string user)
    {
        using var http = Client(path => path switch
        {
            "/api/conversations.list" => Channels,
            "/api/conversations.history" => """{"ok":true,"messages":[{"ts":"1700000000.000100","user":"U1","text":"hi"}]}""",
            _ => user,
        });

        var results = await CreateSlack(http).GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        await using var content = await Assert.Single(results).Value
            .OpenContentAsync(TestContext.Current.CancellationToken);
        using var reader = new StreamReader(content, Encoding.UTF8);
        Assert.Contains("**U1**", await reader.ReadToEndAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public void Slack_DefaultLists_KeepWhatIsAddedToThem()
    {
        var channels = new SlackChannelList { Channels = { new SlackChannel("C1", "general") } };
        var messages = new SlackMessageList { Messages = { new SlackMessage { Ts = "1" } } };

        Assert.Single(channels.Channels);
        Assert.Single(messages.Messages);
    }

    private const string Channels = """{"ok":true,"channels":[{"id":"C1","name":"general"}]}""";

    private const string Thread =
        """{"ok":true,"messages":[{"ts":"1700000000.000100","text":"hi","reply_count":1,"thread_ts":"1700000000.000100"}]}""";

    private static SlackDataProvider CreateSlack(HttpClient http) => new(
        new SlackApiClient(http, new SystemTextJsonSerializer(SlackJsonContext.Default.Options)), new SlackOptions());

    private static HttpClient Client(Func<string, string> respond) => RestStubHandler.Client(
        (request, _) => Task.FromResult(RestStubHandler.Json(respond(request.RequestUri!.AbsolutePath))));

    private static async Task AssertFailsAsync(
        Func<HttpClient, IFileContentProvider> create, Func<string, string> respond)
    {
        using var http = Client(respond);

        var results = await create(http).GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var last = results[^1];
        Assert.True(last.IsFailure);
        Assert.IsType<RagError.HttpFailed>(last.Error);
    }
}
