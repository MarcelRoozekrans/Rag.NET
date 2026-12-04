using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;

namespace Rag.NET.Security;

/// <summary>
/// Counts, once at host start and without delaying it, the stored chunks that lack each key a guard
/// reads, and logs what the guard does with them (#1068).
/// </summary>
/// <remarks>
/// <para>
/// <b>Never fails the host.</b> A store that cannot count, or a count that throws, is a warning;
/// the application starts either way. The count runs in the background because it scans the store,
/// which on a large corpus takes longer than a start should.
/// </para>
/// <para>
/// <b>Needs a host.</b> It is an <see cref="IHostedService"/>, so a console app that builds a
/// service provider without a host never runs it; the security guide says so.
/// </para>
/// </remarks>
internal sealed partial class UntaggedChunkStartupCheck(
    IEnumerable<UntaggedChunkCheck> checks,
    IVectorStore? store,
    ILogger<UntaggedChunkStartupCheck>? logger) : BackgroundService
{
    private readonly ILogger _logger = logger ?? NullLogger<UntaggedChunkStartupCheck>.Instance;

    /// <summary>Registers <paramref name="check"/> and the one hosted service that runs every check.</summary>
    internal static void Register(IServiceCollection services, UntaggedChunkCheck check)
    {
        services.AddSingleton(check);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, UntaggedChunkStartupCheck>(
            static sp => new UntaggedChunkStartupCheck(
                sp.GetServices<UntaggedChunkCheck>(),
                sp.GetService<IVectorStore>(),
                sp.GetService<ILogger<UntaggedChunkStartupCheck>>())));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave StartAsync before any store I/O, so the host does not wait for the count.
        await Task.Yield();

        if (store is null)
            return;

        foreach (var check in checks.Distinct())
        {
            if (store is not IChunkMetadataCountable { SupportsMetadataCount: true } countable)
            {
                var storeType = store is IVectorStoreDecorator decorator ? decorator.InnerStoreType : store.GetType();
                LogCountUnavailable(_logger, check.Guard, check.Key, storeType.Name);
                continue;
            }

            long count;
            try
            {
                count = await countable.CountChunksMissingKeyAsync(check.Key, filter: null, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A diagnostic must never take the host down; the warning carries the exception.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCountFailed(_logger, ex, check.Guard, check.Key);
                continue;
            }

            if (count == 0)
                LogNoneUntagged(_logger, check.Key, check.Guard);
            else if (check.Choice == UntaggedChunks.Deny)
                LogUntaggedDenied(_logger, count, check.Key, check.Guard, check.DenyEffect);
            else
                LogUntaggedNotChosen(_logger, count, check.Key, check.Guard);
        }
    }

    [LoggerMessage(EventId = 1068001, EventName = "untagged_chunks_denied", Level = LogLevel.Warning,
        Message = "{Count} stored chunks have no '{Key}' metadata, and {Guard} with Untagged = Deny {Effect}.")]
    private static partial void LogUntaggedDenied(ILogger logger, long count, string key, string guard, string effect);

    [LoggerMessage(EventId = 1068002, EventName = "untagged_chunks_not_chosen", Level = LogLevel.Warning,
        Message = "{Count} stored chunks have no '{Key}' metadata. {Guard} lets them through today; Rag.NET 4.0 " +
            "will deny them by default. Set Untagged to Allow or Deny in the {Guard} options to choose, " +
            "which also silences this warning.")]
    private static partial void LogUntaggedNotChosen(ILogger logger, long count, string key, string guard);

    [LoggerMessage(EventId = 1068003, EventName = "untagged_chunks_none", Level = LogLevel.Information,
        Message = "No stored chunk lacks '{Key}' metadata, so {Guard} hides no chunk for lack of it.")]
    private static partial void LogNoneUntagged(ILogger logger, string key, string guard);

    [LoggerMessage(EventId = 1068004, EventName = "untagged_chunks_count_unavailable", Level = LogLevel.Warning,
        Message = "{Guard} cannot count the stored chunks without '{Key}' metadata: {StoreType} does not " +
            "implement IChunkMetadataCountable. The guard still applies; only the count is missing.")]
    private static partial void LogCountUnavailable(ILogger logger, string guard, string key, string storeType);

    [LoggerMessage(EventId = 1068005, EventName = "untagged_chunks_count_failed", Level = LogLevel.Warning,
        Message = "{Guard} could not count the stored chunks without '{Key}' metadata. The guard still applies; " +
            "only the count is missing.")]
    private static partial void LogCountFailed(ILogger logger, Exception exception, string guard, string key);
}
