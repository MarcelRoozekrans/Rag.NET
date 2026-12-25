using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Asana.Tests;

public sealed class AsanaFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new AsanaDataProvider(
            new AsanaApiClient(http, new SystemTextJsonSerializer(AsanaJsonContext.Default)),
            new AsanaOptions { WorkspaceGid = "ws" });

    protected override string ClientName => nameof(IAsanaApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddAsanaDataProvider("token", "ws");
}
