using System.Globalization;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Ingestion.Behaviors;

/// <summary>
/// Storage replaces the ingesting document in the vector store without <c>Overwrite</c>: the new
/// version is written first and what it no longer has at index 0 and above is removed after (#1368).
/// </summary>
public class StorageReplacesItsDocumentTests
{
    private static readonly SparseVector Sparse = new() { Indices = new[] { 7 }, Values = new[] { 1f } };

    [Fact]
    public async Task AShorterVersion_IsWrittenFirst_ThenItsSurplusIsTrimmed()
    {
        using var store = new CapabilityStore { Range = true, Tail = true };
        await store.SeedAsync("doc-1", 0, 1, 2, 3);

        await StoreAsync(store, 0, 1);

        Assert.Equal(["store 0,1", "delete 2..max"], store.Calls);
        Assert.Equal([0, 1], await store.IndicesAsync("doc-1"));
    }

    /// <summary>RAPTOR summaries stored without their leaves start above 0.</summary>
    [Fact]
    public async Task ChunksThatStartAboveZero_AreTrimmedOnBothSides()
    {
        using var store = new CapabilityStore { Range = true, Tail = true };
        await store.SeedAsync("doc-1", 0, 1, 2, 3, 4);

        await StoreAsync(store, 2, 3);

        Assert.Equal(["store 2,3", "delete 0..1", "delete 4..max"], store.Calls);
        Assert.Equal([2, 3], await store.IndicesAsync("doc-1"));
    }

    /// <summary>A gap is trimmed after the write; deleting first would risk the document.</summary>
    [Fact]
    public async Task AGapInTheNewIndices_IsTrimmedAfterTheWrite()
    {
        using var store = new CapabilityStore { Range = true, Tail = true };
        await store.SeedAsync("doc-1", 0, 1, 2, 3, 4, 5);

        await StoreAsync(store, 0, 3, 1);

        Assert.Equal(["store 0,3,1", "delete 2..2", "delete 4..max"], store.Calls);
        Assert.Equal([0, 1, 3], await store.IndicesAsync("doc-1"));
    }

    /// <summary>
    /// A behaviour can empty the batch after chunking. That keeps the previous version in every
    /// store, as a document that yields no chunks does, and another document in the batch is still
    /// replaced.
    /// </summary>
    [Fact]
    public async Task AVersionThatStoresNoChunk_KeepsThePreviousOneEverywhere()
    {
        using var store = new CapabilityStore { Range = true, Tail = true };
        await store.SeedAsync("doc-1", 0, 1);
        await store.SeedAsync("custom://set", 0, 1);
        var bm25 = new InMemoryBm25Index();
        bm25.Add(new TextChunk { Text = "quokka", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 });
        var dataManager = Substitute.For<IRagDataManager>();
        var versions = Substitute.For<IEmbeddingVersionStore>();
        var log = Substitute.For<ILogger<StorageBehavior>>();
        log.IsEnabled(LogLevel.Warning).Returns(true);
        var sut = new StorageBehavior
        {
            VectorStore = store,
            Bm25Index = bm25,
            DataManager = dataManager,
            VersionStore = versions,
            VersioningOptions = new EmbeddingVersioningOptions { ModelId = "b" },
            Logger = log,
        };
        var ctx = Context(Embedded("custom://set", 0));
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");

        _ = await sut.HandleAsync(
            ctx, TestContext.Current.CancellationToken, (_, _) => throw new InvalidOperationException("storage is terminal"));

        Assert.Equal([0, 1], await store.IndicesAsync("doc-1"));
        Assert.Equal([0], await store.IndicesAsync("custom://set"));
        Assert.Single(bm25.Search("quokka", topK: 10));
        Assert.DoesNotContain(dataManager.ReceivedCalls(), c => !Equals(c.GetArguments()[0], "custom://set"));
        Assert.Empty(versions.ReceivedCalls());
        Assert.Single(log.ReceivedCalls(), c => string.Equals(c.GetMethodInfo().Name, "Log", StringComparison.Ordinal));
    }

