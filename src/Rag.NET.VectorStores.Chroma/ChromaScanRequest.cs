using System.Text.Json.Serialization;

namespace Rag.NET.Chroma;

/// <summary>
/// One page of every record in a collection — Chroma's <c>/get</c> with no ids, a
/// <c>limit</c> and an <c>offset</c>. Used by the metadata count, which has to read each record's
/// metadata because Chroma's <c>where</c> has no operator for an absent key (#1162).
/// </summary>
/// <remarks>
/// Public only because the generated API client is: like the other request types, it is not meant
/// to be constructed by callers. A separate type from <see cref="ChromaGetRequest"/>, whose ids are required: a keyed fetch with
/// no ids would read the whole collection, and making them optional there would let that happen
/// by accident.
/// </remarks>
public sealed class ChromaScanRequest
{
    /// <summary>Records per page.</summary>
    [JsonPropertyName("limit")]
    public required int Limit { get; init; }

    /// <summary>Records to skip: the number already read.</summary>
    [JsonPropertyName("offset")]
    public required int Offset { get; init; }

    /// <summary>Requested payload sections, sent explicitly as on <see cref="ChromaGetRequest"/>.</summary>
    [JsonPropertyName("include")]
    public required IReadOnlyList<string> Include { get; init; }
}
