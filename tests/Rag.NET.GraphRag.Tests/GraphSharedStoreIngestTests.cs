using Microsoft.Extensions.AI;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// The router and storage write under one document id. When they write to one store, each replaces
/// its own side of index 0 and leaves the other's chunks alone (#1368).
/// </summary>
public sealed class GraphSharedStoreIngestTests
{
    /// <remarks>
    /// Two objects over one store stand for two clients of one collection, which nothing can tell
    /// from two stores.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReingest_ReplacesBothSides(bool sameObject)
    {
        using var inner = new InMemoryVectorStore();
        var documents = new DenseStoreView(inner) { Trims = true };
        var graph = sameObject ? documents : new DenseStoreView(inner) { Trims = true };

        await IngestAsync(documents, graph, "old", 0, 1, 2, -1, -2, -3);
        await IngestAsync(documents, graph, "new", 0, 1, -1);

        Assert.Equal(["new -1", "new 0", "new 1"], await TextsAsync(inner));
    }

    /// <remarks>
    /// Two clients of one collection need not have the same capabilities: whichever of them can only
    /// delete whole documents, both kinds of chunk survive.
    /// </remarks>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AReingest_ReplacesBothSides_WhateverEachClientCanDelete(bool documentsTrim, bool graphTrims)
    {
        using var inner = new InMemoryVectorStore();
        var documents = new DenseStoreView(inner) { Trims = documentsTrim };
        var graph = new DenseStoreView(inner) { Trims = graphTrims };

        await IngestAsync(documents, graph, "old", 0, 1, 2, -1, -2, -3);
        await IngestAsync(documents, graph, "new", 0, 1, -1);

        Assert.Equal(["new -1", "new 0", "new 1"], await TextsAsync(inner));
    }

    [Fact]
    public async Task ADocumentThatNoLongerYieldsGraphChunks_KeepsItsOwnWhenStorageFails()
    {
        using var inner = new InMemoryVectorStore();
        var store = new DenseStoreView(inner) { Trims = true };
        await IngestAsync(store, store, "old", 0, 1, -1);

        store.FailOwnWrites = true;
        await Assert.ThrowsAsync<IOException>(() => IngestAsync(store, store, "new", 0));

        Assert.Equal(["old 0", "old 1"], await TextsAsync(inner));
    }

    /// <remarks>The router used to delete the document's own chunks before storage wrote the new ones.</remarks>
    [Fact]
    public async Task AFailedStorageWrite_KeepsThePreviousVersionOfBothSides()
    {
        using var inner = new InMemoryVectorStore();
        var store = new DenseStoreView(inner) { Trims = true };
        await IngestAsync(store, store, "old", 0, 1, -1);

        store.FailOwnWrites = true;
        await Assert.ThrowsAsync<IOException>(() => IngestAsync(store, store, "new", 0, -1));

        Assert.Equal(["old -1", "old 0", "old 1"], await TextsAsync(inner));
    }

    /// <remarks>
    /// Storage has to delete the whole document there, so the graph chunks are written after it.
    /// </remarks>
    [Fact]
    public async Task OnASharedStoreThatCanOnlyDeleteADocument_TheGraphChunksSurviveStorage()
    {
        using var inner = new InMemoryVectorStore();
        var store = new DenseStoreView(inner);

        await IngestAsync(store, store, "old", 0, 1, -1, -2);
        await IngestAsync(store, store, "new", 0, -1);
        Assert.Equal(["new -1", "new 0"], await TextsAsync(inner));

        await IngestAsync(store, store, "third", 0);
        Assert.Equal(["third 0"], await TextsAsync(inner));
    }

    /// <remarks>
    /// The document store is often wrapped, by the resilience decorator or a federation, while the
    /// graph chunk store was given the store itself, or a client of its own.
    /// </remarks>
    [Theory]
    [InlineData("the store itself")]
    [InlineData("wrapped too")]
    [InlineData("another client")]
    public async Task AWrappedDocumentStoreOverTheSharedStore_KeepsTheGraphChunks(string graphStore)
    {
        using var inner = new InMemoryVectorStore();
        using var secondary = new InMemoryVectorStore();
        var store = new DenseStoreView(inner);
        var documents = new FederatedVectorStore([store, secondary], new FederatedStoreOptions());
        IVectorStore graph = graphStore switch
        {
            "wrapped too" => new FederatedVectorStore([store, secondary], new FederatedStoreOptions()),
            "another client" => new DenseStoreView(inner),
            _ => store,
        };

        await IngestAsync(documents, graph, "old", 0, 1, -1, -2);
        await IngestAsync(documents, graph, "new", 0, -1);

        Assert.Equal(["new -1", "new 0"], await TextsAsync(inner));
    }

