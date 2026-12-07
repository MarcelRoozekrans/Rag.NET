using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

/// <summary>
/// The purpose profile joins the embedding model identity (#888), so documents embedded before the
/// hook, or under another profile, are found stale; identities without a hook do not change.
/// </summary>
public class PurposeProfileIdentityTests
{
    private const string Model = "provider/model";

    private sealed class VersionStore : IEmbeddingVersionStore
    {
        public Dictionary<string, (string ModelId, int Dimension)> Rows { get; } = new(StringComparer.Ordinal);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetAsync(string documentId, string modelId, int dimension, CancellationToken cancellationToken = default)
        {
            Rows[documentId] = (modelId, dimension);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<EmbeddingVersionStamp>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EmbeddingVersionStamp>>(
            [
                .. Rows.Select(kv => new EmbeddingVersionStamp
                {
                    DocumentId = kv.Key, ModelId = kv.Value.ModelId, Dimension = kv.Value.Dimension,
                    EmbeddedAt = DateTimeOffset.UtcNow,
                }),
            ]);

        public Task RemoveAsync(string documentId, CancellationToken cancellationToken = default)
        {
            Rows.Remove(documentId);
            return Task.CompletedTask;
        }
    }

    /// <summary>A recording embedder that names its model, so the identity resolves.</summary>
    private sealed class NamedEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public PurposeRecordingEmbeddingGenerator Inner { get; } = new();

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Inner.GenerateAsync(values, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata)
                ? new EmbeddingGeneratorMetadata("provider", defaultModelId: "model")
                : null;

        public void Dispose() { }
    }

    private static IRagDataManager DataManagerWith(string documentId, params string[] texts)
    {
        var dataManager = Substitute.For<IRagDataManager>();
        IReadOnlyList<TextChunk> chunks =
            [.. texts.Select((t, i) => new TextChunk { Text = t, DocumentId = new DocumentId(documentId), ChunkIndex = i })];
        dataManager.GetChunksAsync(documentId, Arg.Any<CancellationToken>()).Returns(chunks);
        return dataManager;
    }

    [Theory]
    [InlineData(null, Model)]
    [InlineData("e5", Model + "#purpose=e5")]
    public async Task StorageBehavior_StampsTheIdentityWithTheProfile(string? profile, string expected)
    {
        var versions = new VersionStore();
        var sut = new StorageBehavior
        {
            VectorStore = Substitute.For<IVectorStore>(),
            Bm25Index = Substitute.For<IBm25Index>(),
            VersionStore = versions,
            Embedder = new NamedEmbedder(),
            EmbeddingPurposeOptions = profile is null ? null : PurposeHooks.Options(profile),
        };
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = new DocumentMetadata
            {
                DocumentId = new DocumentId("doc-1"), FileName = "a.txt", ContentType = "text/plain",
            },
        };
        ctx.EmbeddedChunks.Add(new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "a", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 },
            Embedding = new float[] { 1f, 2f, 3f },
        });

        await sut.HandleAsync(ctx, TestContext.Current.CancellationToken,
            (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 1 }));

        Assert.Equal((expected, 3), versions.Rows["doc-1"]);
    }

    [Fact]
    public async Task ReindexStale_WithAHook_ReEmbedsADocumentStampedBeforeIt()
    {
        var versions = new VersionStore();
        versions.Rows["doc-1"] = (Model, 3);
        var embedder = new NamedEmbedder();

        var result = await Substitute.For<IRagPipeline>().ReindexStaleAsync(
            versions, embedder, Substitute.For<IVectorStore>(), PurposeHooks.Options("e5"),
            DataManagerWith("doc-1", "a"), options: null, ingestionOptions: null, sparseGenerator: null, logger: null,
            TestContext.Current.CancellationToken);

        Assert.Equal(["doc-1"], result.Reindexed);
        Assert.Equal((Model + "#purpose=e5", 3), versions.Rows["doc-1"]);
    }

    [Fact]
    public async Task ReindexStale_WithAHook_ProbesTheDimensionAsDocument_ForADocumentUnderTheSameProfile()
    {
        var versions = new VersionStore();
        versions.Rows["doc-1"] = (Model + "#purpose=e5", 3);
        var embedder = new NamedEmbedder();

        var result = await Substitute.For<IRagPipeline>().ReindexStaleAsync(
            versions, embedder, Substitute.For<IVectorStore>(), PurposeHooks.Options("e5"),
            DataManagerWith("doc-1", "a"), options: null, ingestionOptions: null, sparseGenerator: null, logger: null,
            TestContext.Current.CancellationToken);

        Assert.Empty(result.Reindexed);
        var probe = Assert.Single(embedder.Inner.Calls);
        Assert.Same(PurposeHooks.Document, probe.Options);
    }

    [Fact]
    public async Task ReindexStale_WithoutAHook_LeavesAnUnprofiledStampFresh()
    {
        var versions = new VersionStore();
        versions.Rows["doc-1"] = (Model, 3);

        var result = await Substitute.For<IRagPipeline>().ReindexStaleAsync(
            versions, new NamedEmbedder(), Substitute.For<IVectorStore>(), DataManagerWith("doc-1", "a"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result.Reindexed);
    }

    [Fact]
    public async Task ReindexStale_TheServiceProviderOverload_UsesTheRegisteredProfile()
    {
        var versions = new VersionStore();
        versions.Rows["doc-1"] = (Model, 3);
        var sp = new ServiceCollection()
            .AddSingleton<IEmbeddingVersionStore>(versions)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new NamedEmbedder())
            .AddSingleton(Substitute.For<IVectorStore>())
            .AddSingleton(DataManagerWith("doc-1", "a"))
            .AddSingleton(Substitute.For<IChatClient>())
            .AddRagNet(rag => rag.UseEmbeddingPurpose("e5", _ => null))
            .BuildServiceProvider();

        var result = await Substitute.For<IRagPipeline>().ReindexStaleAsync(
            sp, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["doc-1"], result.Reindexed);
    }
}
