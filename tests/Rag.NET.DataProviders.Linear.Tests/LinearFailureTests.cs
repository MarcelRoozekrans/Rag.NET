using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Linear.Tests;

public sealed class LinearFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new LinearDataProvider(
            new LinearApiClient(http, new SystemTextJsonSerializer(LinearJsonContext.Default)),
            new LinearOptions());

    protected override string ClientName => nameof(ILinearApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddLinearDataProvider("key");
}
