using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Zendesk.Tests;

public sealed class ZendeskTicketsFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new ZendeskTicketsDataProvider(
            new ZendeskApiClient(http, new SystemTextJsonSerializer(ZendeskJsonContext.Default)),
            new ZendeskTicketsOptions { Subdomain = "s", Email = "a@example.com" });

    protected override string ClientName => nameof(IZendeskApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddZendeskTicketsDataProvider("s", "a@example.com", "token");
}
