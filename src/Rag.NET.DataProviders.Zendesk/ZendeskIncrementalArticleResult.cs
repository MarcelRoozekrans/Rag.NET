using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Zendesk;

/// <summary>Response from the Zendesk incremental articles endpoint.</summary>
public sealed class ZendeskIncrementalArticleResult
{
    private IReadOnlyList<ZendeskArticle>? _articles;

    [JsonPropertyName("articles")]
    public IReadOnlyList<ZendeskArticle> Articles { get => _articles ?? []; set => _articles = value; }

    /// <summary>
    /// Whether the response carried <see cref="Articles"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasArticles => _articles is not null;

    [JsonPropertyName("end_time")]
    public long EndTime { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("next_page")]
    public string? NextPage { get; set; }
}
