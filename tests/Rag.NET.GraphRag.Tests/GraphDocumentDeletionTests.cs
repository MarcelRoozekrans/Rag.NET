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
