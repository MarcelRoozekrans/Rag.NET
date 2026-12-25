using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Slack;

public sealed class SlackChannelList
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("channels")]
    public IList<SlackChannel> Channels
    {
        get;
        init
        {
            field = value ?? [];
            HasChannels = value is not null;
        }
    } = [];

    /// <summary>
    /// Whether the response carried <see cref="Channels"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasChannels { get; private set; }

    [JsonPropertyName("response_metadata")]
    public SlackCursor? ResponseMetadata { get; init; }
}
