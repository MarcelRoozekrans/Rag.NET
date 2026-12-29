using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Storage;

/// <summary>
/// Counts, once at host start and without delaying it, the documents another embedding model
/// embedded and the stored chunks that name none, and logs what dense search does with them (#1104).
/// </summary>
/// <remarks>
/// Never fails the host: it resolves its services in the background, in a scope of its own, and
/// anything that throws there is a warning. Documents whose re-index did not finish are counted
/// apart. It needs a host, as every <see cref="IHostedService"/> does. The documents come from the version store, so a corpus RAPTOR tree, which has no stamp
/// there, is not counted.
/// </remarks>
internal sealed partial class EmbeddingModelStartupCheck(
    IServiceScopeFactory scopes, ILogger<EmbeddingModelStartupCheck>? logger) : BackgroundService
{
    private readonly ILogger _logger = logger ?? NullLogger<EmbeddingModelStartupCheck>.Instance;

    internal static void Register(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, EmbeddingModelStartupCheck>(
            static sp => new EmbeddingModelStartupCheck(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetService<ILogger<EmbeddingModelStartupCheck>>())));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave StartAsync before any I/O, so the host does not wait for it.
        await Task.Yield();

        try
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                await CheckAsync(scope.ServiceProvider, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
#pragma warning disable CA1031 // A diagnostic must never take the host down; the warning carries the exception.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCheckFailed(_logger, ex);
        }
    }

    private async Task CheckAsync(IServiceProvider services, CancellationToken ct)
    {
        var options = services.GetRequiredService<EmbeddingVersioningOptions>();
        var filtered = options.SearchActiveModelOnly;

        // An explicit id needs no embedder, and constructing one can load a model.
        var embedder = string.IsNullOrWhiteSpace(options.ModelId)
            ? services.GetService<IEmbeddingGenerator<string, Embedding<float>>>()
            : null;
        if (EmbeddingModelIdentity.Resolve(embedder, options, services.GetService<EmbeddingPurposeOptions>()) is not { } active)
        {
            if (filtered)
                LogSearchesWillFail(_logger);
            else
                LogModelUnknown(_logger);
            return;
        }

        // Separate, so that a version store that cannot be read does not hide the chunks.
        try
        {
            await CountOtherModelsAsync(services, active, filtered, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // As in ExecuteAsync.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCheckFailed(_logger, ex);
        }

        await CountUnstampedAsync(services.GetService<IVectorStore>(), filtered, ct).ConfigureAwait(false);
    }

    private async Task CountOtherModelsAsync(IServiceProvider services, string active, bool filtered, CancellationToken ct)
    {
        var all = await services.GetRequiredService<IEmbeddingVersionStore>().GetAllAsync(ct).ConfigureAwait(false);

        // They can hold vectors of two models, whatever model their stamp names (#1367).
        var recorded = all.Where(static r => !r.IsUnfinished).ToList();
        if (recorded.Count < all.Count)
            LogUnfinished(_logger, all.Count - recorded.Count, all.Count);

        var others = recorded
            .Where(r => !string.Equals(r.ModelId, active, StringComparison.Ordinal))
            .GroupBy(r => r.ModelId, StringComparer.Ordinal)
            .Select(g => (Model: g.Key, Count: g.Count()))
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Model, StringComparer.Ordinal)
            .ToList();
        if (others.Count == 0)
        {
            LogNoOtherModel(_logger, recorded.Count, active);
        }
        else
        {
            var count = others.Sum(g => g.Count);
            var perModel = string.Join(", ", others.Select(g => $"{g.Model}: {g.Count}"));
            if (filtered)
                LogOtherModelsHidden(_logger, count, recorded.Count, active, perModel);
            else
                LogOtherModelsSearched(_logger, count, recorded.Count, active, perModel);
        }
    }

    private async Task CountUnstampedAsync(IVectorStore? store, bool filtered, CancellationToken ct)
    {
        if (store is not IChunkMetadataCountable { SupportsMetadataCount: true } countable)
            return;

        long count;
        try
        {
            count = await countable.CountChunksMissingKeyAsync(ReservedMetadataKeys.EmbeddingModel, filter: null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // As in ExecuteAsync.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCountFailed(_logger, ex);
            return;
        }

        if (count == 0)
            return;

        if (filtered)
            LogUnstampedHidden(_logger, count);
        else
            LogUnstampedSearched(_logger, count);
    }

    [LoggerMessage(EventId = 1104001, EventName = "other_embedding_models_searched", Level = LogLevel.Warning,
        Message = "{Count} of {Total} documents were embedded with another model than the active '{ActiveModel}': {PerModel}. " +
            "Dense search compares their vectors with queries of the active model, and those scores mean nothing. " +
            "ReindexStaleAsync re-embeds them; until then SearchActiveModelOnly in UseEmbeddingVersioning keeps them out " +
            "of dense results. Rag.NET 4.0 turns it on by default.")]
    private static partial void LogOtherModelsSearched(ILogger logger, int count, int total, string activeModel, string perModel);

    [LoggerMessage(EventId = 1104002, EventName = "other_embedding_models_hidden", Level = LogLevel.Warning,
        Message = "{Count} of {Total} documents were embedded with another model than the active '{ActiveModel}': {PerModel}. " +
            "Dense search does not return them until ReindexStaleAsync has re-embedded them.")]
    private static partial void LogOtherModelsHidden(ILogger logger, int count, int total, string activeModel, string perModel);

    [LoggerMessage(EventId = 1104003, EventName = "other_embedding_models_none", Level = LogLevel.Information,
        Message = "All {Total} documents with a version stamp were embedded with the active model '{ActiveModel}'.")]
    private static partial void LogNoOtherModel(ILogger logger, int total, string activeModel);

    [LoggerMessage(EventId = 1104004, EventName = "chunks_without_embedding_model_searched", Level = LogLevel.Warning,
        Message = "{Count} stored chunks do not name the model that embedded them. Dense search returns them today; with " +
            "SearchActiveModelOnly, which Rag.NET 4.0 turns on by default, it will not. Stamp them with " +
            "StampStoredChunksAsync, or re-embed them with ReindexStaleAsync and IncludeUnstamped.")]
    private static partial void LogUnstampedSearched(ILogger logger, long count);

    [LoggerMessage(EventId = 1104005, EventName = "chunks_without_embedding_model_hidden", Level = LogLevel.Warning,
        Message = "{Count} stored chunks do not name the model that embedded them, so dense search does not return them. " +
            "Stamp them with StampStoredChunksAsync, or re-embed them with ReindexStaleAsync and IncludeUnstamped.")]
    private static partial void LogUnstampedHidden(ILogger logger, long count);

    [LoggerMessage(EventId = 1104006, EventName = "embedding_model_count_failed", Level = LogLevel.Warning,
        Message = "Could not count the stored chunks that do not name an embedding model. Only the count is missing.")]
    private static partial void LogCountFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1104007, EventName = "active_embedding_model_unknown_searches_fail", Level = LogLevel.Warning,
        Message = "SearchActiveModelOnly is on, but the embedding model identity is unresolvable, so every dense search " +
            "will fail. Set EmbeddingVersioningOptions.ModelId.")]
    private static partial void LogSearchesWillFail(ILogger logger);

    [LoggerMessage(EventId = 1104008, EventName = "active_embedding_model_unknown", Level = LogLevel.Information,
        Message = "The embedding model identity is unresolvable, so documents of another model cannot be counted. " +
            "Set EmbeddingVersioningOptions.ModelId.")]
    private static partial void LogModelUnknown(ILogger logger);

    [LoggerMessage(EventId = 1104010, EventName = "unfinished_reindex", Level = LogLevel.Warning,
        Message = "The re-index of {Count} of {Total} documents started and did not finish, or is still running. These documents can hold " +
            "vectors of two embedding models, or miss chunks, until ReindexStaleAsync has finished them.")]
    private static partial void LogUnfinished(ILogger logger, int count, int total);

    [LoggerMessage(EventId = 1104009, EventName = "embedding_model_check_failed", Level = LogLevel.Warning,
        Message = "Could not check which embedding models the stored documents were embedded with. Only this check is affected.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);
}
