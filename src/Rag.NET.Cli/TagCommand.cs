using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Cli;

/// <summary>
/// Runs the <c>tag</c> command: sets <c>allowed_roles</c> or <c>trust_level</c> on stored chunks
/// in place, through the store's <see cref="IChunkMetadataWritable"/> capability.
/// </summary>
/// <remarks>
/// It exists to prepare a corpus for deny-by-default: a chunk without <c>allowed_roles</c> is
/// hidden from every caller once untagged chunks are denied, and one without <c>trust_level</c> is
/// treated as untrusted. Only those two keys may be set, so the command can never touch a key the
/// pipeline owns, such as <c>document_id</c>. No embedding is recomputed.
/// </remarks>
internal static class TagCommand
{
    private static readonly string[] TrustLevels = ["internal", "external", "untrusted"];

    /// <summary>
    /// Turns the parsed command line into a <see cref="Request"/>, or explains why it cannot.
    /// </summary>
    /// <remarks>
    /// Runs before any configuration is read, so a usage error never depends on the environment.
    /// </remarks>
    public static bool TryCreateRequest(
        CliArguments.ParsedArguments parsed, out Request? request, out string? error)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        request = null;

        if (parsed.Positionals.Count != 1)
        {
            error = "'tag' takes exactly one <key>=<value>. Quote a value that contains spaces, " +
                "and give every --where a <key>=<value>.";
            return false;
        }

        if (!TrySplit(parsed.Positionals[0], out var key, out var rawValue))
        {
            error = $"'{parsed.Positionals[0]}' is not a <key>=<value>.";
            return false;
        }

        if (!TryNormaliseValue(key, rawValue, out var value, out error))
        {
            return false;
        }

        var where = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in parsed.Where)
        {
            if (!TrySplit(entry, out var whereKey, out var whereValue) || whereValue.Length == 0)
            {
                error = $"--where '{entry}' is not a <key>=<value> with a non-empty value.";
                return false;
            }

            if (!where.TryAdd(whereKey, whereValue))
            {
                error = $"--where names '{whereKey}' twice; every entry must match, so give it once.";
                return false;
            }
        }

        request = new Request(key, value, where, parsed.Overwrite, parsed.DryRun);
        error = null;
        return true;
    }

    /// <summary>
    /// Counts, or with <see cref="Request.DryRun"/> off sets, the chunks <paramref name="request"/>
    /// selects.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The store cannot set metadata; the message names the store and the capability.
    /// </exception>
    public static async Task<Outcome> RunAsync(IVectorStore store, Request request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);

        if (store is not IChunkMetadataWritable { SupportsMetadataWrite: true } writable)
        {
            var storeType = store is IVectorStoreDecorator decorator ? decorator.InnerStoreType : store.GetType();
            throw new InvalidOperationException(
                $"The configured vector store, {storeType.Name}, cannot set chunk metadata in place: it " +
                $"does not implement {nameof(IChunkMetadataWritable)}. Re-ingest with the metadata instead.");
        }

        IDictionary<string, MetadataValue>? filter = null;
        if (request.Where.Count > 0)
        {
            filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
            foreach (var (key, value) in request.Where)
                filter[key] = value;
        }

        var chunks = request.DryRun
            ? await writable.CountChunksToSetAsync(request.Key, request.Value, filter, request.Overwrite, cancellationToken)
                .ConfigureAwait(false)
            : await writable.SetChunkMetadataAsync(request.Key, request.Value, filter, request.Overwrite, cancellationToken)
                .ConfigureAwait(false);

        return new Outcome(request.Key, request.Value, request.Where, request.Overwrite, request.DryRun, chunks);
    }

    private static bool TrySplit(string token, out string key, out string value)
    {
        var separator = token.IndexOf('=', StringComparison.Ordinal);
        key = separator > 0 ? token[..separator].Trim() : string.Empty;
        value = separator > 0 ? token[(separator + 1)..].Trim() : string.Empty;
        return key.Length > 0;
    }

    private static bool TryNormaliseValue(string key, string rawValue, out string value, out string? error)
    {
        value = string.Empty;

        if (string.Equals(key, ReservedMetadataKeys.AllowedRoles, StringComparison.Ordinal))
        {
            // The RBAC guard splits on commas and trims, so store the list in that canonical form.
            var roles = rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (roles.Length == 0)
            {
                error = "allowed_roles needs at least one role, such as allowed_roles=hr or allowed_roles=hr,finance.";
                return false;
            }

            value = string.Join(',', roles);
            error = null;
            return true;
        }

        if (string.Equals(key, ReservedMetadataKeys.TrustLevel, StringComparison.Ordinal))
        {
            foreach (var level in TrustLevels)
            {
                if (string.Equals(level, rawValue, StringComparison.OrdinalIgnoreCase))
                {
                    value = level;
                    error = null;
                    return true;
                }
            }

            error = $"trust_level must be one of {string.Join(", ", TrustLevels)}; '{rawValue}' is not.";
            return false;
        }

        error = $"'tag' sets only {ReservedMetadataKeys.AllowedRoles} or {ReservedMetadataKeys.TrustLevel}, not '{key}'.";
        return false;
    }

    /// <summary>A validated <c>tag</c> command line.</summary>
    /// <param name="Key"><c>allowed_roles</c> or <c>trust_level</c>.</param>
    /// <param name="Value">The value to set, in canonical form.</param>
    /// <param name="Where">Exact-match filter entries; empty selects every chunk.</param>
    /// <param name="Overwrite">Whether a different existing value is replaced.</param>
    /// <param name="DryRun">Whether only to count.</param>
    public sealed record Request(
        string Key, string Value, IReadOnlyDictionary<string, string> Where, bool Overwrite, bool DryRun);

    /// <summary>What <c>tag</c> did: the request, and how many chunks changed or would change.</summary>
    public sealed record Outcome(
        string Key, string Value, IReadOnlyDictionary<string, string> Where, bool Overwrite, bool DryRun, long Chunks);
}
