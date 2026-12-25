using System.Text.Json.Serialization;

namespace Rag.NET.WebSearch.Tavily;

public sealed record TavilyResult
{
    [JsonPropertyName("title")]   public string Title   { get; init => field = value ?? ""; } = "";
    [JsonPropertyName("url")]     public string Url     { get; init => field = value ?? ""; } = "";
    [JsonPropertyName("content")] public string Content { get; init => field = value ?? ""; } = "";
    [JsonPropertyName("score")]   public double Score   { get; init; }
}
