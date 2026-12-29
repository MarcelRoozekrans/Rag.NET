using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.DependencyInjection;

/// <summary>
/// At host start <c>UseEmbeddingVersioning</c> reports how much another embedding model embedded, and
/// never stops the host (#1104).
/// </summary>
public sealed class EmbeddingModelStartupCheckTests : IDisposable
{
    private const string Active = "model-new";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ragnet-embver-check-{Guid.NewGuid():N}.db");
    private readonly InMemoryVectorStore _store = new();
    private readonly CapturedLogs _logs = new();

    public void Dispose()
    {
        _store.Dispose();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DocumentsOfOtherModels_AreCountedPerModel(bool filtered)
    {
        await RecordAsync(("a", "model-old"), ("b", "model-old"), ("c", "model-older"), ("d", Active));

        var warning = Assert.Single(await RunAsync(o => o.SearchActiveModelOnly = filtered), IsWarning).Message;

        Assert.Contains("3 of 4 documents", warning, StringComparison.Ordinal);
        Assert.Contains("model-old: 2, model-older: 1", warning, StringComparison.Ordinal);
        Assert.Contains($"'{Active}'", warning, StringComparison.Ordinal);
        Assert.Contains("ReindexStaleAsync", warning, StringComparison.Ordinal);
        Assert.Equal(!filtered, warning.Contains("SearchActiveModelOnly", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChunksWithoutAModel_AreCounted(bool filtered)
    {
        await RecordAsync(("a", Active));
        await StoreAsync(stamped: 1, unstamped: 2);

        var warning = Assert.Single(await RunAsync(o => o.SearchActiveModelOnly = filtered), IsWarning).Message;

        Assert.StartsWith("2 stored chunks", warning, StringComparison.Ordinal);
        Assert.Contains("StampStoredChunksAsync", warning, StringComparison.Ordinal);
        Assert.Equal(!filtered, warning.Contains("SearchActiveModelOnly", StringComparison.Ordinal));
    }

    /// <remarks>Its stamp names the model it was being moved to, whichever model is active now (#1367).</remarks>
    [Theory]
    [InlineData(Active)]
    [InlineData("model-old")]
    public async Task ADocumentWhoseReindexDidNotFinish_IsCountedApart(string model)
    {
        await RecordAsync(("a", Active));
        await new SqliteEmbeddingVersionStore(_dbPath).SetAsync("b", model, 0, TestContext.Current.CancellationToken);

        var logs = await RunAsync();

        var warning = Assert.Single(logs, IsWarning).Message;
        Assert.Contains("1 of 2 documents started and did not finish", warning, StringComparison.Ordinal);
        Assert.Contains(logs, l => l.Message.StartsWith("All 1 documents", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenEverythingIsOfTheActiveModel_ItSaysSo_WithoutAWarning()
    {
        await RecordAsync(("a", Active));
        await StoreAsync(stamped: 2, unstamped: 0);

        var logs = await RunAsync();

        Assert.DoesNotContain(logs, IsWarning);
        Assert.Contains(logs, l => l.Message.Contains(Active, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStoreThatCannotCount_LeavesTheChunksOut_WithoutAWarning()
    {
        await RecordAsync(("a", Active));

        var logs = await RunAsync(store: Substitute.For<IVectorStore>());

        Assert.DoesNotContain(logs, IsWarning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAResolvableModel_ItWarnsOnlyWhenSearchesWillFail(bool filtered)
    {
        await RecordAsync(("a", "model-old"));

        var logs = await RunAsync(o =>
        {
            o.ModelId = null;
            o.SearchActiveModelOnly = filtered;
        });

        Assert.Equal(filtered, logs.Any(IsWarning));
        Assert.Contains(logs, l => l.Message.Contains("EmbeddingVersioningOptions.ModelId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACountThatFails_IsAWarning_AndTheDocumentsAreStillReported()
    {
        await RecordAsync(("a", "model-old"));
        var store = Substitute.For<IVectorStore, IChunkMetadataCountable>();
        ((IChunkMetadataCountable)store).SupportsMetadataCount.Returns(true);
        ((IChunkMetadataCountable)store)
            .CountChunksMissingKeyAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, MetadataValue>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("no connection"));

        var warnings = (await RunAsync(store: store)).Where(IsWarning).ToList();

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Error is InvalidOperationException);
        Assert.Contains(warnings, w => w.Message.Contains("1 of 1 documents", StringComparison.Ordinal));
    }

    /// <remarks>The store opens its database in its constructor, which must not run while the host starts.</remarks>
    [Fact]
    public async Task AVersionStoreThatCannotBeOpened_DoesNotStopTheHost()
    {
        var logs = await RunAsync(o => o.DatabasePath = Path.Combine(_dbPath, "missing", "versions.db"));

        Assert.NotNull(Assert.Single(logs, IsWarning).Error);
    }

    [Fact]
    public async Task AVersionStoreThatCannotBeOpened_DoesNotHideTheChunksWithoutAModel()
    {
        await StoreAsync(stamped: 0, unstamped: 2);

        var logs = await RunAsync(o => o.DatabasePath = Path.Combine(_dbPath, "missing", "versions.db"));

        Assert.Contains(logs, l => l.Message.StartsWith("2 stored chunks", StringComparison.Ordinal));
    }

    [Fact]
    public void CalledTwice_ItIsRegisteredOnce()
    {
        var services = new ServiceCollection();
        services.AddRagNet(b => b.UseEmbeddingVersioning(o => o.DatabasePath = _dbPath).UseEmbeddingVersioning());

        Assert.Single(services, d => d.ServiceType == typeof(IHostedService));
    }

    private static bool IsWarning((LogLevel Level, string Message, Exception? Error) entry) => entry.Level == LogLevel.Warning;

    private async Task RecordAsync(params (string DocumentId, string Model)[] documents)
    {
        var versions = new SqliteEmbeddingVersionStore(_dbPath);
        foreach (var (documentId, model) in documents)
            await versions.SetAsync(documentId, model, 2, TestContext.Current.CancellationToken);
    }

    private Task StoreAsync(int stamped, int unstamped) => _store.StoreAsync(
        [
            .. Enumerable.Range(0, stamped + unstamped).Select(i => new EmbeddedChunk
            {
                Chunk = new TextChunk
                {
                    Text = "t",
                    DocumentId = new DocumentId("a"),
                    ChunkIndex = i,
                    Metadata = i < stamped
                        ? new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["embedding_model"] = Active }
                        : new Dictionary<string, MetadataValue>(StringComparer.Ordinal),
                },
                Embedding = new float[] { 1f, 0f },
            }),
        ],
        TestContext.Current.CancellationToken);

    private async Task<IReadOnlyList<(LogLevel Level, string Message, Exception? Error)>> RunAsync(
        Action<EmbeddingVersioningOptions>? configure = null, IVectorStore? store = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton(store ?? _store);
        services.AddRagNet(b => b.UseEmbeddingVersioning(o =>
        {
            o.DatabasePath = _dbPath;
            o.ModelId = Active;
            configure?.Invoke(o);
        }));
        await using var sp = services.BuildServiceProvider(validateScopes: true);

        var check = Assert.IsType<BackgroundService>(Assert.Single(sp.GetServices<IHostedService>()), exactMatch: false);
        await check.StartAsync(ct);
        await check.ExecuteTask!;
        await check.StopAsync(ct);
        return [.. _logs.Entries];
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith("EmbeddingModelStartupCheck", StringComparison.Ordinal)
                ? new Logger(Entries)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }
}
