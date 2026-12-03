using DotNet.Testcontainers.Containers;

namespace Rag.NET.AzureAISearch.Tests;

/// <summary>Starts a simulator container, and says what it logged when it never became ready.</summary>
/// <remarks>
/// #1128: a simulator container once ran for three minutes without logging "Now listening on:",
/// where every other start in the run was ready in about a second. Testcontainers throws a bare
/// <see cref="TimeoutException"/> for that, which names neither the container nor the reason, so
/// this rethrows it with the container's own output. A container that exits instead already fails
/// with its output, in <see cref="ContainerNotRunningException"/>.
/// </remarks>
internal static class SimulatorStart
{
    private const int TailLines = 60;

    internal static async Task StartAsync(IContainer container, CancellationToken ct)
    {
        try
        {
            await container.StartAsync(ct);
        }
        catch (TimeoutException timeout)
        {
            // The caller's token may be what ran out; the logs are read regardless.
            var (stdout, stderr) = await container.GetLogsAsync(timestampsEnabled: true, ct: CancellationToken.None);
            throw new TimeoutException(
                $"Container {container.Id} of {container.Image.FullName} never became ready.{Environment.NewLine}" +
                $"Last {TailLines} lines of stdout:{Environment.NewLine}{Tail(stdout)}{Environment.NewLine}" +
                $"Last {TailLines} lines of stderr:{Environment.NewLine}{Tail(stderr)}",
                timeout);
        }
    }

    private static string Tail(string log)
    {
        var lines = log.Split('\n');
        return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - TailLines)));
    }
}
