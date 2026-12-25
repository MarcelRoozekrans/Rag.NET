using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Jira;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IJiraApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(JiraSearchResult))]
internal sealed partial class JiraJsonContext : JsonSerializerContext;
