using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Notion;

public sealed class NotionSearchResult
{
    private readonly IReadOnlyList<NotionPage>? _results;

    [JsonPropertyName("results")]
    public IReadOnlyList<NotionPage> Results { get => _results ?? []; init => _results = value; }

    /// <summary>
    /// Whether the response carried <see cref="Results"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasResults => _results is not null;

    [JsonPropertyName("next_cursor")]
    public string? NextCursor { get; init; }

    [JsonPropertyName("has_more")]
    public bool HasMore { get; init; }
}
