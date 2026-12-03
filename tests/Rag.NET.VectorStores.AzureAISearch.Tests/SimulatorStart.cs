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

    internal static Task StartAsync(IContainer container, CancellationToken ct) =>
        StartAsync(
            container.StartAsync,
            // The caller's token may be what ran out; the logs are read regardless.
            () => container.GetLogsAsync(timestampsEnabled: true, ct: CancellationToken.None),
            // Read only after the start: a container that was never created has no Id.
            () => $"Container {container.Id} of {container.Image.FullName}",
            ct);

    /// <summary>The same, with the start and the log read passed in, so a failing read can be tested.</summary>
    internal static async Task StartAsync(
        Func<CancellationToken, Task> start,
        Func<Task<(string Stdout, string Stderr)>> readLogs,
        Func<string> describe,
        CancellationToken ct)
    {
        try
        {
            await start(ct);
        }
        catch (TimeoutException timeout)
        {
            string logs;
            try
            {
                var (stdout, stderr) = await readLogs();
                logs =
                    $"Last {TailLines} lines of stdout:{Environment.NewLine}{Tail(stdout)}{Environment.NewLine}" +
                    $"Last {TailLines} lines of stderr:{Environment.NewLine}{Tail(stderr)}";
            }
            // The read is Docker I/O as well. Whatever it throws, the timeout stays the failure.
            catch (Exception readFailure)
            {
                logs = $"Its logs could not be read: {readFailure}";
            }

            throw new TimeoutException($"{describe()} never became ready.{Environment.NewLine}{logs}", timeout);
        }
    }

    private static string Tail(string log)
    {
        var lines = log.Split('\n');
        return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - TailLines)));
    }
}
