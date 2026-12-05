using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Security;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Security.Tests;

/// <summary>
/// The startup count of untagged chunks (#1068): what <c>UseRbac</c> and <c>UseTrustLevelGuard</c>
/// register, and what the check logs.
/// </summary>
public class UntaggedChunkStartupCheckTests
{
    private readonly CapturingLoggerProvider _logs = new();

    private ServiceProvider Build(
        IVectorStore store, Action<IRagBuilder> configure, Action<IServiceCollection>? before = null)
    {
        var services = new ServiceCollection();
        before?.Invoke(services);
        services.AddLogging(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton(store);
        services.AddSingleton(Substitute.For<ICallerContext>());
        services.AddRagNet(configure);
        return services.BuildServiceProvider();
    }

    private static async Task<InMemoryVectorStore> StoreAsync(int untagged, int tagged)
    {
        var store = new InMemoryVectorStore();
        var chunks = new List<EmbeddedChunk>();
        for (var i = 0; i < untagged + tagged; i++)
        {
            var metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
            if (i >= untagged)
            {
                metadata["allowed_roles"] = "hr";
                metadata["trust_level"] = "internal";
            }
            chunks.Add(new EmbeddedChunk
            {
                Chunk = new TextChunk { Text = "t", DocumentId = new DocumentId("d"), ChunkIndex = i, Metadata = metadata },
                Embedding = new float[] { 1f },
            });
        }
        await store.StoreAsync(chunks, TestContext.Current.CancellationToken);
        return store;
    }

    private static async Task RunChecksAsync(ServiceProvider sp)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var hosted in sp.GetServices<IHostedService>())
        {
            await hosted.StartAsync(ct);
            if (hosted is BackgroundService { ExecuteTask: { } running })
                await running;
            await hosted.StopAsync(ct);
        }
    }

    private static bool IsStartupCheck(IHostedService hosted) =>
        string.Equals(hosted.GetType().Name, "UntaggedChunkStartupCheck", StringComparison.Ordinal);

    private IReadOnlyList<(LogLevel Level, string Message)> CheckLogs() =>
        _logs.Entries.Where(e => e.Category.EndsWith("UntaggedChunkStartupCheck", StringComparison.Ordinal))
            .Select(e => (e.Level, e.Message)).ToList();

    // AddRagNet always registers a keyword index, which the check counts too (#1166); these are the
    // vector store's entries alone.
    private IReadOnlyList<(LogLevel Level, string Message)> StoreLogs() =>
        CheckLogs().Where(e => !IsIndexEntry(e)).ToList();

    private IReadOnlyList<(LogLevel Level, string Message)> IndexLogs() =>
        CheckLogs().Where(IsIndexEntry).ToList();

    private static bool IsIndexEntry((LogLevel Level, string Message) entry) =>
        entry.Message.Contains("keyword index", StringComparison.Ordinal);

    private static TextChunk IndexChunk(int index, bool tagged)
    {
        var metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        if (tagged)
            metadata["allowed_roles"] = "hr";
        return new TextChunk { Text = "t", DocumentId = new DocumentId("d"), ChunkIndex = index, Metadata = metadata };
    }

    [Fact]
    public async Task UseRbac_WithDeny_WarnsWithTheCountOfChunksWithoutAllowedRoles()
    {
        using var store = await StoreAsync(untagged: 2, tagged: 1);
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("2 stored chunks", entry.Message, StringComparison.Ordinal);
        Assert.Contains("'allowed_roles'", entry.Message, StringComparison.Ordinal);
        Assert.Contains("UseRbac", entry.Message, StringComparison.Ordinal);
        Assert.Contains("no caller", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UseRbac_WithoutAChoice_WarnsThatVersionFourDeniesThem()
    {
        using var store = await StoreAsync(untagged: 3, tagged: 0);
        await using var sp = Build(store, rag => rag.UseRbac());

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("3 stored chunks", entry.Message, StringComparison.Ordinal);
        Assert.Contains("4.0", entry.Message, StringComparison.Ordinal);
        Assert.Contains("Untagged", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitAllowOnBothGuards_RegistersNoCheck()
    {
        using var store = await StoreAsync(untagged: 3, tagged: 0);
        await using var sp = Build(store, rag => rag
            .UseRbac(o => o.Untagged = UntaggedChunks.Allow)
            .UseTrustLevelGuard(o => o.Untagged = UntaggedChunks.Allow));

        Assert.DoesNotContain(sp.GetServices<IHostedService>(), IsStartupCheck);
    }

    [Fact]
    public async Task UseTrustLevelGuard_WithDeny_WarnsWithTheCountOfChunksWithoutTrustLevel()
    {
        using var store = await StoreAsync(untagged: 4, tagged: 1);
        await using var sp = Build(store, rag => rag.UseTrustLevelGuard(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("4 stored chunks", entry.Message, StringComparison.Ordinal);
        Assert.Contains("'trust_level'", entry.Message, StringComparison.Ordinal);
        Assert.Contains("untrusted", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BothGuards_OneHostedServiceLogsOneEntryPerKey()
    {
        using var store = await StoreAsync(untagged: 1, tagged: 0);
        await using var sp = Build(store, rag => rag
            .UseRbac(o => o.Untagged = UntaggedChunks.Deny)
            .UseRbac(o => o.Untagged = UntaggedChunks.Deny)
            .UseTrustLevelGuard(o => o.Untagged = UntaggedChunks.Deny));

        Assert.Single(sp.GetServices<IHostedService>(), IsStartupCheck);
        await RunChecksAsync(sp);

        var logs = StoreLogs();
        Assert.Equal(2, logs.Count);
        Assert.Contains(logs, e => e.Message.Contains("'allowed_roles'", StringComparison.Ordinal));
        Assert.Contains(logs, e => e.Message.Contains("'trust_level'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoUntaggedChunks_LogsInformationOnly()
    {
        using var store = await StoreAsync(untagged: 0, tagged: 2);
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Equal(LogLevel.Information, entry.Level);
    }

    [Fact]
    public async Task StoreWithoutTheCapability_WarnsThatNoCountIsAvailable()
    {
        await using var sp = Build(new PlainStore(), rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(nameof(PlainStore), entry.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IChunkMetadataCountable), entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecoratedStore_NamesTheInnerStore()
    {
        var decorated = Substitute.For<IVectorStore, IChunkMetadataCountable, IVectorStoreDecorator>();
        ((IChunkMetadataCountable)decorated).SupportsMetadataCount.Returns(false);
        ((IVectorStoreDecorator)decorated).InnerStoreType.Returns(typeof(PlainStore));
        await using var sp = Build(decorated, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Contains(nameof(PlainStore), entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailingCount_LogsAWarningAndDoesNotFaultTheHost()
    {
        var store = Substitute.For<IVectorStore, IChunkMetadataCountable>();
        ((IChunkMetadataCountable)store).SupportsMetadataCount.Returns(true);
        ((IChunkMetadataCountable)store)
            .CountChunksMissingKeyAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, MetadataValue>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("store is down"));
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(StoreLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("store is down", _logs.Entries.Single(e => e.Level == LogLevel.Warning).Exception?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_DoesNotWaitForTheCount_AndStopAsyncCancelsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var countStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IVectorStore, IChunkMetadataCountable>();
        ((IChunkMetadataCountable)store).SupportsMetadataCount.Returns(true);
        ((IChunkMetadataCountable)store)
            .CountChunksMissingKeyAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, MetadataValue>?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                countStarted.SetResult();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return 0L;
            });
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));
        var hosted = Assert.Single(sp.GetServices<IHostedService>(), IsStartupCheck);

        await hosted.StartAsync(ct);
        await countStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await hosted.StopAsync(ct);

        var execute = Assert.IsAssignableFrom<BackgroundService>(hosted).ExecuteTask!;
        Assert.True(execute.IsCompleted);
        Assert.Empty(CheckLogs());
    }

    [Fact]
    public async Task RegisteredIndex_WithUntaggedChunks_LogsASecondEntryNamingTheIndex()
    {
        using var store = await StoreAsync(untagged: 0, tagged: 2);
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));
        var index = sp.GetRequiredService<IBm25Index>();
        index.Add(IndexChunk(0, tagged: false));
        index.Add(IndexChunk(1, tagged: false));
        index.Add(IndexChunk(2, tagged: true));

        await RunChecksAsync(sp);

        Assert.Equal(LogLevel.Information, Assert.Single(StoreLogs()).Level);
        var entry = Assert.Single(IndexLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("2 chunks", entry.Message, StringComparison.Ordinal);
        Assert.Contains("'allowed_roles'", entry.Message, StringComparison.Ordinal);
        Assert.Contains("InMemoryBm25Index", entry.Message, StringComparison.Ordinal);
        Assert.Contains("no caller", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisteredIndex_WithoutAChoice_WarnsThatVersionFourDeniesThem()
    {
        using var store = await StoreAsync(untagged: 0, tagged: 1);
        await using var sp = Build(store, rag => rag.UseRbac());
        sp.GetRequiredService<IBm25Index>().Add(IndexChunk(0, tagged: false));

        await RunChecksAsync(sp);

        var entry = Assert.Single(IndexLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("1 chunks", entry.Message, StringComparison.Ordinal);
        Assert.Contains("4.0", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyIndex_LogsTheInformationalEntry()
    {
        using var store = await StoreAsync(untagged: 1, tagged: 0);
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var entry = Assert.Single(IndexLogs());
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("InMemoryBm25Index", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BothGuards_LogOneIndexEntryPerKey()
    {
        using var store = await StoreAsync(untagged: 0, tagged: 1);
        await using var sp = Build(store, rag => rag
            .UseRbac(o => o.Untagged = UntaggedChunks.Deny)
            .UseTrustLevelGuard(o => o.Untagged = UntaggedChunks.Deny));

        await RunChecksAsync(sp);

        var logs = IndexLogs();
        Assert.Equal(2, logs.Count);
        Assert.Contains(logs, e => e.Message.Contains("'allowed_roles'", StringComparison.Ordinal));
        Assert.Contains(logs, e => e.Message.Contains("'trust_level'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IndexThatCannotCount_LogsNoIndexEntry()
    {
        using var store = await StoreAsync(untagged: 1, tagged: 0);
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny),
            services => services.AddSingleton(Substitute.For<IBm25Index>()));

        await RunChecksAsync(sp);

        Assert.Single(StoreLogs());
        Assert.Empty(IndexLogs());
    }

    [Fact]
    public async Task FailingIndexCount_LogsAWarningNamingTheIndexAndDoesNotFaultTheHost()
    {
        var index = Substitute.For<IBm25Index, IChunkMetadataCountable>();
        ((IChunkMetadataCountable)index).SupportsMetadataCount.Returns(true);
        ((IChunkMetadataCountable)index)
            .CountChunksMissingKeyAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, MetadataValue>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("index is down"));
        using var store = await StoreAsync(untagged: 1, tagged: 0);
        await using var sp = Build(store, rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny),
            services => services.AddSingleton(index));

        await RunChecksAsync(sp);

        var entry = Assert.Single(IndexLogs());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(index.GetType().Name, entry.Message, StringComparison.Ordinal);
        Assert.Contains(_logs.Entries, e => string.Equals(e.Exception?.Message, "index is down", StringComparison.Ordinal));
    }

    private sealed class PlainStore : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, Rag.NET.Models.Options.SearchOptions options,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>([]);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries)
                    owner.Entries.Add((category, logLevel, formatter(state, exception), exception));
            }
        }
    }
}
