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

    /// <summary>How long the log read after a timeout may take; Docker I/O can stall as well.</summary>
    internal static readonly TimeSpan LogReadTimeout = TimeSpan.FromSeconds(30);

    internal static Task StartAsync(IContainer container, CancellationToken ct) =>
        StartAsync(
            container.StartAsync,
            // The caller's token may be what ran out, so the read gets its own bound instead.
            readCt => container.GetLogsAsync(timestampsEnabled: true, ct: readCt),
            () => $"Container {container.Id} of {container.Image.FullName}",
            LogReadTimeout,
            ct);

    /// <summary>The same, with each step passed in, so a failing step can be tested.</summary>
    internal static async Task StartAsync(
        Func<CancellationToken, Task> start,
        Func<CancellationToken, Task<(string Stdout, string Stderr)>> readLogs,
        Func<string> describe,
        TimeSpan logReadTimeout,
        CancellationToken ct)
    {
        try
        {
            await start(ct);
        }
        catch (TimeoutException timeout)
        {
            // Every step below is diagnosis. Whatever any of them throws, the timeout stays the
            // failure, with what went wrong in the diagnosis added to its message.
            string description;
            try
            {
                description = describe();
            }
            catch (Exception describeFailure)
            {
                // A container that was never created, such as one waiting on Ryuk when Ryuk timed
                // out, has no Id to name.
                description = $"A container that was never created: {describeFailure}";
            }

            string logs;
            try
            {
                using var readTimeout = new CancellationTokenSource(logReadTimeout);
                var (stdout, stderr) = await readLogs(readTimeout.Token);
                logs =
                    $"Last {TailLines} lines of stdout:{Environment.NewLine}{Tail(stdout)}{Environment.NewLine}" +
                    $"Last {TailLines} lines of stderr:{Environment.NewLine}{Tail(stderr)}";
            }
            catch (Exception readFailure)
            {
                logs = $"Its logs could not be read: {readFailure}";
            }

            throw new TimeoutException($"{description} never became ready.{Environment.NewLine}{logs}", timeout);
        }
    }

    private static string Tail(string log)
    {
        var lines = log.Split('\n');
        return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - TailLines)));
    }
}
