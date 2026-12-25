using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.WebSearch.Tavily;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="ITavilyApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(TavilySearchRequest))]
[JsonSerializable(typeof(TavilySearchResponse))]
internal sealed partial class TavilyJsonContext : JsonSerializerContext;
