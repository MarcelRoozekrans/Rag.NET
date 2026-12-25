using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Linear;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="ILinearApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LinearGraphQlRequest))]
[JsonSerializable(typeof(LinearGraphQlResponse))]
internal sealed partial class LinearJsonContext : JsonSerializerContext;
