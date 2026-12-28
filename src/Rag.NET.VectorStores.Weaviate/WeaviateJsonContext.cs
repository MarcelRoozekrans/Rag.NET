using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.Weaviate;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IWeaviateApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WeaviateClass))]
[JsonSerializable(typeof(WeaviateProperty))]
[JsonSerializable(typeof(IReadOnlyList<WeaviateTenant>))]
[JsonSerializable(typeof(WeaviateBatchObjectsRequest))]
[JsonSerializable(typeof(WeaviateBatchDeleteRequest))]
[JsonSerializable(typeof(WeaviateGraphQlRequest))]
[JsonSerializable(typeof(IReadOnlyList<WeaviateBatchObjectResult>))]
[JsonSerializable(typeof(WeaviateBatchDeleteResponse))]
[JsonSerializable(typeof(WeaviateGraphQlResponse))]
// The values held by the object-typed properties dictionary. They are serialized by runtime type, which
// the generator cannot see.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
internal sealed partial class WeaviateJsonContext : JsonSerializerContext;
