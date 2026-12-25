using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Confluence;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IConfluenceApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ConfluencePageList))]
internal sealed partial class ConfluenceJsonContext : JsonSerializerContext;
