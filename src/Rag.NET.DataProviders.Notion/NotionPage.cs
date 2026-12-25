using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Notion;

public sealed class NotionPage
{
    [JsonPropertyName("id")]
    public string Id { get; init => field = value ?? string.Empty; } = string.Empty;

    [JsonPropertyName("last_edited_time")]
    public string LastEditedTime { get; init => field = value ?? string.Empty; } = string.Empty;

    [JsonPropertyName("properties")]
    public IReadOnlyDictionary<string, NotionProperty> Properties { get; init => field = value ?? new Dictionary<string, NotionProperty>(StringComparer.Ordinal); } = new Dictionary<string, NotionProperty>(StringComparer.Ordinal);
}