    /// <remarks>
    /// The stamp says the document's vectors are current, so it must not be written when the graph
    /// chunks could not be: a re-index would skip the document.
    /// </remarks>
    [Fact]
    public async Task AFailedGraphWriteAfterStorage_LeavesTheDocumentUnstamped()
    {
        using var inner = new InMemoryVectorStore();
        var store = new DenseStoreView(inner) { FailGraphWrites = true };
        var versions = Substitute.For<IEmbeddingVersionStore>();

        await Assert.ThrowsAsync<IOException>(
            () => IngestAsync(store, store, [Chunk("new", 0), Chunk("new", -1)], versions));
        Assert.Empty(versions.ReceivedCalls());

        store.FailGraphWrites = false;
        await IngestAsync(store, store, [Chunk("new", 0), Chunk("new", -1)], versions);
        await versions.Received(1).SetAsync("doc1", "b", 1, Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// A batch without chunks of the document itself: storage deletes nothing then, so the router has
    /// to have removed the old graph chunks.
    /// </remarks>
    [Fact]
    public async Task OnAStoreThatCanOnlyDeleteADocument_ABatchOfGraphChunksAlone_LeavesNoSurplus()
    {
        using var documents = new InMemoryVectorStore();
        using var inner = new InMemoryVectorStore();
        await IngestAsync(documents, new DenseStoreView(inner), "old", 0, -1, -2);

        await IngestAsync(documents, new DenseStoreView(inner), "new", -1);

        Assert.Equal(["new -1"], await TextsAsync(inner));
        Assert.Equal(["old 0"], await TextsAsync(documents));
    }

    /// <remarks>A pipeline whose own terminal behaviour replaces storage still stores the graph chunks.</remarks>
    [Fact]
    public async Task OnAStoreThatCanOnlyDeleteADocument_TheGraphChunksAreWritten_WhenStorageDoesNotRun()
    {
        using var inner = new InMemoryVectorStore();
        var router = new GraphChunkRoutingBehavior(new GraphChunkStore(new DenseStoreView(inner)), Substitute.For<IGraphStore>());
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc1"), FileName = "doc1.txt" },
        };
        ctx.EmbeddedChunks.Add(Chunk("new", -1));

        _ = await router.HandleAsync(
            ctx,
            TestContext.Current.CancellationToken,
            (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        Assert.Equal(["new -1"], await TextsAsync(inner));
    }

    [Fact]
    public async Task OnASharedStoreThatCanOnlyDeleteADocument_AReportSetIsReplacedToo()
    {
        using var inner = new InMemoryVectorStore();
        var store = new DenseStoreView(inner);

        await IngestAsync(store, store, [Chunk("old", 0), Chunk("old", -1), Report("old", -1), Report("old", -2)]);
        await IngestAsync(store, store, [Chunk("new", 0), Chunk("new", -1), Report("new", -1)]);

        Assert.Equal(["new -1", "new 0", "new report -1"], await TextsAsync(inner));
    }

    [Fact]
    public async Task ASeparateStoreThatCanOnlyDeleteADocument_IsReplacedToo()
    {
        using var documents = new InMemoryVectorStore();
        using var inner = new InMemoryVectorStore();
        var graph = new DenseStoreView(inner);
        await IngestAsync(documents, graph, "old", 0, -1, -2);

        await IngestAsync(documents, graph, "new", 0, -1);

        Assert.Equal(["new -1"], await TextsAsync(inner));
        Assert.Equal(["new 0"], await TextsAsync(documents));
    }

    /// <remarks>
    /// The re-index stores the document's own chunks before the graph's. Replacing everything under
    /// the id then removed them when the two store objects reached one collection.
    /// </remarks>
    [Fact]
    public async Task AReembedThroughAnotherObjectOverTheSameStore_KeepsTheDocumentsOwnChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new InMemoryVectorStore();
        var documents = new DenseStoreView(inner) { Trims = true };
        var graph = new DenseStoreView(inner) { Trims = true };
        await IngestAsync(documents, graph, "old", 0, 1, -1);
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => new GeneratedEmbeddings<Embedding<float>>(
                call.ArgAt<IEnumerable<string>>(0).Select(_ => new Embedding<float>(new float[] { 1f }))));
        var sut = new GraphChunkReembedder(
            new GraphChunkStore(graph), Substitute.For<IGraphStore>(), embedder, null, null, documentStore: documents);

        var write = await sut.PrepareDocumentAsync("doc1", new ReindexEmbedding(embedder, "b", null, 10), ct);
        await write!.WriteAsync(ct);

        Assert.Equal(["old -1", "old 0", "old 1"], await TextsAsync(inner));
    }

    private static Task IngestAsync(IVectorStore documents, IVectorStore graph, string version, params int[] indices) =>
        IngestAsync(documents, graph, [.. indices.Select(i => Chunk(version, i))]);

    private static async Task IngestAsync(IVectorStore documents, IVectorStore graph, EmbeddedChunk[] chunks, IEmbeddingVersionStore? versions = null)
    {
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc1"), FileName = "doc1.txt" },
        };
        ctx.EmbeddedChunks.AddRange(chunks);
        var router = new GraphChunkRoutingBehavior(new GraphChunkStore(graph), Substitute.For<IGraphStore>());
        var storage = new StorageBehavior
        {
            VectorStore = documents,
            Bm25Index = new InMemoryBm25Index(),
            VersionStore = versions,
            VersioningOptions = new EmbeddingVersioningOptions { ModelId = "b" },
        };

        _ = await router.HandleAsync(
            ctx,
            TestContext.Current.CancellationToken,
            (c, ct) => storage.HandleAsync(c, ct, (_, _) => throw new InvalidOperationException("storage is terminal")));
    }

    private static async Task<string[]> TextsAsync(InMemoryVectorStore store)
    {
        var stored = await store.SearchAsync(
            new float[] { 1f }, new SearchOptions { TopK = 100 }, TestContext.Current.CancellationToken);
        return [.. stored.Select(r => r.Chunk.Text).Order(StringComparer.Ordinal)];
    }

    private static EmbeddedChunk Chunk(string version, int index) =>
        Create("doc1", FormattableString.Invariant($"{version} {index}"), index, index < 0 ? "entity" : null);

    private static EmbeddedChunk Report(string version, int index) =>
        Create(GraphProjectionRebuilder.ReportDocumentId, FormattableString.Invariant($"{version} report {index}"), index, "community_report");

    private static EmbeddedChunk Create(string documentId, string text, int index, string? graphType)
    {
        var metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        if (graphType is not null)
        {
            metadata["graph_type"] = graphType;
        }

        return new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(documentId), ChunkIndex = index, Metadata = metadata },
            Embedding = new float[] { 1f },
        };
    }
}
