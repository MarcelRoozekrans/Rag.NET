using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models.Options;
using Rag.NET.Resilience;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.Tests.Telemetry;

/// <summary>
/// The model calls of a pipeline emit the GenAI spans of Microsoft.Extensions.AI on the
/// <c>Rag.NET</c> source, once each, however the client was registered (#1072).
/// </summary>
[Collection("Telemetry")]
public sealed class ModelCallTelemetryTests
{
    private static readonly string[] Texts = ["text"];

    [Fact]
    public async Task ChatClientRegisteredBeforeAddRagNet_EmitsOneChatSpan()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(new FakeChatClient());
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();

        var spans = await CaptureAsync(() => AskAsync(provider));

        var span = Assert.Single(spans);
        Assert.Equal("chat fake-model", span.DisplayName);
        Assert.Equal("chat", span.GetTagItem("gen_ai.operation.name"));
        Assert.Equal("fake-model", span.GetTagItem("gen_ai.request.model"));
    }

    [Fact]
    public async Task ChatSpan_DoesNotRecordThePromptOrTheAnswer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(new FakeChatClient());
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();

        var span = Assert.Single(await CaptureAsync(() => AskAsync(provider)));

        Assert.DoesNotContain(span.TagObjects, tag =>
            tag.Value?.ToString()?.Contains("secret", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task EmbeddingGeneratorRegisteredBeforeAddRagNet_EmitsOneEmbeddingsSpan()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new FakeEmbedder());
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();

        var spans = await CaptureAsync(() => EmbedAsync(provider));

        var span = Assert.Single(spans);
        Assert.Equal("embeddings fake-embedder", span.DisplayName);
        Assert.Equal("embeddings", span.GetTagItem("gen_ai.operation.name"));
    }

    [Fact]
    public async Task ClientRegisteredInsideConfigure_EmitsOneChatSpan()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag.Services.AddSingleton<IChatClient>(new FakeChatClient()));
        await using var provider = services.BuildServiceProvider();

        Assert.Single(await CaptureAsync(() => AskAsync(provider)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusedCall_EmitsNoChatSpan(bool registerInsideConfigure)
    {
        // The span describes a call to the model, so the budget decorator has to sit outside it
        // wherever the client was registered.
        var services = new ServiceCollection();
        if (!registerInsideConfigure)
            services.AddSingleton<IChatClient>(new FakeChatClient());
        services.AddRagNet(rag =>
        {
            if (registerInsideConfigure)
                rag.Services.AddSingleton<IChatClient>(new FakeChatClient());
            rag.UseCostBudgeting(o => o.DailyLimit = 0m);
        });
        await using var provider = services.BuildServiceProvider();

        var spans = await CaptureAsync(async () =>
            await Assert.ThrowsAnyAsync<Exception>(() => AskAsync(provider)));

        Assert.Empty(spans);
        Assert.IsType<CostTrackingChatClient>(provider.GetRequiredService<IChatClient>());
    }

    [Fact]
    public async Task StackedDecorators_EmitOneChatSpan()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(new FakeChatClient());
        services.AddRagNet(rag => rag
            .UseCostBudgeting(o => o.DailyLimit = 100m)
            .UseCallBudgets(o => o.MaxCallsPerQuery = 10));
        await using var provider = services.BuildServiceProvider();

        Assert.Single(await CaptureAsync(() => AskAsync(provider)));
    }

    [Fact]
    public async Task ClientTheHostInstrumented_IsNotInstrumentedAgain()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(
            new OpenTelemetryChatClient(new FakeChatClient(), sourceName: "Host.Source"));
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            _ => new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(new FakeEmbedder(), sourceName: "Host.Source"));
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();

        var spans = await CaptureAsync(async () =>
        {
            await AskAsync(provider);
            await EmbedAsync(provider);
        });

        Assert.Empty(spans);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientInstanceTheHostOwns_OutlivesTheContainer(bool instrumentedByHost)
    {
        // The container never disposes an instance registration, and the OpenTelemetry client
        // disposes what it wraps.
        var client = new FakeChatClient();
        var embedder = new FakeEmbedder();
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(
            instrumentedByHost ? new OpenTelemetryChatClient(client) : client);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            instrumentedByHost ? new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(embedder) : embedder);
        services.AddRagNet();

        await using (var provider = services.BuildServiceProvider())
        {
            await AskAsync(provider);
            await EmbedAsync(provider);
        }

        Assert.Equal(0, client.Disposals);
        Assert.Equal(0, embedder.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientTheContainerCreated_IsDisposedOnce(bool instrumentedByHost)
    {
        var client = new FakeChatClient();
        var embedder = new FakeEmbedder();
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(
            _ => instrumentedByHost ? new OpenTelemetryChatClient(client) : client);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            _ => instrumentedByHost ? new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(embedder) : embedder);
        services.AddRagNet();

        await using (var provider = services.BuildServiceProvider())
        {
            await AskAsync(provider);
            await EmbedAsync(provider);
        }

        Assert.Equal(1, client.Disposals);
        Assert.Equal(1, embedder.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedPipeline_InstrumentsTheClientItInherits(bool shared)
    {
        // A named pipeline receives the host's client at Get(name), long after AddRagNet returned.
        var services = new ServiceCollection();
        if (shared)
            services.AddRagNetShared(rag => rag.Services.AddSingleton<IChatClient>(new FakeChatClient()));
        else
            services.AddSingleton<IChatClient>(new FakeChatClient());
        services.AddRagNet("docs", rag =>
        {
            rag.Services.AddSingleton(Substitute.For<IVectorStore>());
            rag.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new FakeEmbedder());
        });
        await using var provider = services.BuildServiceProvider();
        var factory = (RagPipelineFactory)provider.GetRequiredService<IRagPipelineFactory>();
        _ = factory.Get("docs");

        Assert.Single(await CaptureAsync(() => AskAsync(factory.ProviderFor("docs"))));
    }

    [Fact]
    public async Task ScopedClient_StaysScoped()
    {
        var services = new ServiceCollection();
        services.AddScoped<IChatClient>(_ => new FakeChatClient());
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        Assert.Same(
            first.ServiceProvider.GetRequiredService<IChatClient>(),
            first.ServiceProvider.GetRequiredService<IChatClient>());
        Assert.NotSame(
            first.ServiceProvider.GetRequiredService<IChatClient>(),
            second.ServiceProvider.GetRequiredService<IChatClient>());
    }

    private static Task AskAsync(IServiceProvider provider) =>
        provider.GetRequiredService<IChatClient>().GetResponseAsync(
            "secret question", cancellationToken: TestContext.Current.CancellationToken);

    private static Task EmbedAsync(IServiceProvider provider) =>
        provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>().GenerateAsync(
            Texts, cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>Runs <paramref name="act"/> and returns the <c>Rag.NET</c> spans it emitted.</summary>
    private static async Task<IReadOnlyList<Activity>> CaptureAsync(Func<Task> act)
    {
        using var recorder = new SpanRecorder();
        await act();
        return recorder.Spans;
    }

    private sealed class FakeChatClient : IChatClient
    {
        private readonly ChatClientMetadata _metadata = new("fake", defaultModelId: "fake-model");

        public int Disposals { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "secret answer")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? _metadata : null;

        public void Dispose() => Disposals++;
    }

    private sealed class FakeEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly EmbeddingGeneratorMetadata _metadata = new("fake", defaultModelId: "fake-embedder");

        public int Disposals { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new[] { 1f })]));

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;

        public void Dispose() => Disposals++;
    }
}
