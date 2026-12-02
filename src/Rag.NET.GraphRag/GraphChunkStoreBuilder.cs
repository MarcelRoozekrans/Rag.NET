using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Storage;

namespace Rag.NET.GraphRag;

/// <summary>Configures where the graph's own chunks are stored (#247).</summary>
/// <remarks>
/// <para>
/// Mirrors <see cref="GraphStoreBuilder"/>, which configures where the graph's <i>structure</i>
/// lives. The two are separate because they hold different things: the graph store holds entities
/// and edges for traversal, this one holds their embeddings for search.
/// </para>
/// <para>
/// <b>The default is a separate in-memory store, and that is a decision with a cost.</b> It keeps
/// <c>UseGraphRag()</c> working with no extra configuration, and it means graph chunks are discarded
/// when the process exits while a configured graph store persists — so the two halves disagree after
/// a restart until the next ingest. <see cref="RagBuilderExtensions.UseGraphRag"/> warns when it
/// detects that mismatch rather than leaving it to be discovered from an empty global search.
/// </para>
/// </remarks>
/// <param name="services">The collection to register into.</param>
public sealed partial class GraphChunkStoreBuilder(IServiceCollection services)
{
    /// <summary>Stores the graph's chunks in the given store.</summary>
    /// <param name="store">A store of its own — not the one holding your documents.</param>
    /// <returns>This builder.</returns>
    public GraphChunkStoreBuilder Use(IVectorStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        services.AddSingleton(new GraphChunkStore(store));
        return this;
    }

    /// <summary>Stores the graph's chunks in a store resolved from the container.</summary>
    /// <remarks>
    /// For a store that needs its own dependencies — a client, a collection name — registered
    /// separately and resolved here.
    /// </remarks>
    /// <param name="factory">Produces the store.</param>
    /// <returns>This builder.</returns>
    public GraphChunkStoreBuilder Use(Func<IServiceProvider, IVectorStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        services.AddSingleton(sp => new GraphChunkStore(factory(sp)));
        return this;
    }

    /// <summary>Falls back to a separate in-memory store when nothing else was configured.</summary>
    /// <remarks>
    /// Logged at resolution, not registration, because registration has no logger; the factory runs
    /// once per container. Only a default beside a persisted graph warns: with an in-memory graph
    /// both halves are discarded together and agree.
    /// </remarks>
    /// <param name="graphPersists">Whether the graph store survives the process.</param>
    internal void UseInMemoryIfUnset(bool graphPersists) =>
        services.TryAddSingleton(sp =>
        {
            if (graphPersists)
            {
                LogInMemoryChunkStore(
                    sp.GetService<ILogger<GraphChunkStoreBuilder>>()
                    ?? NullLogger<GraphChunkStoreBuilder>.Instance);
            }

            return new GraphChunkStore(new InMemoryVectorStore());
        });

    [LoggerMessage(
        EventId = 1502773642,
        EventName = "log_in_memory_graph_chunk_store",
        Level = LogLevel.Warning,
        Message = "GraphRAG keeps the graph in a persisted store but its chunks in memory. The chunks " +
                  "are discarded when this process exits, so after a restart the graph and its chunks " +
                  "disagree and global search returns nothing until the next ingest. Call " +
                  "UseGraphRag(chunks: c => c.Use(store)) with a persistent vector store to keep them.")]
    private static partial void LogInMemoryChunkStore(ILogger logger);
}
