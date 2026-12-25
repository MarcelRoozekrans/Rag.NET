using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Zendesk;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="IZendeskApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ZendeskIncrementalTicketResult))]
[JsonSerializable(typeof(ZendeskCommentPage))]
[JsonSerializable(typeof(ZendeskIncrementalArticleResult))]
internal sealed partial class ZendeskJsonContext : JsonSerializerContext;
