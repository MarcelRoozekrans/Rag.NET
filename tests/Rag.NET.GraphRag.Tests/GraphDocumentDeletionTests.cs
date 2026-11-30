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
