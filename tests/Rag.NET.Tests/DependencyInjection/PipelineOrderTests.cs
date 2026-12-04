using Rag.NET.Storage;
using Rag.NET.Pipeline;
using Rag.NET.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Xunit;

namespace Rag.NET.Tests.DependencyInjection;

/// <summary>
/// The 3.x step of issue #1102: hooks that see the final chain, <c>Move</c>, <c>TryAdd</c> and
/// <c>TryReplace</c>, and a warning for every anchor that misses.
/// </summary>
/// <remarks>
/// <c>AddRagNet</c>'s <c>ingestion:</c> and <c>retrieval:</c> delegates run before
/// <c>configure</c>, so they cannot reach a behaviour a <c>Use*</c> call places. An anchor that
/// misses used to append innermost or do nothing without a word. 4.0 makes both strict; until then
/// the hooks are the way to see the final chain, and each miss is logged. See
/// <c>docs/plans/2026-12-03-next-major-design.md</c>.
/// </remarks>
public sealed class PipelineOrderTests
{
    [Fact]
    public void ConfigureIngestionPipeline_RunsAfterConfigure_AndSeesWhatItPlaced()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag =>
        {
            rag.ConfigureIngestionPipeline(p => p.Replace<FirstIngestion, SecondIngestion>());
            rag.Services.RagIngestionPipeline("test").Add<FirstIngestion>(after: typeof(EmbeddingBehavior));
        });

        var types = services.RagIngestionPipeline("test").GetBehaviorTypes();

        Assert.DoesNotContain(typeof(FirstIngestion), types);
        Assert.Equal(types.ToList().IndexOf(typeof(EmbeddingBehavior)) + 1, types.ToList().IndexOf(typeof(SecondIngestion)));
    }

    [Fact]
    public void ConfigureRetrievalPipeline_RunsAfterConfigure_AndSeesWhatItPlaced()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag =>
        {
            rag.ConfigureRetrievalPipeline(p => p.Replace<FirstRetrieval, SecondRetrieval>());
            rag.Services.RagRetrievalPipeline("test").Add<FirstRetrieval>(before: typeof(RerankingBehavior));
        });

        var types = services.RagRetrievalPipeline("test").GetBehaviorTypes();

        Assert.DoesNotContain(typeof(FirstRetrieval), types);
        Assert.Equal(types.ToList().IndexOf(typeof(RerankingBehavior)) - 1, types.ToList().IndexOf(typeof(SecondRetrieval)));
    }

    [Fact]
    public void Hooks_RunInTheOrderTheyWereRegistered()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag
            .ConfigureRetrievalPipeline(p => p.Add<FirstRetrieval>(before: typeof(RerankingBehavior)))
            .ConfigureRetrievalPipeline(p => p.Add<SecondRetrieval>(after: typeof(FirstRetrieval))));

        var types = services.RagRetrievalPipeline("test").GetBehaviorTypes().ToList();

        Assert.Equal(types.IndexOf(typeof(FirstRetrieval)) + 1, types.IndexOf(typeof(SecondRetrieval)));
    }

    [Fact]
    public void Move_PlacesABehaviourThatIsAlreadyInTheChain()
    {
        var builder = new IngestionPipelineBuilder()
            .Add<FirstIngestion>(after: typeof(EmbeddingBehavior))
            .Move<FirstIngestion>(after: typeof(ParseBehavior));

        var types = builder.GetBehaviorTypes().ToList();

        Assert.Single(types, typeof(FirstIngestion));
        Assert.Equal(types.IndexOf(typeof(ParseBehavior)) + 1, types.IndexOf(typeof(FirstIngestion)));
    }

    [Fact]
    public void Move_InsertsABehaviourThatIsNotInTheChain()
    {
        var builder = new RetrievalPipelineBuilder().Move<FirstRetrieval>(before: typeof(RerankingBehavior));

        var types = builder.GetBehaviorTypes().ToList();

        Assert.Equal(types.IndexOf(typeof(RerankingBehavior)) - 1, types.IndexOf(typeof(FirstRetrieval)));
    }

    [Fact]
    public void Move_ToAMissingAnchor_LeavesTheBehaviourWhereItWas()
    {
        var builder = new RetrievalPipelineBuilder()
            .Add<FirstRetrieval>(before: typeof(RerankingBehavior))
            .Move<FirstRetrieval>(after: typeof(SecondRetrieval));

        var types = builder.GetBehaviorTypes().ToList();

        Assert.Equal(types.IndexOf(typeof(RerankingBehavior)) - 1, types.IndexOf(typeof(FirstRetrieval)));
    }

    [Fact]
    public void TryAdd_WithAMissingAnchor_ChangesNothingAndLogsNothing()
    {
        var builder = new IngestionPipelineBuilder();
        var before = builder.GetBehaviorTypes().ToList();

        builder.TryAdd<FirstIngestion>(after: typeof(SecondIngestion));

        Assert.Equal(before, builder.GetBehaviorTypes());
        Assert.Empty(BuildAndCollectWarnings(builder));
    }

    [Fact]
    public void TryAdd_WithAPresentAnchor_InsertsLikeAdd()
    {
        var builder = new RetrievalPipelineBuilder().TryAdd<FirstRetrieval>(before: typeof(RerankingBehavior));

        var types = builder.GetBehaviorTypes().ToList();

        Assert.Equal(types.IndexOf(typeof(RerankingBehavior)) - 1, types.IndexOf(typeof(FirstRetrieval)));
    }

    [Fact]
    public void TryReplace_OfAMissingType_ChangesNothingAndLogsNothing()
    {
        var builder = new RetrievalPipelineBuilder();
        var before = builder.GetBehaviorTypes().ToList();

        builder.TryReplace<FirstRetrieval, SecondRetrieval>();

        Assert.Equal(before, builder.GetBehaviorTypes());
        Assert.Empty(BuildAndCollectWarnings(builder));
    }

    [Fact]
    public void Add_WithAMissingAnchor_LogsAWarningNamingBothTypes()
    {
        var builder = new IngestionPipelineBuilder().Add<FirstIngestion>(after: typeof(SecondIngestion));

        var warning = Assert.Single(BuildAndCollectWarnings(builder));

        Assert.Contains(nameof(FirstIngestion), warning, StringComparison.Ordinal);
        Assert.Contains(nameof(SecondIngestion), warning, StringComparison.Ordinal);
        Assert.Contains("4.0", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_WithBothAnchors_LogsAWarning()
    {
        var builder = new RetrievalPipelineBuilder()
            .Add<FirstRetrieval>(after: typeof(MmrBehavior), before: typeof(RerankingBehavior));

        var warning = Assert.Single(BuildAndCollectWarnings(builder));

        Assert.Contains(nameof(FirstRetrieval), warning, StringComparison.Ordinal);
        Assert.Contains("before", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Replace_OfAMissingType_LogsAWarning()
    {
        var builder = new RetrievalPipelineBuilder().Replace<FirstRetrieval, SecondRetrieval>();

        var warning = Assert.Single(BuildAndCollectWarnings(builder));

        Assert.Contains(nameof(FirstRetrieval), warning, StringComparison.Ordinal);
        Assert.Contains("TryReplace", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Move_ToAMissingAnchor_LogsAWarning()
    {
        var builder = new IngestionPipelineBuilder().Move<FirstIngestion>(before: typeof(SecondIngestion));

        var warning = Assert.Single(BuildAndCollectWarnings(builder));

        Assert.Contains(nameof(SecondIngestion), warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_LogsEachWarningOnce()
    {
        var builder = new IngestionPipelineBuilder().Add<FirstIngestion>(after: typeof(SecondIngestion));
        using var provider = ProviderWithFakeLogging(out var collector);

        _ = builder.Build(provider);
        _ = builder.Build(provider);

        Assert.Single(collector.GetSnapshot(), r => r.Level == LogLevel.Warning);
    }

    [Fact]
    public void DefaultAddRagNet_LogsNoPipelineWarning()
    {
        var services = new ServiceCollection();
        services.AddRagNet();

        Assert.Empty(BuildAndCollectWarnings(services.RagIngestionPipeline("test")));
        Assert.Empty(BuildAndCollectWarnings(services.RagRetrievalPipeline("test")));
    }

    /// <summary>
    /// The form the RAPTOR and GraphRAG guides taught: a delegate places a behaviour, and the
    /// <c>Use*</c> call's own <c>Add</c> then keeps the delegate's position. From 4.0 the delegate
    /// runs last and that <c>Add</c> throws, so 3.x says so.
    /// </summary>
    [Fact]
    public void AddOfABehaviourTheDelegatePlaced_LogsAWarningNamingMove()
    {
        var services = new ServiceCollection();
        services.AddRagNet(
            configure: rag => rag.Services.RagIngestionPipeline("UseSomething").Add<FirstIngestion>(after: typeof(EmbeddingBehavior)),
            ingestion: p => p.Add<FirstIngestion>(after: typeof(ParseBehavior)));

        var warning = Assert.Single(BuildAndCollectWarnings(services.RagIngestionPipeline("test")));

        Assert.Contains(nameof(FirstIngestion), warning, StringComparison.Ordinal);
        Assert.Contains("Move", warning, StringComparison.Ordinal);
        Assert.Contains("ConfigureIngestionPipeline", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AddOfABehaviourAnotherUseCallPlaced_LogsNothing()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag =>
        {
            rag.Services.RagRetrievalPipeline("UseSomething").Add<FirstRetrieval>(before: typeof(RerankingBehavior));
            rag.Services.RagRetrievalPipeline("UseSomething").Add<FirstRetrieval>(before: typeof(RerankingBehavior));
        });

        Assert.Empty(BuildAndCollectWarnings(services.RagRetrievalPipeline("test")));
    }

    [Fact]
    public void Move_WithBothAnchors_OfABehaviourNotInTheChain_LogsOneWarning()
    {
        var builder = new RetrievalPipelineBuilder()
            .Move<FirstRetrieval>(after: typeof(MmrBehavior), before: typeof(RerankingBehavior));

        Assert.Single(BuildAndCollectWarnings(builder));
    }

    [Fact]
    public void AHookThatThrowsInConfigure_FailsAddRagNet()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddRagNet(rag =>
            rag.ConfigureIngestionPipeline(_ => throw new InvalidOperationException("hook failed"))));

        Assert.Equal("hook failed", ex.Message);
    }

    /// <summary>
    /// A hook registered after <c>AddRagNet</c> returned runs at once, during registration, so it
    /// never runs inside <c>Build</c> and its failure reaches the code that registered it.
    /// </summary>
    [Fact]
    public void AHookRegisteredAfterAddRagNet_RunsAtOnce_AndThrowsToItsCaller()
    {
        var services = new ServiceCollection();
        services.AddRagNet();
        var rag = new RagBuilder(services);

        rag.ConfigureRetrievalPipeline(p => p.Add<FirstRetrieval>(before: typeof(RerankingBehavior)));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            rag.ConfigureRetrievalPipeline(_ => throw new InvalidOperationException("hook failed")));

        Assert.Contains(typeof(FirstRetrieval), services.RagRetrievalPipeline("test").GetBehaviorTypes());
        Assert.Equal("hook failed", ex.Message);
    }

    [Fact]
    public void AHookThatRegistersAnotherHook_RunsItAfterItself()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag.ConfigureRetrievalPipeline(p =>
        {
            rag.ConfigureRetrievalPipeline(q => q.Add<SecondRetrieval>(after: typeof(FirstRetrieval)));
            p.Add<FirstRetrieval>(before: typeof(RerankingBehavior));
        }));

        var types = services.RagRetrievalPipeline("test").GetBehaviorTypes().ToList();

        Assert.Equal(types.IndexOf(typeof(FirstRetrieval)) + 1, types.IndexOf(typeof(SecondRetrieval)));
    }

    /// <summary>
    /// Resolving both pipelines at once through the container must not deadlock when an ingestion
    /// behaviour depends on the retrieval pipeline.
    /// </summary>
    /// <remarks>
    /// The container holds a singleton's lock while its factory runs. A <c>Build</c> that took a
    /// lock of its own before resolving behaviours could take the two in opposite orders on two
    /// threads, which is what a build gate shared by both builders did. <c>Build</c> holds no lock
    /// while it resolves, so only the container's locks are involved.
    /// </remarks>
    [Fact]
    public async Task ResolvingBothPipelinesConcurrently_WithACrossDependentBehaviour_DoesNotDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new StubEmbeddingGenerator());
            services.AddSingleton<NeedsRetriever>();
            services.AddRagNet(rag => rag.ConfigureIngestionPipeline(p => p.Add<NeedsRetriever>(before: typeof(StorageBehavior))));
            await using var provider = services.BuildServiceProvider();
            using var start = new ManualResetEventSlim();

            var ingestion = Task.Run(() => { start.Wait(ct); return (object)provider.GetRequiredService<Pipeline<IngestionContext, IngestionResult>>(); }, ct);
            var retrieval = Task.Run(() => { start.Wait(ct); return (object)provider.GetRequiredService<Pipeline<RetrievalContext, IReadOnlyList<SearchResult>>>(); }, ct);
            start.Set();
            var both = Task.WhenAll(ingestion, retrieval);
            var finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(20), ct)) == both;

            Assert.True(finished, $"Resolving both pipelines at once deadlocked on attempt {attempt}.");
            await both;
        }
    }

    [Fact]
    public void GetBehaviorTypes_ReturnsASnapshot_ThatLaterChangesDoNotAlter()
    {
        var builder = new RetrievalPipelineBuilder();
        var before = builder.GetBehaviorTypes();
        var count = before.Count;

        builder.Add<FirstRetrieval>(before: typeof(RerankingBehavior));

        Assert.Equal(count, before.Count);
        Assert.DoesNotContain(typeof(FirstRetrieval), before);
        Assert.Contains(typeof(FirstRetrieval), builder.GetBehaviorTypes());
    }

    [Fact]
    public void AddFirst_FromManyThreadsAtOnce_InsertsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var builder = new RetrievalPipelineBuilder();
            using var barrier = new Barrier(8);
            var threads = new Thread[8];
            var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            for (var i = 0; i < threads.Length; i++)
            {
                // An exception escaping a raw thread ends the test host, so each worker keeps its
                // own and the test thread rethrows the first one after every worker has finished.
                threads[i] = new Thread(() =>
                {
                    try
                    {
                        barrier.SignalAndWait(ct);
                        builder.AddFirst<FirstRetrieval>();
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue(ex);
                    }
                });
                threads[i].Start();
            }

            foreach (var thread in threads)
            {
                thread.Join();
            }

            if (failures.TryDequeue(out var failure))
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }

            Assert.Single(builder.GetBehaviorTypes(), typeof(FirstRetrieval));
        }
    }

    [Fact]
    public void AddFirstOfABehaviourTheDelegatePlaced_LogsAWarningNamingMove()
    {
        var services = new ServiceCollection();
        services.AddRagNet(
            configure: rag => rag.Services.RagRetrievalPipeline("UseSomething").AddFirst<FirstRetrieval>(),
            retrieval: p => p.Add<FirstRetrieval>(before: typeof(RerankingBehavior)));

        var warning = Assert.Single(BuildAndCollectWarnings(services.RagRetrievalPipeline("test")));

        Assert.Contains(nameof(FirstRetrieval), warning, StringComparison.Ordinal);
        Assert.Contains("Move", warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// From 4.0, host code that adds a behaviour already in the chain throws; <c>Add</c> places new
    /// behaviours and <c>Move</c> places existing ones. 3.x warns when a hook does it.
    /// </summary>
    [Fact]
    public void AddInAHookOfABehaviourAlreadyInTheChain_LogsAWarningNamingMove()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag =>
        {
            rag.Services.RagIngestionPipeline("UseSomething").Add<FirstIngestion>(after: typeof(EmbeddingBehavior));
            rag.ConfigureIngestionPipeline(p => p.Add<FirstIngestion>(after: typeof(ParseBehavior)));
        });

        var warning = Assert.Single(BuildAndCollectWarnings(services.RagIngestionPipeline("test")));

        Assert.Contains(nameof(FirstIngestion), warning, StringComparison.Ordinal);
        Assert.Contains("Move", warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>TryAdd</c> adds a behaviour only when it is absent, so unlike <c>Add</c> it stays silent
    /// for one already in the chain, in 3.x and from 4.0.
    /// </summary>
    [Fact]
    public void TryAddInAHookOfABehaviourAlreadyInTheChain_ChangesNothingAndLogsNothing()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag =>
        {
            rag.Services.RagIngestionPipeline("UseSomething").Add<FirstIngestion>(after: typeof(EmbeddingBehavior));
            rag.ConfigureIngestionPipeline(p => p.TryAdd<FirstIngestion>().TryAdd<FirstIngestion>(after: typeof(ParseBehavior)));
        });
        var builder = services.RagIngestionPipeline("test");
        var types = builder.GetBehaviorTypes().ToList();

        Assert.Equal(types.IndexOf(typeof(EmbeddingBehavior)) + 1, types.IndexOf(typeof(FirstIngestion)));
        Assert.Empty(BuildAndCollectWarnings(builder));
    }

    /// <summary>
    /// A warning recorded after a build, by a hook registered late, is logged on the next build;
    /// a pipeline already built is not rebuilt.
    /// </summary>
    [Fact]
    public void AWarningRecordedAfterABuild_IsLoggedOnTheNextBuild()
    {
        var builder = new IngestionPipelineBuilder();
        using var provider = ProviderWithFakeLogging(out var collector);
        _ = builder.Build(provider);

        builder.Add<FirstIngestion>(after: typeof(SecondIngestion));
        Assert.Empty(Warnings(collector));

        _ = builder.Build(provider);
        Assert.Single(Warnings(collector));
    }

    [Fact]
    public void AddInAHookOfANewBehaviour_LogsNothing()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag.ConfigureIngestionPipeline(p => p.Add<FirstIngestion>(after: typeof(ParseBehavior))));

        Assert.Empty(BuildAndCollectWarnings(services.RagIngestionPipeline("test")));
    }

    [Fact]
    public void AddInADelegateOfABehaviourAlreadyInTheChain_LogsAWarningNamingMove()
    {
        var services = new ServiceCollection();
        services.AddRagNet(ingestion: p => p.Add<EmbeddingBehavior>(after: typeof(ParseBehavior)));

        var warning = Assert.Single(BuildAndCollectWarnings(services.RagIngestionPipeline("test")));

        Assert.Contains(nameof(EmbeddingBehavior), warning, StringComparison.Ordinal);
        Assert.Contains("Move", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AddFirstInADelegateOfABehaviourItAlreadyAdded_LogsAWarning()
    {
        var services = new ServiceCollection();
        services.AddRagNet(retrieval: p => p.AddFirst<FirstRetrieval>().AddFirst<FirstRetrieval>());

        var warning = Assert.Single(BuildAndCollectWarnings(services.RagRetrievalPipeline("test")));

        Assert.Contains("Move", warning, StringComparison.Ordinal);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static List<string> BuildAndCollectWarnings(IngestionPipelineBuilder builder)
    {
        using var provider = ProviderWithFakeLogging(out var collector);
        _ = builder.Build(provider);
        return Warnings(collector);
    }

    private static List<string> BuildAndCollectWarnings(RetrievalPipelineBuilder builder)
    {
        using var provider = ProviderWithFakeLogging(out var collector);
        _ = builder.Build(provider);
        return Warnings(collector);
    }

    private static List<string> Warnings(FakeLogCollector collector) =>
        collector.GetSnapshot().Where(r => r.Level == LogLevel.Warning).Select(r => r.Message).ToList();

    /// <summary>
    /// A provider that resolves every behaviour type to a pass-through, so <c>Build</c> can run
    /// over any chain without the services the real behaviours need.
    /// </summary>
    private static ServiceProvider ProviderWithFakeLogging(out FakeLogCollector collector)
    {
        var services = new ServiceCollection();
        services.AddFakeLogging();
        foreach (var type in new IngestionPipelineBuilder().GetBehaviorTypes()
            .Append(typeof(FirstIngestion)).Append(typeof(SecondIngestion)))
        {
            services.AddSingleton(type, static _ => new FirstIngestion());
        }

        foreach (var type in new RetrievalPipelineBuilder().GetBehaviorTypes()
            .Append(typeof(FirstRetrieval)).Append(typeof(SecondRetrieval)))
        {
            services.AddSingleton(type, static _ => new FirstRetrieval());
        }

        var provider = services.BuildServiceProvider();
        collector = provider.GetFakeLogCollector();
        return provider;
    }

    private class FirstIngestion : IIngestionBehavior
    {
        public ValueTask<IngestionResult> HandleAsync(
            IngestionContext ctx, CancellationToken ct,
            Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next) => next(ctx, ct);
    }

    private sealed class SecondIngestion : FirstIngestion;

    private class FirstRetrieval : IRetrievalBehavior
    {
        public ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
            RetrievalContext ctx, CancellationToken ct,
            Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next) => next(ctx, ct);
    }

    private sealed class SecondRetrieval : FirstRetrieval;

    private sealed class NeedsRetriever(IRetriever retriever) : IIngestionBehavior
    {
        public IRetriever Retriever { get; } = retriever;

        public ValueTask<IngestionResult> HandleAsync(
            IngestionContext ctx, CancellationToken ct,
            Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next) => next(ctx, ct);
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[] { 1f })]));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
