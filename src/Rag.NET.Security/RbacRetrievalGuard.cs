using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Telemetry;

namespace Rag.NET.Security;

/// <summary>
/// Filters retrieved chunks to those whose <c>allowed_roles</c> metadata intersects the caller's roles.
/// Chunks with no <c>allowed_roles</c> metadata are world-readable and pass through, unless
/// <see cref="RbacOptions.Untagged"/> is <see cref="UntaggedChunks.Deny"/>: then they reach no caller.
/// Pass-through (no allocation) when all chunks are public or none are filtered.
/// </summary>
public sealed partial class RbacRetrievalGuard : IRetrievalGuard
{
    private readonly ICallerContext callerContext;
    private readonly ILogger<RbacRetrievalGuard> _logger;
    private readonly bool _denyUntagged;

    /// <summary>Creates a guard that lets untagged chunks through for every caller.</summary>
    /// <param name="callerContext">Supplies the current caller's roles.</param>
    /// <param name="logger">Logs each filtered chunk; no logging when <see langword="null"/>.</param>
    public RbacRetrievalGuard(ICallerContext callerContext, ILogger<RbacRetrievalGuard>? logger = null)
        : this(callerContext, logger, new RbacOptions())
    {
    }

    /// <summary>Creates a guard that treats untagged chunks as <paramref name="options"/> says.</summary>
    /// <param name="callerContext">Supplies the current caller's roles.</param>
    /// <param name="logger">Logs each filtered chunk; no logging when <see langword="null"/>.</param>
    /// <param name="options">Chooses what happens to a chunk without <c>allowed_roles</c>.</param>
    public RbacRetrievalGuard(
        ICallerContext callerContext,
        ILogger<RbacRetrievalGuard>? logger,
        RbacOptions options)
    {
        ArgumentNullException.ThrowIfNull(callerContext);
        ArgumentNullException.ThrowIfNull(options);
        this.callerContext = callerContext;
        _logger = logger ?? NullLogger<RbacRetrievalGuard>.Instance;
        _denyUntagged = options.Untagged == UntaggedChunks.Deny;
    }

    public IReadOnlyList<SearchResult> Inspect(IReadOnlyList<SearchResult> results)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.security.guard");
        activity?.SetRagNetTag("ragnet.security.guard.type", "rbac");
        activity?.SetRagNetTag("ragnet.security.guard.action", "drop");

        var callerRoles = callerContext.GetRoles();

        List<SearchResult>? filtered = null;
        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            var tagged = result.Chunk.Metadata.TryGetValue(ReservedMetadataKeys.AllowedRoles, out var allowedRolesRaw);
            var hasAccess = tagged
                ? HasAnyRole(allowedRolesRaw.ToString(), callerRoles)
                : !_denyUntagged;

            if (!hasAccess)
            {
                if (!tagged)
                    LogUntaggedDenied(_logger, result.Chunk.DocumentId.Value);
                else
                    LogAccessDenied(_logger, result.Chunk.DocumentId.Value);
                if (filtered is null)
                {
                    filtered = new List<SearchResult>(i);
                    for (var j = 0; j < i; j++)
                        filtered.Add(results[j]);
                }
                continue;
            }

            filtered?.Add(result);
        }
        activity?.SetRagNetTag("ragnet.security.chunks.affected", results.Count - (filtered?.Count ?? results.Count));
        return filtered is not null ? filtered.AsReadOnly() : results;
    }

    private static bool HasAnyRole(string allowedRolesRaw, IReadOnlyList<string> callerRoles)
    {
        var allowedRoles = allowedRolesRaw.Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var callerRole in callerRoles)
        {
            foreach (var allowedRole in allowedRoles)
            {
                if (string.Equals(allowedRole, callerRole, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    [LoggerMessage(EventId = 277457468, EventName = "log_access_denied", Level = LogLevel.Warning,
        Message = "RBAC: chunk from '{DocumentId}' filtered — caller lacks required role.")]
    private static partial void LogAccessDenied(ILogger logger, string documentId);

    [LoggerMessage(EventId = 277457469, EventName = "log_untagged_denied", Level = LogLevel.Warning,
        Message = "RBAC: chunk from '{DocumentId}' filtered — it has no allowed_roles and untagged chunks are denied.")]
    private static partial void LogUntaggedDenied(ILogger logger, string documentId);
}
