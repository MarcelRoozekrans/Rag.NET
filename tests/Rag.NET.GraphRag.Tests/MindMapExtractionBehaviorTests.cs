using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Graph;
using Rag.NET.Storage;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

public class MindMapExtractionBehaviorTests
{
    private const string ValidJson = """
        {"title":"Root","summary":"Root summary.","children":[]}
        """;

    private readonly IChatClient _chatClient = Substitute.For<IChatClient>();

    private static IngestionContext CreateContext(string docId = "doc-1", string chunkText = "Some chunk text.")
    {
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId(docId), FileName = "test.txt" },
        };
        ctx.Chunks.Add(new TextChunk
        {
            Text = chunkText,
            DocumentId = new DocumentId(docId),
            ChunkIndex = 0,
        });
        return ctx;
    }

    private void SetupChatClient(string response) =>
        _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, response)]));

    private static ValueTask<IngestionResult> Next(IngestionContext c, CancellationToken ct) =>
        ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });

    /// <remarks>
    /// A re-ingest replaces the document's mind map (#1112). It used to append: the root's summary
    /// doubled with each ingest.
    /// </remarks>
    [Fact]
    public async Task ReIngestingADocumentReplacesItsMindMap()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var graph = new SqliteGraphStore(":memory:");
        SetupChatClient(ValidJson);
        var options = new MindMapOptions { ExtractAtIngestion = true };
        var sut = new MindMapExtractionBehavior(new MindMapExtractor(_chatClient, graph, options), options);

        await sut.HandleAsync(CreateContext(), ct, Next);
        await sut.HandleAsync(CreateContext(), ct, Next);

        Assert.Equal("Root summary.", Assert.Single((await graph.GetFullGraphAsync(ct)).Entities).Description);
    }

    /// <remarks>
    /// The mind map is written before GraphRAG extraction in the same ingest. Each removes the
    /// document's earlier graph, but only the first one to run may do so, or GraphRAG extraction
    /// deletes the mind map the same ingest just wrote.
    /// </remarks>
    [Fact]
    public async Task GraphExtractionInTheSameIngestKeepsTheMindMap()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var graph = new SqliteGraphStore(":memory:");
        SetupChatClient(ValidJson);
        var options = new MindMapOptions { ExtractAtIngestion = true };
        var mindMap = new MindMapExtractionBehavior(new MindMapExtractor(_chatClient, graph, options), options);
        var extraction = new GraphEntityExtractionBehavior(
            Substitute.For<IChatClient>(),
            Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>(),
            graph,
            new GraphRagOptions { Enabled = false });
        var ctx = CreateContext();

        await mindMap.HandleAsync(ctx, ct, (c, t) => extraction.HandleAsync(c, t, Next));

        Assert.Equal("Root", Assert.Single((await graph.GetFullGraphAsync(ct)).Entities).Name);
    }

    /// <remarks>
    /// Without <c>UseGraphRag</c> the mind map is still graph data a delete must reach.
    /// </remarks>
    [Fact]
    public async Task DeletingADocumentRemovesItsMindMapWithoutGraphRag()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var graph = new SqliteGraphStore(":memory:");
        var services = new ServiceCollection();
        services.AddSingleton<IGraphStore>(graph);
        services.AddSingleton(_chatClient);
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
        services.AddRagNet(rag => rag.UseMindMapExtraction());
        await using var provider = services.BuildServiceProvider();
        await graph.AddEntitiesAsync(
            [new GraphEntity("Root", "MindMapNode", "Root summary.") { SourceDocumentId = "doc-1", SourceChunkIds = ["doc-1_0"] }], ct);

        await provider.GetRequiredService<IIngestor>().DeleteAsync("doc-1", ct);

        Assert.Empty((await graph.GetFullGraphAsync(ct)).Entities);
    }

    [Fact]
    public async Task HandleAsync_WhenExtractAtIngestionFalse_DoesNotCallLlm()
    {
        var options = new MindMapOptions { ExtractAtIngestion = false };
        var extractor = new MindMapExtractor(_chatClient, graphStore: null, options);
        var sut = new MindMapExtractionBehavior(extractor, options);
        var ctx = CreateContext();

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        await _chatClient.DidNotReceive().GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_WhenExtractAtIngestionTrue_CallsLlmOnce()
    {
        SetupChatClient(ValidJson);
        var options = new MindMapOptions { ExtractAtIngestion = true };
        var extractor = new MindMapExtractor(_chatClient, graphStore: null, options);
        var sut = new MindMapExtractionBehavior(extractor, options);
        var ctx = CreateContext();

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        await _chatClient.Received(1).GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_AlwaysCallsNext()
    {
        var options = new MindMapOptions { ExtractAtIngestion = false };
        var extractor = new MindMapExtractor(_chatClient, graphStore: null, options);
        var sut = new MindMapExtractionBehavior(extractor, options);
        var ctx = CreateContext();
        var nextCalled = false;

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => { nextCalled = true; return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }); });

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task HandleAsync_ConcatenatesAllChunkTexts()
    {
        SetupChatClient(ValidJson);
        var options = new MindMapOptions { ExtractAtIngestion = true };
        var extractor = new MindMapExtractor(_chatClient, graphStore: null, options);
        var sut = new MindMapExtractionBehavior(extractor, options);

        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt" },
        };
        ctx.Chunks.Add(new TextChunk { Text = "First chunk.", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 });
        ctx.Chunks.Add(new TextChunk { Text = "Second chunk.", DocumentId = new DocumentId("doc-1"), ChunkIndex = 1 });

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        await _chatClient.Received(1).GetResponseAsync(
            Arg.Is<IEnumerable<ChatMessage>>(msgs =>
                msgs!.Any(m => m.Text != null &&
                              m.Text.Contains("First chunk.", StringComparison.Ordinal) &&
                              m.Text.Contains("Second chunk.", StringComparison.Ordinal))),
            Arg.Any<ChatOptions?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_WhenExtractAtIngestionTrue_AndNoChunks_DoesNotCallLlm()
    {
        var options = new MindMapOptions { ExtractAtIngestion = true };
        var extractor = new MindMapExtractor(_chatClient, graphStore: null, options);
        var sut = new MindMapExtractionBehavior(extractor, options);

        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt" },
        };
        // No chunks added

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        await _chatClient.DidNotReceive().GetResponseAsync(
            Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// #1111: a mind map is written from the whole document, so its nodes and edges record the
    /// document's chunks. Without them GraphRAG's retrieval guards could not check the nodes, and a
    /// node merged into an existing entity would mark that entity unsourced.
    /// </remarks>
    [Fact]
    public async Task HandleAsync_RecordsTheDocumentsChunksOnEveryNode()
    {
        SetupChatClient(ValidJson);
        await using var graph = new SqliteGraphStore(":memory:");
        var options = new MindMapOptions { ExtractAtIngestion = true };
        var sut = new MindMapExtractionBehavior(new MindMapExtractor(_chatClient, graph, options), options);
        var ctx = CreateContext();
        ctx.Chunks.Add(new TextChunk { Text = "More text.", DocumentId = new DocumentId("doc-1"), ChunkIndex = 1 });

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var root = Assert.Single((await graph.GetFullGraphAsync(TestContext.Current.CancellationToken)).Entities);
        Assert.Equal(["doc-1_0", "doc-1_1"], root.SourceChunkIds);
    }
}
