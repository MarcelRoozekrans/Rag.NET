using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Raptor.Store;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// Corpus-scope leaves through the whole ingestion pipeline, not the behaviour alone: the leaves a
/// document persists must survive <c>StorageBehavior</c>'s purge of that document's previous
/// version (#1103 review).
/// </summary>
public class RaptorPipelineLeafTests
{
    private readonly RaptorTestContext _helpers = new();

    private static string Paragraphs(int count) => string.Join(
        "\n\n",
        Enumerable.Range(0, count).Select(i =>
            $"quokka paragraph number {i}. " + string.Join(" ", Enumerable.Repeat("telemetry ingestion pipeline text", 12))));

    private static async Task<int> IngestAsync(IIngestor ingestor, string documentId, int paragraphs, CancellationToken ct)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Paragraphs(paragraphs)));
        var result = await ingestor.IngestAsync(
            stream,
            new DocumentMetadata
            {
                DocumentId = new DocumentId(documentId),
                FileName = string.Format(CultureInfo.InvariantCulture, "{0}.txt", documentId),
                ContentType = "text/plain",
            },
            cancellationToken: ct);
        Assert.True(result.IsSuccess, "ingestion should succeed");
        return result.Value.ChunksStored;
    }

    [Fact]
    public async Task CorpusLeaves_SurviveTheStorageStage()
    {
        var ct = TestContext.Current.CancellationToken;
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(8);
        using var vectorStore = new InMemoryVectorStore();
        var leafPath = Path.Combine(Path.GetTempPath(), $"raptor-leaves-{Guid.NewGuid():N}.db");
        try
        {
            await using (var sp = new ServiceCollection()
                .AddSingleton(_helpers.ChatClient)
                .AddSingleton(_helpers.Embedder)
                .AddSingleton<IVectorStore>(vectorStore)
                .AddRagNet(rag => rag.UseRaptor(
                    o => o.CorpusGrowthThreshold = 100,
                    leafStorePath: leafPath))
                .BuildServiceProvider())
            {
                var ingestor = sp.GetRequiredService<IIngestor>();
                await IngestAsync(ingestor, "doc-a", paragraphs: 3, ct);
                await IngestAsync(ingestor, "doc-b", paragraphs: 2, ct);

                var leaves = await sp.GetRequiredService<IRaptorLeafStore>().GetAllLeavesAsync(ct);

                Assert.Equal(["doc-a", "doc-b"], leaves.Select(l => l.DocumentId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal);

                // A shorter version replaces the document's leaves rather than leaving a tail (#338).
                Assert.Equal(3, leaves.Count(l => string.Equals(l.DocumentId, "doc-a", StringComparison.Ordinal)));
                await IngestAsync(ingestor, "doc-a", paragraphs: 1, ct);
                leaves = await sp.GetRequiredService<IRaptorLeafStore>().GetAllLeavesAsync(ct);
                Assert.Equal(1, leaves.Count(l => string.Equals(l.DocumentId, "doc-a", StringComparison.Ordinal)));
                Assert.Equal(2, leaves.Count(l => string.Equals(l.DocumentId, "doc-b", StringComparison.Ordinal)));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(leafPath);
        }
    }

    /// <summary>
    /// Per-document summaries follow the leaves under the document's own id, so a shorter version
    /// with a smaller tree has to leave neither old leaves nor old summaries (#1368).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AShorterVersion_LeavesNoSummaryOfTheOldTree(bool storeLeafChunks)
    {
        var ct = TestContext.Current.CancellationToken;
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(8);
        using var vectorStore = new InMemoryVectorStore();
        await using var sp = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton(_helpers.Embedder)
            .AddSingleton<IVectorStore>(vectorStore)
            .AddRagNet(rag => rag.UseRaptor(o =>
            {
                o.TreeScope = RaptorTreeScope.PerDocument;
                o.StoreLeafChunks = storeLeafChunks;
            }))
            .BuildServiceProvider();
        var ingestor = sp.GetRequiredService<IIngestor>();

        var before = await IngestAsync(ingestor, "doc-a", paragraphs: 12, ct);
        Assert.Equal(before, await CountAsync(vectorStore, ct));
        var after = await IngestAsync(ingestor, "doc-a", paragraphs: 3, ct);

        Assert.NotEqual(0, after);
        Assert.Equal(after, await CountAsync(vectorStore, ct));
    }

    /// <summary>
    /// One cluster over every leaf ends the tree without a summary. The leaves are then all there is
    /// of the document, so they are stored although <c>StoreLeafChunks</c> is off (#1368).
    /// </summary>
    [Fact]
    public async Task ATreeWithoutSummaries_StoresTheLeaves_WhenStoreLeafChunksIsOff()
    {
        var ct = TestContext.Current.CancellationToken;
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(8);
        using var vectorStore = new InMemoryVectorStore();
        await using var sp = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton(_helpers.Embedder)
            .AddSingleton<IVectorStore>(vectorStore)
            .AddRagNet(rag => rag.UseRaptor(o =>
            {
                o.TreeScope = RaptorTreeScope.PerDocument;
                o.StoreLeafChunks = false;
                o.MinChunksForRaptor = 2;
                o.MaxClusters = 2;
            }))
            .BuildServiceProvider();

        var stored = await IngestAsync(sp.GetRequiredService<IIngestor>(), "doc-a", paragraphs: 2, ct);

        Assert.Equal(2, stored);
        Assert.Equal(2, await CountAsync(vectorStore, ct));
    }

    private static async Task<int> CountAsync(InMemoryVectorStore store, CancellationToken ct) =>
        (await store.GetChunksAsync([.. Enumerable.Range(0, 100).Select(i => new ChunkKey("doc-a", i))], ct)).Count;
}
