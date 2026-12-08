using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Tests.Embeddings;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// RAPTOR cluster summaries are stored and searched, so they embed as documents (#888). The hook
/// also applies to <see cref="RaptorOptions.SummaryEmbedder"/>: its vectors live in the same store
/// and are searched by query vectors from the main embedder.
/// </summary>
public class EmbeddingPurposeTests
{
    private readonly RaptorTestContext _helpers = new();

    public EmbeddingPurposeTests() => _helpers.SetupChatClient("Summary of cluster");

    private static RaptorOptions Options() =>
        new() { TreeScope = RaptorTreeScope.PerDocument, MinChunksForRaptor = 2, ReducedDimensionality = 2, MaxTreeDepth = 1 };

    private static PurposeRecordingEmbeddingGenerator Recorder() => new() { VectorFor = _ => new float[8] };

    private static ValueTask<IngestionResult> Done(IngestionContext c, CancellationToken _) =>
        ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = c.EmbeddedChunks.Count });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Summaries_EmbedAsDocument(bool hooked)
    {
        var embedder = Recorder();
        var sut = new RaptorIngestionBehavior(
            _helpers.ChatClient, embedder, hooked ? PurposeHooks.Options() : null, Options(), leafStore: null);

        await sut.HandleAsync(_helpers.CreateContext(chunkCount: 6), CancellationToken.None, Done);

        Assert.NotEmpty(embedder.Calls);
        Assert.All(embedder.Calls, c => Assert.Same(hooked ? PurposeHooks.Document : null, c.Options));
    }

    [Fact]
    public async Task TheExistingConstructor_PassesNoOptions()
    {
        var embedder = Recorder();
        var sut = new RaptorIngestionBehavior(_helpers.ChatClient, embedder, Options());

        await sut.HandleAsync(_helpers.CreateContext(chunkCount: 6), CancellationToken.None, Done);

        Assert.NotEmpty(embedder.Calls);
        Assert.All(embedder.Calls, c => Assert.Null(c.Options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UseEmbeddingPurpose_ReachesTheRegisteredBehaviour_AndASummaryEmbedder(bool separateSummaryEmbedder)
    {
        var main = Recorder();
        var summary = Recorder();
        var sp = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(main)
            .AddSingleton(Substitute.For<IVectorStore>())
            .AddRagNet(rag => rag
                .UseRaptor(o =>
                {
                    o.TreeScope = RaptorTreeScope.PerDocument;
                    o.MinChunksForRaptor = 2;
                    o.ReducedDimensionality = 2;
                    o.MaxTreeDepth = 1;
                    if (separateSummaryEmbedder)
                        o.SummaryEmbedder = summary;
                })
                .UseEmbeddingPurpose("test", PurposeHooks.Options().Hook))
            .BuildServiceProvider();

        await sp.GetRequiredService<RaptorIngestionBehavior>()
            .HandleAsync(_helpers.CreateContext(chunkCount: 6), CancellationToken.None, Done);

        var used = separateSummaryEmbedder ? summary : main;
        Assert.NotEmpty(used.Calls);
        Assert.All(used.Calls, c => Assert.Same(PurposeHooks.Document, c.Options));
    }
}
