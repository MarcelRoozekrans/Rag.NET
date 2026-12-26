using Microsoft.Extensions.AI;
using NSubstitute;

namespace Rag.NET.Tests.DependencyInjection;

/// <summary>
/// Finds the client a test registered behind the one the container resolves. <c>AddRagNet</c> puts
/// the OpenTelemetry client around it, so the two are different objects, and <c>GetService</c> is
/// how Microsoft.Extensions.AI reaches through a decorator.
/// </summary>
internal static class ClientIdentity
{
    private const string Key = "test-identity";

    /// <summary>Makes a substitute answer for itself under this helper's key.</summary>
    public static IChatClient Findable(this IChatClient client)
    {
        client.GetService(typeof(object), Key).Returns(client);
        return client;
    }

    /// <inheritdoc cref="Findable(IChatClient)"/>
    public static IEmbeddingGenerator<string, Embedding<float>> Findable(
        this IEmbeddingGenerator<string, Embedding<float>> generator)
    {
        generator.GetService(typeof(object), Key).Returns(generator);
        return generator;
    }

    /// <summary>The registered client behind <paramref name="resolved"/>.</summary>
    public static object? Registered(this IChatClient resolved) => resolved.GetService(typeof(object), Key);

    /// <inheritdoc cref="Registered(IChatClient)"/>
    public static object? Registered(this IEmbeddingGenerator<string, Embedding<float>> resolved) =>
        resolved.GetService(typeof(object), Key);
}
