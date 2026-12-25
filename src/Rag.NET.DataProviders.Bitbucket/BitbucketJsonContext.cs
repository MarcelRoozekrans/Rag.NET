using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Bitbucket;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IBitbucketApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BitbucketSourcePage))]
[JsonSerializable(typeof(BitbucketDiffstatPage))]
internal sealed partial class BitbucketJsonContext : JsonSerializerContext;
