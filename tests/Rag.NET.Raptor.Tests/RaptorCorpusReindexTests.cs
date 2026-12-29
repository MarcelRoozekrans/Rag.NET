using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Raptor.Store;
using Rag.NET.Storage;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// <c>ReindexStaleAsync</c> on a pipeline with a corpus RAPTOR tree (#1104). The tree and the leaf
/// store belong to no document the run knows, so only the participant's corpus pass reaches them.
/// </summary>
public sealed class RaptorCorpusReindexTests : IDisposable
{
    private const string OldModel = "old-model";
    private const string NewModel = "new-model";

    private readonly RaptorTestContext _helpers = new();
    private readonly InMemoryVectorStore _store = new();
    private readonly EmbeddingVersioningOptions _versioning = new() { ModelId = OldModel };
    private readonly Dictionary<string, (string ModelId, int Dimension)> _stamps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<TextChunk>> _tracked = new(StringComparer.Ordinal);
    private readonly PurposeRecordingEmbeddingGenerator _embedder;

    public RaptorCorpusReindexTests()
    {
        _embedder = new PurposeRecordingEmbeddingGenerator { VectorFor = text => VectorOf(_versioning.ModelId!, text) };
        _helpers.SetupChatClient("a summary");
    }

    public void Dispose()
    {
        _store.Dispose();
        _embedder.Dispose();
    }

    [Fact]
    public async Task Reindex_ReembedsTheCorpusTreeAndItsLeavesOnce_WithNoChatCall()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sp = Build();
        await IngestAsync(sp, "doc-a", ct);
        await IngestAsync(sp, "doc-b", ct);
        var before = await TreeAsync(ct);
        Assert.NotEmpty(before);
        var chatCalls = _helpers.ChatClient.ReceivedCalls().Count();

        var result = await SwitchModelAndReindexAsync(sp, ct);

        Assert.Empty(result.Failed);
        Assert.Equal(
            ["doc-a", "doc-b", RaptorCorpusDocumentId.Leaves, RaptorCorpusDocumentId.Value],
            result.Reindexed.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var after = await TreeAsync(ct);
        Assert.Equal(before.Select(c => (c.ChunkIndex, c.Text)), after.Select(c => (c.ChunkIndex, c.Text)));
        Assert.Equal(before.Select(c => c.Metadata["raptor_child_ids"]), after.Select(c => c.Metadata["raptor_child_ids"]));
        Assert.All(after, c => Assert.Equal<MetadataValue>(NewModel, c.Metadata["embedding_model"]));

        // The two models' vectors are orthogonal, so a match means the new model made the vector.
        var hits = await _store.SearchAsync(
            VectorOf(NewModel, after[0].Text), new SearchOptions { TopK = 100, MinScore = 0.99 }, ct);
        Assert.Equal(after.Count, hits.Count(h => IsTree(h.Chunk)));

        var leaves = await sp.GetRequiredService<IRaptorLeafStore>().GetAllLeavesAsync(ct);
        Assert.NotEmpty(leaves);
        Assert.All(leaves, l => Assert.Equal(VectorOf(NewModel, l.Text), l.Embedding));

        // Nothing is stale any more, so a second run embeds only the probe that learns the dimension.
        var inputs = _embedder.Calls.Sum(c => c.Inputs.Count);
        var second = await SwitchModelAndReindexAsync(sp, ct);
        Assert.Empty(second.Reindexed);
        Assert.Equal(1, _embedder.Calls.Sum(c => c.Inputs.Count) - inputs);
        Assert.Equal(chatCalls, _helpers.ChatClient.ReceivedCalls().Count());
    }

    [Fact]
    public async Task Ingest_NamesTheModelOnEachLeaf_OnlyWithVersioningOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var on = Build();
        await using var off = Build(s => s.RemoveAll<IEmbeddingVersionStore>());
        await IngestAsync(on, "doc-a", ct);
        await IngestAsync(off, "doc-a", ct);

        Assert.All(await LeavesAsync(on), l => Assert.Equal(OldModel, l.EmbeddingModel));
        Assert.All(await LeavesAsync(off), l => Assert.Null(l.EmbeddingModel));

