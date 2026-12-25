using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Linear;

/// <summary>Relay-style connection of an issue's comments.</summary>
public sealed class LinearCommentConnection
{
    private readonly IReadOnlyList<LinearComment>? _nodes;

    [JsonPropertyName("nodes")]
    public IReadOnlyList<LinearComment> Nodes { get => _nodes ?? []; init => _nodes = value; }

    /// <summary>
    /// Whether the response carried <see cref="Nodes"/>. Without it the issue's comments are
    /// unknown, not absent, so the issue must not be ingested as current.
    /// </summary>
    internal bool HasNodes => _nodes is not null;

    /// <summary>
    /// Only <c>hasNextPage</c> is selected — a true value means the issue has more comments
    /// than the fetched page and the entry is flagged <c>comments_truncated</c>.
    /// </summary>
    [JsonPropertyName("pageInfo")]
    public LinearPageInfo PageInfo { get; init => field = value ?? new(); } = new();
}
