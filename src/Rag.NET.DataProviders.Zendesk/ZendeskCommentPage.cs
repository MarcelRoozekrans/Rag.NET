using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Zendesk;

/// <summary>Response from the Zendesk ticket comments endpoint.</summary>
public sealed class ZendeskCommentPage
{
    private IReadOnlyList<ZendeskComment>? _comments;

    [JsonPropertyName("comments")]
    public IReadOnlyList<ZendeskComment> Comments { get => _comments ?? []; set => _comments = value; }

    /// <summary>
    /// Whether the response carried <see cref="Comments"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasComments => _comments is not null;
}