    /// <summary>Graph chunks share the document's id at negative indices, and are their router's to replace.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ChunksBelowZero_AreLeftAlone(bool range, bool tail)
    {
        using var store = new CapabilityStore { Range = range, Tail = tail };
        await store.SeedAsync("doc-1", -2, -1, 0, 1);

        await StoreAsync(store, 0);

        Assert.Equal([-2, -1, 0], await store.IndicesAsync("doc-1"));
    }

    [Fact]
    public async Task OtherDocuments_KeepTheirChunks()
    {
        using var store = new CapabilityStore { Range = true, Tail = true };
        await store.SeedAsync("doc-2", 0, 1, 2);

        await StoreAsync(store, 0);

        Assert.Equal([0, 1, 2], await store.IndicesAsync("doc-2"));
    }

    [Fact]
    public async Task OnAStoreWithOnlyTheTailDelete_ItWritesFirst_WhenTheChunksRunFromZero()
    {
        using var store = new CapabilityStore { Tail = true };
        await store.SeedAsync("doc-1", 0, 1, 2);

        await StoreAsync(store, 0, 1);

        Assert.Equal(["store 0,1", "delete from 2"], store.Calls);
        Assert.Equal([0, 1], await store.IndicesAsync("doc-1"));
    }

    [Fact]
    public async Task OnAStoreWithOnlyTheTailDelete_AGapDeletesTheDocumentsOwnChunksFirst()
    {
        using var store = new CapabilityStore { Tail = true };
        await store.SeedAsync("doc-1", -1, 0, 1, 2);

        await StoreAsync(store, 0, 2);

        Assert.Equal(["delete from 0", "store 0,2"], store.Calls);
        Assert.Equal([-1, 0, 2], await store.IndicesAsync("doc-1"));
    }

    [Fact]
    public async Task OnAStoreWithNeitherDelete_TheDocumentIsDeletedFirst()
    {
        using var store = new CapabilityStore();
        await store.SeedAsync("doc-1", 0, 1, 2);

        await StoreAsync(store, 0, 1);

        Assert.Equal(["delete", "store 0,1"], store.Calls);
        Assert.Equal([0, 1], await store.IndicesAsync("doc-1"));
    }

    [Fact]
    public async Task AFailedWrite_KeepsThePreviousVersion()
    {
        using var store = new CapabilityStore { Range = true, Tail = true, FailWrites = true };
        await store.SeedAsync("doc-1", 0, 1, 2);

        await Assert.ThrowsAsync<IOException>(() => StoreAsync(store, 0));

        Assert.Equal([0, 1, 2], await store.IndicesAsync("doc-1"));
    }

    /// <summary>
    /// The ingest fails, so nothing records the document as current and a retry trims it.
    /// </summary>
    [Fact]
    public async Task AFailedTrim_FailsTheIngest_WithTheNewVersionStored()
    {
        using var store = new CapabilityStore { Range = true, Tail = true, FailDeletes = true };
        await store.SeedAsync("doc-1", 0, 1, 2);

        await Assert.ThrowsAsync<IOException>(() => StoreAsync(store, 0));
        Assert.Equal([0, 1, 2], await store.IndicesAsync("doc-1"));

        store.FailDeletes = false;
        await StoreAsync(store, 0);
        Assert.Equal([0], await store.IndicesAsync("doc-1"));
    }

    /// <summary>
    /// A document that has to be deleted first does not make the ingesting document go first too.
    /// </summary>
    [Fact]
    public async Task AnotherReplacedDocumentThatMustGoFirst_DoesNotDeleteThisOneFirst()
    {
        using var store = new CapabilityStore { Tail = true };
        await store.SeedAsync("doc-1", 0, 1);
        var ctx = Context(Embedded("doc-1", 0), Embedded("custom://set", 0));
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");

        await RunAsync(store, ctx);

        Assert.Equal(["store 0", "delete from 1", "delete", "store 0"], store.Calls);
    }

