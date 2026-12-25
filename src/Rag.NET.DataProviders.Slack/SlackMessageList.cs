using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Slack;

public sealed class SlackMessageList
{
    private readonly IList<SlackMessage>? _messages;

    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("messages")]
    public IList<SlackMessage> Messages { get => _messages ?? []; init => _messages = value; }

    /// <summary>
    /// Whether the response carried <see cref="Messages"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasMessages => _messages is not null;

    [JsonPropertyName("response_metadata")]
    public SlackCursor? ResponseMetadata { get; init; }
}
