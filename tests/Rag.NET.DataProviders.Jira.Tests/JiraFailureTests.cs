using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Jira.Tests;

public sealed class JiraFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new JiraDataProvider(
            new JiraApiClient(http, new SystemTextJsonSerializer(JiraJsonContext.Default)),
            new JiraOptions { BaseUrl = "https://example.com", Email = "a@example.com" });

    protected override string ClientName => nameof(IJiraApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddJiraDataProvider("https://example.com", "a@example.com", "token");
}
