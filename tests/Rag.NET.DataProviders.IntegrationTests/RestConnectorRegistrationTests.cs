using Microsoft.Extensions.DependencyInjection;
using Rag.NET.DataProviders.Asana;
using Rag.NET.DataProviders.Bitbucket;
using Rag.NET.DataProviders.Confluence;
using Rag.NET.DataProviders.Jira;
using Rag.NET.DataProviders.Linear;
using Rag.NET.DataProviders.Notion;
using Rag.NET.DataProviders.Slack;
using Rag.NET.DataProviders.Zendesk;
using Rag.NET.WebSearch.Tavily;
using Xunit;
using ZeroAlloc.Rest;

namespace Rag.NET.DataProviders.IntegrationTests;

/// <summary>
/// Each REST connector's source-generated JSON context covers only its own types, so no connector
/// may register a serializer another one could resolve (#1298). The <c>Add{I}</c> methods
/// ZeroAlloc.Rest 1.x generates do: the first <c>UseSerializer</c> sets the app-wide
/// <see cref="IRestSerializer"/>, which every other client then uses.
/// </summary>
public sealed class RestConnectorRegistrationTests
{
    [Fact]
    public void NoConnector_RegistersAnAppWideSerializer()
    {
        var services = new ServiceCollection();
        services.AddAsanaDataProvider("token", "workspace");
        services.AddBitbucketDataProvider("workspace", "repo", "user", "password");
        services.AddConfluenceDataProvider("https://example.com", "a@example.com", "token");
        services.AddJiraDataProvider("https://example.com", "a@example.com", "token");
        services.AddLinearDataProvider("key");
        services.AddNotionDataProvider("token");
        services.AddSlackDataProvider("token");
        services.AddZendeskTicketsDataProvider("example", "a@example.com", "token");
        services.AddZendeskArticlesDataProvider("example", "a@example.com", "token");
        services.AddTavilyWebSearch("key");

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IRestSerializer));
    }
}
