using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Slack;

public sealed class SlackMessageList
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("messages")]
    public IList<SlackMessage> Messages
    {
        get;
        init
        {
            field = value ?? [];
            HasMessages = value is not null;
        }
    } = [];

    /// <summary>
    /// Whether the response carried <see cref="Messages"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasMessages { get; private set; }

    [JsonPropertyName("response_metadata")]
    public SlackCursor? ResponseMetadata { get; init; }
}