        async Task<IReadOnlyList<RaptorLeaf>> LeavesAsync(ServiceProvider sp)
        {
            var leaves = await sp.GetRequiredService<IRaptorLeafStore>().GetAllLeavesAsync(ct);
            Assert.NotEmpty(leaves);
            return leaves;
        }
    }

    private ServiceProvider Build(Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embedder)
            .AddSingleton<IVectorStore>(_store)
            .AddSingleton(DataManager())
            .AddSingleton(VersionStore())
            .AddSingleton(_versioning);
        configureServices?.Invoke(services);
        return services
            .AddRagNet(rag => rag.UseRaptor(
                o =>
                {
                    o.TreeScope = RaptorTreeScope.Corpus;
                    o.CorpusGrowthThreshold = 0;
                    o.MaxClusters = 2;
                    o.MaxTreeDepth = 1;
                },
                leafStorePath: ":memory:"))
            .BuildServiceProvider();
    }

    private IRagDataManager DataManager()
    {
        var dataManager = Substitute.For<IRagDataManager>();
        dataManager.When(d => d.Add(Arg.Any<DocumentMetadata>(), Arg.Any<IReadOnlyList<TextChunk>>()))
            .Do(call => _tracked[call.Arg<DocumentMetadata>().DocumentId.Value] = [.. call.Arg<IReadOnlyList<TextChunk>>()]);
        dataManager.GetChunksAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _tracked.GetValueOrDefault(call.ArgAt<string>(0), []));
        return dataManager;
    }

    private IEmbeddingVersionStore VersionStore()
    {
        var versions = Substitute.For<IEmbeddingVersionStore>();
        versions.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _stamps[call.ArgAt<string>(0)] = (call.ArgAt<string>(1), call.ArgAt<int>(2));
                return Task.CompletedTask;
            });
        versions.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            _stamps.Select(s => new EmbeddingVersionStamp
            {
                DocumentId = s.Key,
                ModelId = s.Value.ModelId,
                Dimension = s.Value.Dimension,
                EmbeddedAt = DateTimeOffset.UnixEpoch,
            }).ToList());
        return versions;
    }

    private static async Task IngestAsync(IServiceProvider sp, string documentId, CancellationToken ct)
    {
        var text = string.Join("\n\n", Enumerable.Range(0, 8).Select(i =>
            $"paragraph {i}. {documentId} " + string.Join(" ", Enumerable.Repeat("telemetry ingestion pipeline text", 12))));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        var result = await sp.GetRequiredService<IIngestor>().IngestAsync(
            stream,
            new DocumentMetadata { DocumentId = new DocumentId(documentId), FileName = "a.txt", ContentType = "text/plain" },
            cancellationToken: ct);
        Assert.True(result.IsSuccess, "ingestion should succeed");
    }

    private async Task<ReindexResult> SwitchModelAndReindexAsync(IServiceProvider sp, CancellationToken ct)
    {
        _versioning.ModelId = NewModel;
        return await sp.GetRequiredService<IRagPipeline>().ReindexStaleAsync(sp, cancellationToken: ct);
    }

    private async Task<List<TextChunk>> TreeAsync(CancellationToken ct)
    {
        var chunks = await _store.GetChunksAsync(
            [.. Enumerable.Range(0, 100).Select(i => new ChunkKey(RaptorCorpusDocumentId.Value, i))], ct);
        return [.. chunks.OrderBy(c => c.ChunkIndex)];
    }

    private static bool IsTree(TextChunk chunk) =>
        string.Equals(chunk.DocumentId.Value, RaptorCorpusDocumentId.Value, StringComparison.Ordinal);

    /// <summary>A vector per text, in a half of the space the other model never uses.</summary>
    private static float[] VectorOf(string modelId, string text)
    {
        var offset = string.Equals(modelId, OldModel, StringComparison.Ordinal) ? 0 : 4;
        var vector = new float[8];
        for (var i = 0; i < text.Length; i++)
            vector[offset + (i % 4)] += text[i];

        var digit = text.FirstOrDefault(char.IsAsciiDigit);
        if (digit != default)
            vector[offset + (digit % 4)] += 50_000;
        return vector;
    }
}
