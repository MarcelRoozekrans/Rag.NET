using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rag.NET.DependencyInjection;

namespace Rag.NET.Telemetry;

/// <summary>
/// Puts the OpenTelemetry clients of Microsoft.Extensions.AI around the registered chat client and
/// embedding generator, on the <c>Rag.NET</c> source and meter, so a model call emits the
/// <c>chat</c> and <c>embeddings</c> spans of the GenAI semantic conventions (#1072).
/// </summary>
/// <remarks>
/// <para>
/// The span describes one call to the model, so the client goes directly around what the host
/// registered and every <c>Use*</c> decorator sits outside it: a call a budget refuses has no span,
/// the wait for a rate-limit permit does not count as model time, and each retry has its own span.
/// <see cref="ServiceDecorationHelper.Decorate{TService}"/> calls <see cref="Instrument{TService}"/>
/// first for that reason, and <c>AddRagNet</c> calls <see cref="InstrumentAll"/> last for a client
/// nothing decorated.
/// </para>
/// <para>
/// It is a registration of its own rather than something a decorator creates: the OpenTelemetry
/// clients own an <see cref="System.Diagnostics.ActivitySource"/> and a meter, which the container
/// has to dispose, per scope when the client is scoped.
/// </para>
/// </remarks>
internal static class ModelCallTelemetry
{
    /// <summary>Instruments both model surfaces, skipping one that is absent or already decorated.</summary>
    /// <param name="services">The collection the clients are registered in.</param>
    internal static void InstrumentAll(IServiceCollection services)
    {
        Instrument<IChatClient>(services);
        Instrument<IEmbeddingGenerator<string, Embedding<float>>>(services);
    }

    /// <summary>
    /// Instruments the last registration of <typeparamref name="TService"/> when it is a model
    /// surface that nothing in this library has decorated yet. Does nothing otherwise.
    /// </summary>
    /// <typeparam name="TService">The service type about to be decorated.</typeparam>
    /// <param name="services">The collection the service is registered in.</param>
    internal static void Instrument<TService>(IServiceCollection services)
        where TService : class
    {
        if (!ServiceDecorationHelper.IsRegistered<TService>(services)
            || ServiceDecorationHelper.IsDecorated<TService>(services))
        {
            return;
        }

        if (typeof(TService) == typeof(IChatClient))
        {
            ServiceDecorationHelper.DecorateDirectly<IChatClient>(services, Wrap);
        }
        else if (typeof(TService) == typeof(IEmbeddingGenerator<string, Embedding<float>>))
        {
            ServiceDecorationHelper.DecorateDirectly<IEmbeddingGenerator<string, Embedding<float>>>(services, Wrap);
        }
    }

    /// <summary>Puts the OpenTelemetry client around one chat client, unless it has one already.</summary>
    /// <param name="inner">The client, which the result never disposes.</param>
    /// <param name="serviceProvider">Where the logger comes from.</param>
    /// <returns>A client for the container to own.</returns>
    /// <remarks>
    /// A client the host instrumented already emits these spans, on the source the host chose. It is
    /// still returned through the non-owning wrapper: the container disposes what a factory returns,
    /// and it either does not own the inner client or disposes it already.
    /// </remarks>
    internal static IChatClient Wrap(IChatClient inner, IServiceProvider serviceProvider)
    {
        var borrowed = new NonOwningChatClient(inner);
        return inner.GetService(typeof(OpenTelemetryChatClient)) is not null
            ? borrowed
            : new OpenTelemetryChatClient(
                borrowed,
                serviceProvider.GetService<ILogger<OpenTelemetryChatClient>>(),
                RagTelemetrySource.Name);
    }

    private static IEmbeddingGenerator<string, Embedding<float>> Wrap(
        IEmbeddingGenerator<string, Embedding<float>> inner, IServiceProvider serviceProvider)
    {
        var borrowed = new NonOwningEmbeddingGenerator(inner);
        return inner.GetService(typeof(OpenTelemetryEmbeddingGenerator<string, Embedding<float>>)) is not null
            ? borrowed
            : new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(
                borrowed,
                serviceProvider.GetService<ILogger<OpenTelemetryEmbeddingGenerator<string, Embedding<float>>>>(),
                RagTelemetrySource.Name);
    }

    /// <summary>
    /// Keeps the disposal of the OpenTelemetry client, which disposes what it wraps, away from a
    /// client that belongs to the host or to another registration.
    /// </summary>
    private sealed class NonOwningChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        /// <inheritdoc/>
        protected override void Dispose(bool disposing) { /* the inner client is externally owned */ }
    }

    /// <inheritdoc cref="NonOwningChatClient"/>
    private sealed class NonOwningEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
        /// <inheritdoc/>
        protected override void Dispose(bool disposing) { /* the inner generator is externally owned */ }
    }
}
