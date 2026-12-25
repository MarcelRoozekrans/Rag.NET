using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Notion.Tests;

public sealed class NotionFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new NotionDataProvider(
            new NotionApiClient(http, new SystemTextJsonSerializer(NotionJsonContext.Default)),
            new NotionOptions());

    protected override string ClientName => nameof(INotionApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddNotionDataProvider("token");
}
