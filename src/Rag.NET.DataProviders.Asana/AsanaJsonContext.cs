using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Asana;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IAsanaApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AsanaTaskList))]
internal sealed partial class AsanaJsonContext : JsonSerializerContext;
