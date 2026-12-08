using DotNet.Testcontainers.Builders;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.AzureAISearch.Tests;

public sealed class SimulatorStartTests
{
    [Fact]
    public async Task AWaitThatTimesOut_ReportsWhatTheContainerLogged()
    {
        // #1128: a simulator container once ran for three minutes without logging its ready
        // message. Testcontainers' TimeoutException names nothing, so the failure must carry the
        // container's own output.
        var container = new ContainerBuilder(ContainerImages.For("ghcr.io/ellerbach/azure-ai-search-simulator"))
            .WithEnvironment("DOTNET_USE_POLLING_FILE_WATCHER", "1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(
                "a message the simulator never logs", o => o.WithTimeout(TimeSpan.FromSeconds(10))))
            .Build();
        await using var _ = container;

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => SimulatorStart.StartAsync(container, TestContext.Current.CancellationToken));

        Assert.Contains("Starting Azure AI Search Simulator", ex.Message, StringComparison.Ordinal);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task ALogReadThatFails_KeepsTheTimeoutAsTheFailure()
    {
        // The log read is Docker I/O too. When it fails, the startup timeout is still what went
        // wrong, so it must not be replaced by the log read's exception.
        var timeout = new TimeoutException("The operation has timed out.");

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => SimulatorStart.StartAsync(
            _ => Task.FromException(timeout),
            _ => Task.FromException<(string Stdout, string Stderr)>(new HttpRequestException("Docker is gone")),
            () => "container abc of simulator:pinned",
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken));

        Assert.Same(timeout, ex.InnerException);
        Assert.Contains("container abc of simulator:pinned", ex.Message, StringComparison.Ordinal);
        Assert.Contains("System.Net.Http.HttpRequestException: Docker is gone", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALogReadThatHangs_IsCutOffAndTheTimeoutStillThrown()
    {
        // The wait is bounded; the log read after it must be too, or a stalled Docker daemon turns
        // a three-minute failure back into a hang.
        var timeout = new TimeoutException("The operation has timed out.");

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => SimulatorStart.StartAsync(
            _ => Task.FromException(timeout),
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return ("", "");
            },
            () => "container abc of simulator:pinned",
            TimeSpan.FromMilliseconds(100),
            TestContext.Current.CancellationToken));

        Assert.Same(timeout, ex.InnerException);
        Assert.Contains("TaskCanceledException", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADescriptionThatFails_KeepsTheTimeoutAsTheFailure()
    {
        // A container whose creation never happened, such as one waiting on Ryuk when Ryuk timed
        // out, has no Id; reading it throws. The timeout must still be what is thrown.
        var timeout = new TimeoutException("The operation has timed out.");

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => SimulatorStart.StartAsync(
            _ => Task.FromException(timeout),
            _ => Task.FromResult(("booting", "")),
            () => throw new InvalidOperationException("Could not find resource 'DockerContainer'."),
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken));

        Assert.Same(timeout, ex.InnerException);
        Assert.Contains("Could not find resource 'DockerContainer'.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("booting", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSimulatorServesTheStoreCertificate_SoKestrelWatchesNoCertificateFile()
    {
        // #1128: Kestrel watches a certificate it loads from a file, and that watch can deadlock
        // the simulator's start, dotnet/aspnetcore#70027. The image configures one by file path;
        // the builder replaces it with a certificate from the X.509 store. If that override is lost,
        // Kestrel serves the image's file certificate again and the deadlock is back.
        var container = SimulatorStart.Build();
        await using var _ = container;
        await SimulatorStart.StartAsync(container, TestContext.Current.CancellationToken);

        string? served = null;
        using var handler = new HttpClientHandler
        {
#pragma warning disable MA0039 // Do not write your own certificate validation method — it records which certificate the local simulator serves
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                served = certificate?.Thumbprint;
                return true;
            },
#pragma warning restore MA0039
        };
        using var client = new HttpClient(handler);
        var port = container.GetMappedPublicPort(SimulatorStart.HttpsPort);
        using var response = await client.GetAsync(
            new Uri($"https://localhost:{port}/health"), TestContext.Current.CancellationToken);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(SimulatorStart.CertificateThumbprint, served);
    }
}
