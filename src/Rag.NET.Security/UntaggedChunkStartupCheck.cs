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
/// <para>
/// <b>Counts the keyword index too (#1166).</b> An <see cref="IBm25Index"/> keeps its own copy of
/// each chunk's metadata, and keyword hits read it, so a store tagged without its index still
/// leaks or hides keyword hits. When the registered index implements
/// <see cref="IChunkMetadataCountable"/>, each key gets a second entry for it; an index that cannot
/// count gets none.
/// </para>
/// </remarks>
internal sealed partial class UntaggedChunkStartupCheck(
    IEnumerable<UntaggedChunkCheck> checks,
    IVectorStore? store,
    IBm25Index? keywordIndex,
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
                sp.GetService<IBm25Index>(),
                sp.GetService<ILogger<UntaggedChunkStartupCheck>>())));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave StartAsync before any store I/O, so the host does not wait for the count.
        await Task.Yield();

        var index = keywordIndex as IChunkMetadataCountable is { SupportsMetadataCount: true } countableIndex
            ? countableIndex
            : null;

        foreach (var check in checks.Distinct())
        {
            if (store is not null && !await CheckStoreAsync(store, check, stoppingToken).ConfigureAwait(false))
                return;

            if (index is not null && !await CheckIndexAsync(index, check, stoppingToken).ConfigureAwait(false))
                return;
        }
    }

    // Each returns false when the host is stopping, so the caller stops too.
    private async Task<bool> CheckStoreAsync(IVectorStore vectorStore, UntaggedChunkCheck check, CancellationToken stoppingToken)
    {
        if (vectorStore is not IChunkMetadataCountable { SupportsMetadataCount: true } countable)
        {
            var storeType = vectorStore is IVectorStoreDecorator decorator ? decorator.InnerStoreType : vectorStore.GetType();
            LogCountUnavailable(_logger, check.Guard, check.Key, storeType.Name);
            return true;
        }

        var (stopping, count, error) = await CountAsync(countable, check.Key, stoppingToken).ConfigureAwait(false);
        if (stopping)
            return false;

        if (error is not null)
            LogCountFailed(_logger, error, check.Guard, check.Key);
        else if (count == 0)
            LogNoneUntagged(_logger, check.Key, check.Guard);
        else if (check.Choice == UntaggedChunks.Deny)
            LogUntaggedDenied(_logger, count, check.Key, check.Guard, check.DenyEffect);
        else
            LogUntaggedNotChosen(_logger, count, check.Key, check.Guard);
        return true;
    }

    private async Task<bool> CheckIndexAsync(IChunkMetadataCountable index, UntaggedChunkCheck check, CancellationToken stoppingToken)
    {
        var indexType = keywordIndex!.GetType().Name;
        var (stopping, count, error) = await CountAsync(index, check.Key, stoppingToken).ConfigureAwait(false);
        if (stopping)
            return false;

        if (error is not null)
            LogIndexCountFailed(_logger, error, check.Guard, check.Key, indexType);
        else if (count == 0)
            LogIndexNoneUntagged(_logger, indexType, check.Key, check.Guard);
        else if (check.Choice == UntaggedChunks.Deny)
            LogIndexUntaggedDenied(_logger, count, indexType, check.Key, check.Guard, check.DenyEffect);
        else
            LogIndexUntaggedNotChosen(_logger, count, indexType, check.Key, check.Guard);
        return true;
    }

    private static async Task<(bool Stopping, long Count, Exception? Error)> CountAsync(
        IChunkMetadataCountable countable, string key, CancellationToken stoppingToken)
    {
        try
        {
            var count = await countable.CountChunksMissingKeyAsync(key, filter: null, stoppingToken).ConfigureAwait(false);
            return (false, count, null);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return (true, 0, null);
        }
#pragma warning disable CA1031 // A diagnostic must never take the host down; the warning carries the exception.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (false, 0, ex);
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

    [LoggerMessage(EventId = 1068006, EventName = "untagged_index_chunks_denied", Level = LogLevel.Warning,
        Message = "{Count} chunks in the keyword index {IndexType} have no '{Key}' metadata, and {Guard} with " +
            "Untagged = Deny {Effect}. ChunkMetadataTagger brings the index in line with the store.")]
    private static partial void LogIndexUntaggedDenied(
        ILogger logger, long count, string indexType, string key, string guard, string effect);

    [LoggerMessage(EventId = 1068007, EventName = "untagged_index_chunks_not_chosen", Level = LogLevel.Warning,
        Message = "{Count} chunks in the keyword index {IndexType} have no '{Key}' metadata. {Guard} lets them " +
            "through today as keyword hits; Rag.NET 4.0 will deny them by default. Set Untagged to Allow or Deny " +
            "in the {Guard} options to choose; ChunkMetadataTagger brings the index in line with the store.")]
    private static partial void LogIndexUntaggedNotChosen(ILogger logger, long count, string indexType, string key, string guard);

    [LoggerMessage(EventId = 1068008, EventName = "untagged_index_chunks_none", Level = LogLevel.Information,
        Message = "No chunk in the keyword index {IndexType} lacks '{Key}' metadata, so {Guard} hides no keyword " +
            "hit for lack of it.")]
    private static partial void LogIndexNoneUntagged(ILogger logger, string indexType, string key, string guard);

    [LoggerMessage(EventId = 1068009, EventName = "untagged_index_chunks_count_failed", Level = LogLevel.Warning,
        Message = "{Guard} could not count the chunks without '{Key}' metadata in the keyword index {IndexType}. " +
            "The guard still applies; only the count is missing.")]
    private static partial void LogIndexCountFailed(
        ILogger logger, Exception exception, string guard, string key, string indexType);
}
