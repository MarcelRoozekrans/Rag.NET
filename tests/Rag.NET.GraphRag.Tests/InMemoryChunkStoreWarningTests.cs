using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// #1113: a persisted graph beside the default in-memory chunk store disagrees after a restart, so
/// the default says so instead of leaving it to be found from an empty global search.
/// </summary>
public sealed class InMemoryChunkStoreWarningTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ragnet-graph-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task PersistedGraph_WithDefaultChunkStore_WarnsOnce()
    {
        var logger = new RecordingLogger();
        await using var provider = Build(logger, g => g.UseSqlite(_file));

        _ = provider.GetRequiredService<GraphChunkStore>();
        _ = provider.GetRequiredService<GraphChunkStore>();

        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("log_in_memory_graph_chunk_store", warning.EventName, StringComparer.Ordinal);
        Assert.Contains("UseGraphRag(chunks:", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EphemeralGraph_WithDefaultChunkStore_DoesNotWarn()
    {
        var logger = new RecordingLogger();
        await using var provider = Build(logger, graph: null);

        _ = provider.GetRequiredService<GraphChunkStore>();

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task InMemorySqliteGraph_WithDefaultChunkStore_DoesNotWarn()
    {
        var logger = new RecordingLogger();
        await using var provider = Build(logger, g => g.UseSqlite(":memory:"));

        _ = provider.GetRequiredService<GraphChunkStore>();

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task PersistedGraph_WithConfiguredChunkStore_DoesNotWarn()
    {
        var logger = new RecordingLogger();
        await using var provider = Build(logger, g => g.UseSqlite(_file), c => c.Use(new InMemoryVectorStore()));

        _ = provider.GetRequiredService<GraphChunkStore>();

        Assert.Empty(logger.Entries);
    }

    private static ServiceProvider Build(
        RecordingLogger logger, Action<GraphStoreBuilder>? graph, Action<GraphChunkStoreBuilder>? chunks = null)
    {
        var builder = ConfiguredRagBuilder.Create();
        builder.Services.AddSingleton<ILogger<GraphChunkStoreBuilder>>(logger);
        builder.UseGraphRag(graph: graph, chunks: chunks);
        return builder.Services.BuildServiceProvider();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_file))
        {
            File.Delete(_file);
        }
    }

    private sealed class RecordingLogger : ILogger<GraphChunkStoreBuilder>
    {
        private readonly Lock _gate = new();
        private readonly List<(LogLevel Level, string? EventName, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string? EventName, string Message)> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var entry = (logLevel, eventId.Name, formatter(state, exception));
            lock (_gate) _entries.Add(entry);
        }
    }
}
