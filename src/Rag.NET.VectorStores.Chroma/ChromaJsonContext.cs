using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.Chroma;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IChromaApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ChromaCreateCollectionRequest))]
[JsonSerializable(typeof(ChromaUpsertRequest))]
[JsonSerializable(typeof(ChromaQueryRequest))]
[JsonSerializable(typeof(ChromaGetRequest))]
[JsonSerializable(typeof(ChromaScanRequest))]
[JsonSerializable(typeof(ChromaDeleteRecordsRequest))]
[JsonSerializable(typeof(ChromaCollectionInfo))]
[JsonSerializable(typeof(ChromaQueryResponse))]
[JsonSerializable(typeof(ChromaGetResponse))]
[JsonSerializable(typeof(ChromaDeleteRecordsResponse))]
[JsonSerializable(typeof(JsonElement))]
// The values held by the object-typed metadata and where dictionaries. They are serialized by runtime type, which
// the generator cannot see.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(object[]))]
internal sealed partial class ChromaJsonContext : JsonSerializerContext;
