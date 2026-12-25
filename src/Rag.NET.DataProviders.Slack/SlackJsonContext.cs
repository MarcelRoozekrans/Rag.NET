using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rag.NET.DataProviders.Slack;

/// <summary>
/// Source-generated JSON metadata for every request and response of <see cref="ISlackApi"/>, so
/// serialization needs no reflection. A type missing here throws at run time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SlackChannelList))]
[JsonSerializable(typeof(SlackMessageList))]
[JsonSerializable(typeof(SlackUserInfo))]
internal sealed partial class SlackJsonContext : JsonSerializerContext;
