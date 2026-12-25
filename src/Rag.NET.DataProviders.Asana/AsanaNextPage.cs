using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Asana;

public sealed class AsanaNextPage
{
    [JsonPropertyName("offset")]
    public string Offset { get; init => field = value ?? string.Empty; } = string.Empty;
}
