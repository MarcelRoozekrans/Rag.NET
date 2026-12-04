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
    public void AHookThatThrows_FailsEveryLaterBuildToo()
    {
        var services = new ServiceCollection();
        services.AddRagNet();
        var builder = services.RagIngestionPipeline("test");
        new RagBuilder(services).ConfigureIngestionPipeline(p =>
        {
            p.Replace<EmbeddingBehavior, FirstIngestion>();
            throw new InvalidOperationException("hook failed");
        });
        using var provider = ProviderWithFakeLogging(out _);

        var first = Assert.Throws<InvalidOperationException>(() => builder.Build(provider));
        var second = Assert.Throws<InvalidOperationException>(() => builder.Build(provider));

        Assert.Equal("hook failed", first.Message);
        Assert.Equal("hook failed", second.Message);
    }

    [Fact]
    public async Task Build_WaitsForAHookAnotherBuildIsRunning()
    {
        var services = new ServiceCollection();
        services.AddRagNet();
        var builder = services.RagRetrievalPipeline("test");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        new RagBuilder(services).ConfigureRetrievalPipeline(p =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            p.Add<FirstRetrieval>(before: typeof(RerankingBehavior));
        });
        using var provider = ProviderWithFakeLogging(out _);

        var first = Task.Run(() => builder.Build(provider), TestContext.Current.CancellationToken);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var second = Task.Run(() => builder.Build(provider), TestContext.Current.CancellationToken);
        var finishedEarly = await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken)) == second;
        release.Set();
        await Task.WhenAll(first, second);

        Assert.False(finishedEarly, "A second Build composed the chain while the first was still running a hook.");
        Assert.Contains(typeof(FirstRetrieval), builder.GetBehaviorTypes());
    }

    [Fact]
    public void Move_WithBothAnchors_OfABehaviourNotInTheChain_LogsOneWarning()
    {
        var builder = new RetrievalPipelineBuilder()
            .Move<FirstRetrieval>(after: typeof(MmrBehavior), before: typeof(RerankingBehavior));

        Assert.Single(BuildAndCollectWarnings(builder));
    }

    /// <summary>
    /// A hook on one builder that registers a hook on the other must not wait for a lock a
    /// concurrent build of that other builder holds while it runs its own hook.
    /// </summary>
    [Fact]
    public async Task HooksThatRegisterOnTheOtherBuilder_DoNotDeadlockConcurrentBuilds()
    {
        var services = new ServiceCollection();
        services.AddRagNet();
        var rag = new RagBuilder(services);
        var ingestion = services.RagIngestionPipeline("test");
        var retrieval = services.RagRetrievalPipeline("test");
        using var ingestionHookRunning = new ManualResetEventSlim();
        using var retrievalHookRunning = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        rag.ConfigureIngestionPipeline(_ =>
        {
            ingestionHookRunning.Set();
            retrievalHookRunning.Wait(TimeSpan.FromSeconds(2), ct);
            rag.ConfigureRetrievalPipeline(static _ => { });
        });
        rag.ConfigureRetrievalPipeline(_ =>
        {
            retrievalHookRunning.Set();
            ingestionHookRunning.Wait(TimeSpan.FromSeconds(2), ct);
            rag.ConfigureIngestionPipeline(static _ => { });
        });
        using var provider = ProviderWithFakeLogging(out _);

        var builds = Task.WhenAll(
            Task.Run(() => ingestion.Build(provider), ct),
            Task.Run(() => retrieval.Build(provider), ct));
        var finished = await Task.WhenAny(builds, Task.Delay(TimeSpan.FromSeconds(20), ct)) == builds;

        Assert.True(finished, "Two builds whose hooks register on each other's builder deadlocked.");
        await builds;
    }

    /// <summary>
    /// A hook that builds the other pipeline must not deadlock against a concurrent build of that
    /// pipeline whose own hook builds this one.
    /// </summary>
    [Fact]
    public async Task HooksThatBuildTheOtherPipeline_DoNotDeadlockConcurrentBuilds()
    {
        var services = new ServiceCollection();
        services.AddRagNet();
        var rag = new RagBuilder(services);
        var ingestion = services.RagIngestionPipeline("test");
        var retrieval = services.RagRetrievalPipeline("test");
        using var provider = ProviderWithFakeLogging(out _);
        using var ingestionHookRunning = new ManualResetEventSlim();
        using var retrievalHookRunning = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        rag.ConfigureIngestionPipeline(p =>
        {
            ingestionHookRunning.Set();
            retrievalHookRunning.Wait(TimeSpan.FromSeconds(2), ct);
            _ = retrieval.Build(provider);
        });
        rag.ConfigureRetrievalPipeline(p =>
        {
            retrievalHookRunning.Set();
            ingestionHookRunning.Wait(TimeSpan.FromSeconds(2), ct);
            _ = ingestion.Build(provider);
        });

        var builds = Task.WhenAll(
            Task.Run(() => ingestion.Build(provider), ct),
            Task.Run(() => retrieval.Build(provider), ct));
        var finished = await Task.WhenAny(builds, Task.Delay(TimeSpan.FromSeconds(20), ct)) == builds;

        Assert.True(finished, "Two builds whose hooks build each other's pipeline deadlocked.");
        await builds;
    }

    /// <summary>
    /// A hook that builds its own pipeline and catches the failure of a later hook must not let
    /// the outer build return the chain that failed hook left half changed.
    /// </summary>
    [Fact]
    public void AHookFailureCaughtInsideAnotherHook_StillFailsTheOuterBuild()
    {
        var services = new ServiceCollection();
        services.AddRagNet();
        var rag = new RagBuilder(services);
        var builder = services.RagIngestionPipeline("test");
        using var provider = ProviderWithFakeLogging(out _);
        rag.ConfigureIngestionPipeline(p =>
        {
            try
            {
                _ = p.Build(provider);
            }
            catch (InvalidOperationException)
            {
                // Swallowed on purpose: the outer build must still fail.
            }
        });
        rag.ConfigureIngestionPipeline(p =>
        {
            p.Replace<EmbeddingBehavior, FirstIngestion>();
            throw new InvalidOperationException("hook failed");
        });

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build(provider));

        Assert.Equal("hook failed", ex.Message);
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
}
