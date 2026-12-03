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
            () => Task.FromException<(string Stdout, string Stderr)>(new HttpRequestException("Docker is gone")),
            () => "container abc of simulator:pinned",
            TestContext.Current.CancellationToken));

        Assert.Same(timeout, ex.InnerException);
        Assert.Contains("container abc of simulator:pinned", ex.Message, StringComparison.Ordinal);
        Assert.Contains("System.Net.Http.HttpRequestException: Docker is gone", ex.Message, StringComparison.Ordinal);
    }
}
