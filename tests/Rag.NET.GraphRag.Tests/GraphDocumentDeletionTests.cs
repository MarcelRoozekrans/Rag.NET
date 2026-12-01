using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Graph;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// Deleting a document through <c>IIngestor.DeleteAsync</c> reaches the graph (#1112).
/// </summary>
/// <remarks>
/// Before, nothing in <c>src/</c> called the graph store on a delete and GraphRAG registered no
/// store core could call, so a deleted document's entities, edges and graph chunks stayed
/// searchable.
/// </remarks>
public sealed class GraphDocumentDeletionTests
{
    [Fact]
    public async Task DeletingADocumentRemovesItsGraphDataAndKeepsOtherDocuments()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
        services.AddRagNet(rag => rag.UseGraphRag(chunks: c => c.Use(chunks)));
        await using var provider = services.BuildServiceProvider();

        var graph = provider.GetRequiredService<IGraphStore>();
        await graph.AddEntitiesAsync(
        [
            new GraphEntity("Acme", "Organization", "from docA") { SourceDocumentId = "docA", SourceChunkIds = ["docA_0"] },
            new GraphEntity("Acme", "Organization", "from docB") { SourceDocumentId = "docB", SourceChunkIds = ["docB_0"] },
        ], ct);
        await graph.AddRelationshipsAsync(
            [new GraphRelationship("Acme", "Beta", "supplies") { SourceDocumentId = "docA" }], ct);
        await graph.SetCommunitiesAsync([new Community(1, 0, ["Acme", "Beta"], "a report")], ct);
        await chunks.StoreAsync([GraphChunk("docA", "Acme as docA tells it"), GraphChunk("docB", "Acme as docB tells it")], ct);

        await provider.GetRequiredService<IIngestor>().DeleteAsync("docA", ct);

        var acme = Assert.Single(await graph.GetEntitiesAsync(["Acme"], ct));
        Assert.Equal("from docB", acme.Description);
        Assert.Empty(await graph.GetRelationshipsAsync("Acme", ct));
        Assert.Null(Assert.Single((await graph.GetFullGraphAsync(ct)).Communities).ReportSummary);

