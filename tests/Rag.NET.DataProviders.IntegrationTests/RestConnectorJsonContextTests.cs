using Rag.NET.DataProviders.Asana;
using Rag.NET.DataProviders.Bitbucket;
using Rag.NET.DataProviders.Confluence;
using Rag.NET.DataProviders.Jira;
using Rag.NET.DataProviders.Linear;
using Rag.NET.DataProviders.Notion;
using Rag.NET.DataProviders.Slack;
using Rag.NET.DataProviders.Zendesk;
using Rag.NET.Testing;
using Rag.NET.WebSearch.Tavily;
using Xunit;

namespace Rag.NET.DataProviders.IntegrationTests;

/// <summary>
/// Each connector's source-generated context covers its API and reads sparse payloads as
/// reflection does (#1298). Chroma and Weaviate have the same test in their own projects.
/// </summary>
public sealed class RestConnectorJsonContextTests
{
    [Fact]
    public void Asana() => JsonContextParity.AssertMatchesReflection<IAsanaApi>(AsanaJsonContext.Default);

    [Fact]
    public void Bitbucket() => JsonContextParity.AssertMatchesReflection<IBitbucketApi>(BitbucketJsonContext.Default);

    [Fact]
    public void Confluence() => JsonContextParity.AssertMatchesReflection<IConfluenceApi>(ConfluenceJsonContext.Default);

    [Fact]
    public void Jira() => JsonContextParity.AssertMatchesReflection<IJiraApi>(JiraJsonContext.Default);

    [Fact]
    public void Linear() => JsonContextParity.AssertMatchesReflection<ILinearApi>(LinearJsonContext.Default);

    [Fact]
    public void Notion() => JsonContextParity.AssertMatchesReflection<INotionApi>(NotionJsonContext.Default);

    [Fact]
    public void Slack() => JsonContextParity.AssertMatchesReflection<ISlackApi>(SlackJsonContext.Default);

    [Fact]
    public void Zendesk() => JsonContextParity.AssertMatchesReflection<IZendeskApi>(ZendeskJsonContext.Default);

    [Fact]
    public void Tavily() => JsonContextParity.AssertMatchesReflection<ITavilyApi>(TavilyJsonContext.Default);
}
