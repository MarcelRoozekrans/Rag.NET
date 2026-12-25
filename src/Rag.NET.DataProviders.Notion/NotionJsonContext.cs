using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Notion;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="INotionApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(NotionSearchRequest))]
[JsonSerializable(typeof(NotionDatabaseQueryRequest))]
[JsonSerializable(typeof(NotionSearchResult))]
[JsonSerializable(typeof(NotionBlockList))]
internal sealed partial class NotionJsonContext : JsonSerializerContext;
