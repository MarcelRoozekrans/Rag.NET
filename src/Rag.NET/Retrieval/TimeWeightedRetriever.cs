using System.Globalization;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Results;

namespace Rag.NET.Retrieval;

/// <summary>
/// <see cref="IRetriever"/> decorator that re-scores search results by multiplying each
/// similarity score by <c>e^(−λ × age_hours)</c>, where age is derived from
/// <c>chunk.Metadata["updated_at"]</c>, falling back to <c>chunk.Metadata["created_at"]</c> and
/// then <see cref="TimeWeightedOptions.FallbackMetadataKeys"/> (all written at ingest time by
/// <see cref="Rag.NET.Ingestion.Behaviors.MetadataBehavior"/> from
/// <see cref="Rag.NET.Models.DocumentMetadata.UpdatedAt"/>/<see cref="Rag.NET.Models.DocumentMetadata.CreatedAt"/>).
/// Results are re-sorted by the combined score before being returned. See
/// <see cref="ResolveTimestamp"/> for the exact precedence.
/// </summary>
/// <remarks>
/// This is <see cref="TimeWeightingMode.Score"/>. It passes a call through when that call is weighted by
/// rank, by <see cref="TimeWeightingMode.Rank"/> or <see cref="RetrievalOptions.TimeWeightingHalfLife"/>:
/// <see cref="Behaviors.TimeWeightingBehavior"/> in the retrieval pipeline does that.
/// </remarks>
public sealed class TimeWeightedRetriever : IRetriever
{
    /// <summary>Alias of the canonical constant — see <see cref="ReservedMetadataKeys.CreatedAt"/>.</summary>
    internal const string CreatedAtKey = ReservedMetadataKeys.CreatedAt;

    /// <summary>Alias of the canonical constant — see <see cref="ReservedMetadataKeys.UpdatedAt"/>.</summary>
    internal const string UpdatedAtKey = ReservedMetadataKeys.UpdatedAt;

    private readonly IRetriever _inner;
    private readonly TimeWeightedOptions _options;
    private readonly ILogger<TimeWeightedRetriever>? _logger;

    public TimeWeightedRetriever(
        IRetriever inner,
        TimeWeightedOptions options,
        ILogger<TimeWeightedRetriever>? logger = null)
    {
        _inner   = inner;
        _options = options;
        _logger  = logger;
    }

    public async Task<Result<IReadOnlyList<SearchResult>, RagError>> RetrieveAsync(
        string query,
        RetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effective = options ?? new RetrievalOptions();

        if (!effective.UseTimeWeighting || RankTimeWeighting.For(effective, _options) is not null)
            return await _inner.RetrieveAsync(query, effective, cancellationToken).ConfigureAwait(false);

        var result = await _inner.RetrieveAsync(query, effective, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
            return result;

        var now = DateTime.UtcNow;
        List<SearchResult> rescored = result.Value
            .Select(r => r with { Score = r.Score * ComputeDecay(r.Chunk, now) })
            .OrderByDescending(r => r.Score)
            .ToList();

        return Result<IReadOnlyList<SearchResult>, RagError>.Success(rescored);
    }

    private double ComputeDecay(TextChunk chunk, DateTime now)
    {
        var timestamp = ResolveTimestamp(chunk, _options.FallbackMetadataKeys, _logger);
        if (timestamp is null)
            return 1.0;

        var ageHours = Math.Max(0.0, (now - timestamp.Value).TotalHours);
        return Math.Exp(-RankTimeWeighting.RateOf(_options) * ageHours);
    }

    /// <summary>
    /// Resolution order: <see cref="UpdatedAtKey"/> → <see cref="CreatedAtKey"/> →
    /// <see cref="TimeWeightedOptions.FallbackMetadataKeys"/> → absent. Freshness is a
    /// last-changed question, so a dedicated modified timestamp outranks a creation timestamp,
    /// which in turn outranks any connector-specific fallback key.
    /// </summary>
    internal static DateTime? ResolveTimestamp(TextChunk chunk, IReadOnlyList<string> fallbackMetadataKeys, ILogger? logger)
    {
        if (TryResolveKey(chunk, UpdatedAtKey, logger, out var updatedAt))
            return updatedAt;

        if (TryResolveKey(chunk, CreatedAtKey, logger, out var createdAt))
            return createdAt;

        foreach (var key in fallbackMetadataKeys)
        {
            if (TryResolveKey(chunk, key, logger, out var fallback))
                return fallback;
        }

        return null;
    }

    /// <summary>
    /// Parses an ISO-8601 string to a UTC instant. A value with an offset is converted, and one
    /// without is read as UTC.
    /// </summary>
    /// <remarks>
    /// The age is taken against <see cref="DateTime.UtcNow"/>, which ignores <see cref="DateTime.Kind"/>.
    /// Parsing with <see cref="DateTimeStyles.RoundtripKind"/> returned a local time for a value with
    /// an offset, so the age was off by the machine's offset wherever it was not on UTC (#1114).
    /// </remarks>
    internal static bool TryParseTimestamp(string? raw, out DateTime utc)
    {
        if (DateTimeOffset.TryParse(
                raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            utc = parsed.UtcDateTime;
            return true;
        }

        utc = default;
        return false;
    }

    /// <summary>
    /// Looks up <paramref name="key"/> on <paramref name="chunk"/> and parses it. Returns
    /// <see langword="false"/> both when the key is absent and when its value fails to parse —
    /// either way, resolution must fall through to the next key in the order, not stop here.
    /// </summary>
    private static bool TryResolveKey(TextChunk chunk, string key, ILogger? logger, out DateTime timestamp)
    {
        timestamp = default;
        if (!chunk.Metadata.TryGetValue(key, out var raw))
            return false;

        // The framework writes these keys as ISO-8601 strings (see MetadataBehavior), but a
        // caller-supplied value may already be a typed date — honour it directly.
        if (raw.Kind == MetadataValueKind.DateTimeOffset)
        {
            timestamp = raw.DateTimeOffsetValue.UtcDateTime;
            return true;
        }

        if (raw.Kind == MetadataValueKind.String && TryParseTimestamp(raw.StringValue, out timestamp))
            return true;

        logger?.LogWarning("Chunk {DocumentId}[{ChunkIndex}] has unparseable \"{Key}\" value \"{Value}\"; skipping",
            chunk.DocumentId, chunk.ChunkIndex, key, raw);
        return false;
    }
}
