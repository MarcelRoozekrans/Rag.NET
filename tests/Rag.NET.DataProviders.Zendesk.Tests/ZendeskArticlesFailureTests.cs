using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Zendesk.Tests;

public sealed class ZendeskArticlesFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new ZendeskArticlesDataProvider(
            new ZendeskApiClient(http, new SystemTextJsonSerializer(ZendeskJsonContext.Default)),
            new ZendeskArticlesOptions { Subdomain = "s", Email = "a@example.com" });

    protected override string ClientName => nameof(IZendeskApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddZendeskArticlesDataProvider("s", "a@example.com", "token");
}
