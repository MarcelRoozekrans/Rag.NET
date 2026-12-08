using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Rag.NET.Testing;

namespace Rag.NET.AzureAISearch.Tests;

/// <summary>Builds and starts the simulator container, and says what it logged when it never became ready.</summary>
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

    /// <summary>The message the simulator logs once Kestrel listens.</summary>
    internal const string ReadyMessage = "Now listening on:";

    /// <summary>How long a simulator may take to log <see cref="ReadyMessage"/>.</summary>
    /// <remarks>
    /// A healthy start takes about a second. Without its own bound the wait falls back to
    /// Testcontainers' default of one hour, which outlasts the 10-minute hang dump wherever
    /// TESTCONTAINERS_WAIT_STRATEGY_TIMEOUT is unset, such as a local run.
    /// </remarks>
    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The port the simulator serves HTTPS on, inside the container.</summary>
    internal const int HttpsPort = 8443;

    /// <summary>The X.509 store of the image's user, where .NET on Linux keeps CurrentUser/My.</summary>
    private const string CertificateStore = "/home/ubuntu/.dotnet/corefx/cryptography/x509stores/my";

    /// <summary>The image's user, who must own the store's files or .NET skips them.</summary>
    private const uint ImageUserId = 1000;

    private static readonly Lazy<(byte[] Pfx, string Thumbprint)> Certificate = new(CreateCertificate);

    /// <summary>The thumbprint of the certificate <see cref="Build"/> puts in the store.</summary>
    internal static string CertificateThumbprint => Certificate.Value.Thumbprint;

    /// <summary>The simulator container every test class starts.</summary>
    /// <remarks>
    /// <para>
    /// #1128: the image configures Kestrel's default certificate by file path. Kestrel then watches
    /// that file while it binds, and the watch can deadlock against the file watcher's polling
    /// timer, dotnet/aspnetcore#70027. A crash dump of a stalled simulator on a CI runner showed
    /// the main thread in <c>CertificatePathWatcher.UpdateWatches</c>, holding the watcher's lock
    /// and waiting for <c>CompositeChangeToken</c>'s callback lock, and a timer thread holding that
    /// lock in <c>CertificatePathWatcher.OnChange</c>, waiting for the watcher's lock. The simulator
    /// never binds, so it never logs <see cref="ReadyMessage"/>.
    /// </para>
    /// <para>
    /// Kestrel watches every certificate it loads from a file, whatever the reload settings say,
    /// and the Azure SDK accepts only HTTPS endpoints. So the simulator loads its certificate from
    /// the X.509 store instead, by subject, with the file path cleared: Kestrel watches no file and
    /// the deadlock cannot form. Once #70027 is fixed in the runtime the image uses, this can go.
    /// </para>
    /// </remarks>
    internal static IContainer Build() =>
        new ContainerBuilder(ContainerImages.For("ghcr.io/ellerbach/azure-ai-search-simulator"))
            .WithResourceMapping(
                Certificate.Value.Pfx,
                FilePath.Of($"{CertificateStore}/{Certificate.Value.Thumbprint}.pfx"),
                ImageUserId,
                ImageUserId,
                UnixFileModes.UserRead | UnixFileModes.UserWrite)
            .WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Path", "")
            .WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Subject", "localhost")
            .WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Store", "My")
            .WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Location", "CurrentUser")
            .WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__AllowInvalid", "true")
            .WithPortBinding(HttpsPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(
                ReadyMessage, o => o.WithTimeout(ReadyTimeout)))
            .Build();

    /// <summary>A self-signed server certificate for localhost, as a PFX without a password.</summary>
    private static (byte[] Pfx, string Thumbprint) CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        return (certificate.Export(X509ContentType.Pfx), certificate.Thumbprint);
    }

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
