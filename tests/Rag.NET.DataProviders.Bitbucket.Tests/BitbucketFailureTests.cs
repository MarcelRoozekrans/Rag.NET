using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Testing;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Bitbucket.Tests;

public sealed class BitbucketFailureTests : RestProviderFailureContract
{
    protected override IFileContentProvider CreateProvider(HttpClient http) =>
        new BitbucketDataProvider(
            new BitbucketApiClient(http, new SystemTextJsonSerializer(BitbucketJsonContext.Default)),
            http, new BitbucketOptions { Workspace = "ws", RepoSlug = "repo" });

    protected override string ClientName => nameof(IBitbucketApi);

    protected override void AddProvider(IServiceCollection services) =>
        services.AddBitbucketDataProvider("ws", "repo", "user", "password");
}
