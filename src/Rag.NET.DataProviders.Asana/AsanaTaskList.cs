using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Asana;

public sealed class AsanaTaskList
{
    private readonly IReadOnlyList<AsanaTask>? _data;

    [JsonPropertyName("data")]
    public IReadOnlyList<AsanaTask> Data { get => _data ?? []; init => _data = value; }

    /// <summary>
    /// Whether the response carried <see cref="Data"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasData => _data is not null;

    [JsonPropertyName("next_page")]
    public AsanaNextPage? NextPage { get; init; }
}