        var left = await chunks.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal("docB", Assert.Single(left).Chunk.DocumentId.Value);
    }

    /// <remarks>
    /// One hook, not a document-scoped store: <c>StorageBehavior</c> purges scoped stores on every
    /// ingest after graph extraction has written, so a scoped graph store would lose each graph as
    /// soon as it was built.
    /// </remarks>
    [Fact]
    public void UseGraphRagRegistersADeletionHookAndNoDocumentScopedStore()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag.UseGraphRag());

        Assert.Single(services, d => d.ServiceType == typeof(IDocumentDeletionHook));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IDocumentScopedStore));
    }

    [Fact]
    public void GraphRagAndMindMapsRegisterOneDeletionHookBetweenThem()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag.UseGraphRag().UseMindMapExtraction());

        Assert.Single(services, d => d.ServiceType == typeof(IDocumentDeletionHook));
    }

    /// <remarks>
    /// The whole pipeline, twice over one document: extraction removes the old graph first,
    /// detection writes the dropped reports again, and the router replaces the graph chunks. Before
    /// #1112 the second ingest doubled the description and the edge, and stored a second report set.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IngestingADocumentTwiceLeavesOneIngestsGraph(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, """
                {"entities":[{"name":"Acme","type":"Organization","description":"Makes anvils"},
                {"name":"Beta","type":"Organization","description":"Buys anvils"}],
                "relationships":[{"source":"Acme","target":"Beta","description":"supplies","weight":1.0}]}
                """)]));
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                call.Arg<IEnumerable<string>>().Select(_ => new Embedding<float>(new float[] { 0.1f, 0.2f, 0.3f })))));
        var services = new ServiceCollection();
        services.AddSingleton(chat);
        services.AddSingleton(embedder);
        services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
        // No gleaning: the stub answers every prompt alike, so a gleaning pass would add the same
        // entities again within one ingest, which is not what this test is about.
        services.AddRagNet(rag => rag.UseGraphRag(o => o.GleaningPasses = 0, chunks: c => c.Use(chunks)));
        await using var provider = services.BuildServiceProvider();
        var ingestor = provider.GetRequiredService<IIngestor>();

        await IngestOnceAsync(ingestor, overwrite, ct);
        await IngestOnceAsync(ingestor, overwrite, ct);

        var graph = await provider.GetRequiredService<IGraphStore>().GetFullGraphAsync(ct);
        Assert.Equal(
            "Makes anvils",
            Assert.Single(graph.Entities, e => string.Equals(e.Name, "Acme", StringComparison.Ordinal)).Description);
        Assert.Single(graph.Relationships);
        Assert.All(graph.Communities, c => Assert.NotNull(c.ReportSummary));

        var stored = await chunks.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 100 }, ct);
        var reports = stored.Count(r => string.Equals(
            r.Chunk.Metadata["graph_type"].ToString(), "community_report", StringComparison.Ordinal));
        Assert.Equal(graph.Communities.Count, reports);
        Assert.Equal(3, stored.Count(r => string.Equals(r.Chunk.DocumentId.Value, "doc-1", StringComparison.Ordinal)));
    }

    private static async Task IngestOnceAsync(IIngestor ingestor, bool overwrite, CancellationToken ct)
    {
        using var stream = new MemoryStream("Acme supplies anvils to Beta."u8.ToArray());
        var result = await ingestor.IngestAsync(
            stream,
            new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "doc-1.txt", ContentType = "text/plain" },
            new IngestionOptions { Overwrite = overwrite },
            progress: null,
            cancellationToken: ct);
        Assert.True(result.IsSuccess);
    }

    /// <remarks>
    /// <c>Overwrite</c> promises the old document is gone whatever happens next. A replacement
    /// that yields no chunks never reaches graph extraction or the router, so the graph has to be
    /// purged up front, the way <c>OverwriteBehavior</c> purges the document stores.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OverwriteRemovesTheGraphUpFront(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await using var graph = new SqliteGraphStore(":memory:");
        await graph.AddEntitiesAsync(
            [new GraphEntity("Acme", "Organization", "from docA") { SourceDocumentId = "docA", SourceChunkIds = ["docA_0"] }], ct);
        await chunks.StoreAsync([GraphChunk("docA", "Acme as docA tells it")], ct);
        var sut = new GraphOverwriteBehavior(graph, new GraphChunkStore(chunks));
        var ctx = new Rag.NET.Ingestion.IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("docA"), FileName = "docA.txt" },
            Options = new IngestionOptions { Overwrite = overwrite },
        };

        _ = await sut.HandleAsync(ctx, ct, (c, _) => ValueTask.FromResult(
            new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var entities = (await graph.GetFullGraphAsync(ct)).Entities;
        var left = await chunks.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 10 }, ct);
        Assert.Equal(overwrite ? 0 : 1, entities.Count);
        Assert.Equal(overwrite ? 0 : 1, left.Count);
    }

    /// <remarks>
    /// The report set is stored under <see cref="GraphProjectionRebuilder.ReportDocumentId"/>. A
    /// document ingested under that id would have its cleanup delete the report set, so the id is
    /// refused before any write, with or without <c>Overwrite</c>.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IngestingUnderTheReportIdIsRefusedBeforeAnyWrite(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await chunks.StoreAsync([GraphChunk(GraphProjectionRebuilder.ReportDocumentId, "a community report")], ct);
        var sut = new GraphOverwriteBehavior(null, new GraphChunkStore(chunks));
        var reached = false;

        _ = await Assert.ThrowsAsync<ArgumentException>(async () => await sut.HandleAsync(
            ReportIdContext(overwrite), ct, (c, _) =>
            {
                reached = true;
                return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });
            }));

        Assert.False(reached);
        Assert.Single(await chunks.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 10 }, ct));
    }

    /// <remarks>The router refuses it too, for a pipeline assembled without <c>UseGraphRag</c>.</remarks>
    [Fact]
    public async Task TheRouterRefusesTheReportIdAndKeepsTheReportSet()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await chunks.StoreAsync([GraphChunk(GraphProjectionRebuilder.ReportDocumentId, "a community report")], ct);
        await using var graph = new SqliteGraphStore(":memory:");
        var sut = new GraphChunkRoutingBehavior(new GraphChunkStore(chunks), graph);

        _ = await Assert.ThrowsAsync<ArgumentException>(async () => await sut.HandleAsync(
            ReportIdContext(false), ct, (c, _) => ValueTask.FromResult(
                new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 })));

        Assert.Single(await chunks.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 10 }, ct));
    }

    /// <remarks>
    /// No document can be stored under the report id, so a delete of it has no graph data to
    /// remove, and the report set is not a document's to take with it.
    /// </remarks>
    [Fact]
    public async Task DeletingTheReportIdLeavesTheReportSet()
    {
        var ct = TestContext.Current.CancellationToken;
        using var chunks = new InMemoryVectorStore();
        await chunks.StoreAsync([GraphChunk(GraphProjectionRebuilder.ReportDocumentId, "a community report")], ct);

        await new GraphDocumentDeletionHook(null, new GraphChunkStore(chunks))
            .OnDocumentDeletedAsync(GraphProjectionRebuilder.ReportDocumentId, ct);

        Assert.Single(await chunks.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 10 }, ct));
    }

    private static Rag.NET.Ingestion.IngestionContext ReportIdContext(bool overwrite) => new()
    {
        Stream = Stream.Null,
        Metadata = new DocumentMetadata
        {
            DocumentId = new DocumentId(GraphProjectionRebuilder.ReportDocumentId),
            FileName = "reports.txt",
        },
        Options = new IngestionOptions { Overwrite = overwrite },
    };

    [Fact]
    public void TheReservedIdCheckRunsBeforeOverwriteBehavior()
    {
        var services = new ServiceCollection();
        services.AddRagNet(rag => rag.UseGraphRag().UseMindMapExtraction());

        using var provider = services.BuildServiceProvider();
        var types = provider.GetRequiredService<IngestionPipelineBuilder>().GetBehaviorTypes().ToList();

        Assert.Equal(
            types.IndexOf(typeof(Rag.NET.Ingestion.Behaviors.OverwriteBehavior)) - 1,
            types.IndexOf(typeof(GraphOverwriteBehavior)));
        Assert.Single(types, t => t.Equals(typeof(GraphOverwriteBehavior)));
    }

    private static EmbeddedChunk GraphChunk(string document, string text) => new()
    {
        Chunk = new TextChunk
        {
            Text = text,
            DocumentId = new DocumentId(document),
            ChunkIndex = -1,
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["graph_type"] = "entity" },
        },
        Embedding = new float[] { 0.1f, 0.2f, 0.3f },
    };
}
