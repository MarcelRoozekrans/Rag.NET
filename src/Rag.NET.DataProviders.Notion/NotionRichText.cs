using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Notion;

public sealed class NotionRichText
{
    [JsonPropertyName("plain_text")]
    public string PlainText { get; init => field = value ?? string.Empty; } = string.Empty;
}
