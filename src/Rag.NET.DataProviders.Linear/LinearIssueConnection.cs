using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Linear;

/// <summary>Relay-style connection returned by the issues query.</summary>
public sealed class LinearIssueConnection
{
    private readonly LinearPageInfo? _pageInfo;

    private readonly IReadOnlyList<LinearIssue>? _nodes;

    [JsonPropertyName("nodes")]
    public IReadOnlyList<LinearIssue> Nodes { get => _nodes ?? []; init => _nodes = value; }

    /// <summary>
    /// Whether the response carried <see cref="Nodes"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasNodes => _nodes is not null;

    [JsonPropertyName("pageInfo")]
    public LinearPageInfo PageInfo { get => _pageInfo ?? new(); init => _pageInfo = value; }

    /// <summary>
    /// Whether the response carried <see cref="PageInfo"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasPageInfo => _pageInfo is not null;
}
