using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Confluence.Tests;

public sealed class ConfluenceFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new ConfluenceDataProvider(
            new ConfluenceApiClient(http, new SystemTextJsonSerializer(ConfluenceJsonContext.Default)),
            new ConfluenceOptions { BaseUrl = "https://example.com", Email = "a@example.com" });

    protected override string ClientName => nameof(IConfluenceApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddConfluenceDataProvider("https://example.com", "a@example.com", "token");
}
