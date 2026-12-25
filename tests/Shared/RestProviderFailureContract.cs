using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Rag.NET.DataProviders;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Testing;

/// <summary>
/// How a data provider built on ZeroAlloc.Rest reports a call that got no usable response. Since
/// ZeroAlloc.Rest 2.0 the client returns these as a failed result with status 0 instead of throwing.
/// Linked into each connector's test project, which derives from it.
/// </summary>
public abstract class RestProviderFailureContract
{
    /// <summary>The provider under test, calling its API through <paramref name="http"/>.</summary>
    protected abstract IFileContentProvider CreateProvider(HttpClient http);

    /// <summary>The name of the client the registration adds, which is the API interface's.</summary>
    protected abstract string ClientName { get; }

    /// <summary>Registers the provider the way an app does.</summary>
    protected abstract void AddProvider(IServiceCollection services);

    [Fact]
    public async Task RefusedConnection_YieldsTransportFailed_WithTheOriginalException()
    {
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused");
        using var http = RestStubHandler.Client((_, _) => throw refused);

        var error = Assert.IsType<RagError.TransportFailed>(await SingleErrorAsync(http));

        Assert.Same(refused, error.Inner);
    }

    [Fact]
    public async Task ClientTimeout_YieldsTransportFailed()
    {
        using var http = RestStubHandler.Client(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Not reached: the delay only ends by cancellation.");
        });
        http.Timeout = TimeSpan.FromMilliseconds(50);

        var error = Assert.IsType<RagError.TransportFailed>(await SingleErrorAsync(http));

        Assert.IsAssignableFrom<OperationCanceledException>(error.Inner);
    }

    [Fact]
    public async Task ResilienceTimeout_OfTheRegisteredClient_YieldsTransportFailed()
    {
        // The standard handler gives up before HttpClient.Timeout does, and throws Polly's
        // TimeoutRejectedException, which ZeroAlloc.Rest does not return as a failed result.
        var error = await RegisteredProviderErrorAsync(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Not reached: the delay only ends by cancellation.");
        });

        Assert.IsAssignableFrom<OperationCanceledException>(error.Inner);
        var timeout = Assert.IsType<TimeoutException>(error.Inner.InnerException);
        Assert.IsType<Polly.Timeout.TimeoutRejectedException>(timeout.InnerException);
    }

    [Fact]
    public async Task OpenCircuit_OfTheRegisteredClient_YieldsTransportFailed()
    {
        var open = new Polly.CircuitBreaker.BrokenCircuitException("open");

        var error = await RegisteredProviderErrorAsync((_, _) => throw open);

        Assert.IsType<HttpRequestException>(error.Inner);
        Assert.Same(open, error.Inner.InnerException);
    }

    [Fact]
    public async Task UnreadableSuccessBody_YieldsHttpFailed_WithTheRealStatusAndTheReason()
    {
        using var http = RestStubHandler.Client((_, _) => Task.FromResult(RestStubHandler.Json("<html>")));

        var error = Assert.IsType<RagError.HttpFailed>(await SingleErrorAsync(http));

        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
        Assert.False(string.IsNullOrEmpty(error.Content));
    }

    [Fact]
    public async Task CallerCancellation_StillThrows()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var http = RestStubHandler.Client(async (_, ct) =>
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Not reached: the token is cancelled.");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await CreateProvider(http).GetFilesAsync(cts.Token).ToListAsync(CancellationToken.None));
    }

    private async Task<RagError.TransportFailed> RegisteredProviderErrorAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        var services = new ServiceCollection();
        AddProvider(services);
        services.AddHttpClient(ClientName).ConfigurePrimaryHttpMessageHandler(() => new RestStubHandler(respond));
        services.Configure<HttpStandardResilienceOptions>($"{ClientName}-standard", options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(100);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(200);
        });

        await using var root = services.BuildServiceProvider();
        return Assert.IsType<RagError.TransportFailed>(
            await SingleErrorAsync(root.GetRequiredService<IFileContentProvider>()));
    }

    private Task<RagError> SingleErrorAsync(HttpClient http) => SingleErrorAsync(CreateProvider(http));

    private static async Task<RagError> SingleErrorAsync(IFileContentProvider provider)
    {
        var results = await provider
            .GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var single = Assert.Single(results);
        Assert.True(single.IsFailure);
        return single.Error;
    }
}
