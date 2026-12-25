using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Zendesk;

/// <summary>Response from the Zendesk incremental tickets cursor endpoint.</summary>
public sealed class ZendeskIncrementalTicketResult
{
    private IReadOnlyList<ZendeskTicket>? _tickets;

    [JsonPropertyName("tickets")]
    public IReadOnlyList<ZendeskTicket> Tickets { get => _tickets ?? []; set => _tickets = value; }

    /// <summary>
    /// Whether the response carried <see cref="Tickets"/>. One without it says nothing about what the
    /// service holds, so a listing must fail on it rather than read it as empty.
    /// </summary>
    internal bool HasTickets => _tickets is not null;

    [JsonPropertyName("after_cursor")]
    public string? AfterCursor { get; set; }

    [JsonPropertyName("end_of_stream")]
    public bool EndOfStream { get; set; }

    [JsonPropertyName("end_time")]
    public long EndTime { get; set; }
}