    /// <summary>The in-memory store keeps sparse vectors apart, so a dense write leaves the old ones.</summary>
    [Fact]
    public async Task TheRewrittenChunks_LoseThePreviousVersionsSparseVectors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Embedded("doc-1", 0), Embedded("doc-1", 1)], ct);
        await store.StoreSparseAsync([(Embedded("doc-1", 0), Sparse), (Embedded("doc-1", 1), Sparse)], ct);

        await RunAsync(store, Context(Embedded("doc-1", 0)));

        Assert.Empty(await store.SearchSparseAsync(Sparse, new SearchOptions { TopK = 10 }, ct));
    }

    private static Task StoreAsync(IVectorStore store, params int[] indices) =>
        RunAsync(store, Context([.. indices.Select(i => Embedded("doc-1", i))]));

    private static async Task RunAsync(IVectorStore store, IngestionContext ctx)
    {
        var sut = new StorageBehavior { VectorStore = store, Bm25Index = new InMemoryBm25Index() };
        _ = await sut.HandleAsync(
            ctx, TestContext.Current.CancellationToken, (_, _) => throw new InvalidOperationException("storage is terminal"));
    }

    private static IngestionContext Context(params EmbeddedChunk[] chunks)
    {
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "doc-1.txt" },
        };
        ctx.EmbeddedChunks.AddRange(chunks);
        return ctx;
    }

    private static EmbeddedChunk Embedded(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk { Text = "text", DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex },
        Embedding = new float[] { 0.5f },
    };

    /// <summary>A dense store that offers the deletes a test gives it and records its calls in order.</summary>
    private sealed class CapabilityStore : IVectorStore, IDisposable
    {
        private readonly InMemoryVectorStore _inner = new();

        public List<string> Calls { get; } = [];

        public bool Range { get; init; }

        public bool Tail { get; init; }

        public bool FailWrites { get; init; }

        public bool FailDeletes { get; set; }

        public bool SupportsDeleteChunkIndexRange => Range;

        public bool SupportsDeleteFromChunkIndex => Tail;

        public Task SeedAsync(string documentId, params int[] indices) =>
            _inner.StoreAsync([.. indices.Select(i => Embedded(documentId, i))], TestContext.Current.CancellationToken);

        public async Task<List<int>> IndicesAsync(string documentId)
        {
            var found = await _inner.GetChunksAsync(
                [.. Enumerable.Range(-5, 20).Select(i => new ChunkKey(documentId, i))], TestContext.Current.CancellationToken);
            return [.. found.Select(c => c.ChunkIndex).Order()];
        }

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            if (FailWrites)
                throw new IOException("write failed");

            Calls.Add("store " + string.Join(",", chunks.Select(c => c.Chunk.ChunkIndex.ToString(CultureInfo.InvariantCulture))));
            return _inner.StoreAsync(chunks, cancellationToken);
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            _inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
        {
            Record("delete");
            return _inner.DeleteByDocumentIdAsync(documentId, cancellationToken);
        }

        public Task DeleteByDocumentIdAsync(string documentId, int fromChunkIndex, CancellationToken cancellationToken = default)
        {
            Assert.True(Tail);
            Record(string.Create(CultureInfo.InvariantCulture, $"delete from {fromChunkIndex}"));
            return _inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, cancellationToken);
        }

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
        {
            Assert.True(Range);
            var to = toChunkIndex == int.MaxValue ? "max" : toChunkIndex.ToString(CultureInfo.InvariantCulture);
            Record(string.Create(CultureInfo.InvariantCulture, $"delete {fromChunkIndex}..{to}"));
            return _inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
        }

        public void Dispose() => _inner.Dispose();

        private void Record(string call)
        {
            if (FailDeletes)
                throw new IOException("delete failed");

            Calls.Add(call);
        }
    }
}
