using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Xunit;
using ZeroAlloc.Rest.Attributes;
using ZeroAlloc.Results;

namespace Rag.NET.Testing;

/// <summary>
/// Checks a connector's source-generated <see cref="JsonSerializerContext"/> against the reflection
/// serializer it replaced (#1298). Linked into each connector's test project.
/// </summary>
internal static class JsonContextParity
{
    private static readonly JsonSerializerOptions Reflection = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary>
    /// Asserts that <paramref name="context"/> covers every request and response type of
    /// <typeparamref name="TApi"/>, that it writes every object in the request graphs as reflection
    /// does, and that it reads every object in the response graphs the same from a payload that
    /// leaves the optional members out. On .NET 10 the generated code assigns <c>init</c> members
    /// the payload does not have, which replaces a default such as <c>= []</c> with
    /// <see langword="null"/>; reflection, and .NET 11, keep the default.
    /// </summary>
    /// <typeparam name="TApi">The connector's ZeroAlloc.Rest client interface.</typeparam>
    /// <param name="context">The connector's context.</param>
    public static void AssertMatchesReflection<TApi>(JsonSerializerContext context)
    {
        var pending = new Queue<(Type Type, bool IsResponse)>(ApiTypes(typeof(TApi)));
        Assert.NotEmpty(pending);

        var seen = new HashSet<(Type, bool)>();
        var differences = new List<string>();
        while (pending.TryDequeue(out var item))
        {
            if (!seen.Add(item))
                continue;

            var (type, isResponse) = item;
            if (!context.Options.TryGetTypeInfo(type, out var generated))
            {
                differences.Add($"{type} is not in {context.GetType().Name}");
                continue;
            }

            var reflected = Reflection.GetTypeInfo(type);
            if (reflected.ElementType is { } element)
                pending.Enqueue((element, isResponse));
            if (reflected.Kind != JsonTypeInfoKind.Object)
                continue;

            foreach (var property in reflected.Properties)
                pending.Enqueue((property.PropertyType, isResponse));

            var payload = SparsePayload(reflected);
            var value = JsonSerializer.Deserialize(payload, reflected);
            var expected = JsonSerializer.Serialize(value, reflected);
            var actual = isResponse
                ? JsonSerializer.Serialize(JsonSerializer.Deserialize(payload, generated), reflected)
                : JsonSerializer.Serialize(value, generated);
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                differences.Add($"{type.Name} from {payload}: reflection {(isResponse ? "reads" : "writes")} "
                    + $"{expected}, the context {actual}");
            }
        }

        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    private static IEnumerable<(Type Type, bool IsResponse)> ApiTypes(Type api)
    {
        foreach (var method in api.GetMethods())
        {
            foreach (var parameter in method.GetParameters())
            {
                if (parameter.GetCustomAttribute<BodyAttribute>() is not null)
                    yield return (parameter.ParameterType, false);
            }

            // Task<Result<T, HttpError>>; a plain Task has no response type.
            if (method.ReturnType.IsGenericType
                && method.ReturnType.GetGenericArguments()[0] is { IsGenericType: true } result
                && result.GetGenericTypeDefinition() == typeof(Result<,>))
            {
                yield return (result.GetGenericArguments()[0], true);
            }
        }
    }

    /// <summary>
    /// Only the members the type requires, each at its default value, and an empty object for a
    /// <see cref="JsonElement"/>, whose default cannot be written.
    /// </summary>
    private static string SparsePayload(JsonTypeInfo info)
    {
        var payload = new JsonObject();
        foreach (var property in info.Properties)
        {
            var type = property.PropertyType;
            if (type == typeof(JsonElement))
            {
                payload[property.Name] = new JsonObject();
                continue;
            }

            if (!property.IsRequired)
                continue;

            payload[property.Name] = type.IsValueType
                ? JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, Reflection)
                : null;
        }

        return payload.ToJsonString();
    }
}
