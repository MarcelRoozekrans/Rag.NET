using Microsoft.Extensions.AI;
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
/// With embedding versioning on, storage writes the model identity on the vector store's copy of
/// each chunk, and on no other copy (#1104).
/// </summary>
public sealed class StorageEmbeddingModelStampTests : IDisposable
{
    private const string Key = "embedding_model";

    private static readonly SparseVector Sparse = new() { Indices = new[] { 1 }, Values = new[] { 1f } };

    private readonly InMemoryVectorStore _store = new();
    private readonly InMemoryBm25Index _bm25 = new();
    private readonly IRagDataManager _dataManager = Substitute.For<IRagDataManager>();
    private IReadOnlyList<TextChunk> _tracked = [];

    public StorageEmbeddingModelStampTests() =>
        _dataManager.When(d => d.Add(Arg.Any<DocumentMetadata>(), Arg.Any<IReadOnlyList<TextChunk>>()))
            .Do(call => _tracked = [.. call.Arg<IReadOnlyList<TextChunk>>()]);

    public void Dispose()
    {
        _store.Dispose();
        _bm25.Dispose();
    }

    [Fact]
    public async Task TheVectorStoresCopy_CarriesTheModel_AndNoOtherCopyDoes()
    {
        var ctx = Context(("doc-1", 0), ("doc-1", 1));

        await RunAsync(Sut(), ctx);

        var stored = await StoredAsync("doc-1");
        Assert.Equal(2, stored.Count);
        Assert.All(stored, c =>
        {
            Assert.Equal<MetadataValue>("model-a", c.Metadata[Key]);
            Assert.Equal<MetadataValue>("kept", c.Metadata["tag"]);
        });
        Assert.All(ctx.EmbeddedChunks, c => Assert.False(c.Chunk.Metadata.ContainsKey(Key)));
        Assert.Equal(2, _tracked.Count);
        Assert.All(_tracked, c => Assert.False(c.Metadata.ContainsKey(Key)));
        var keywordHits = _bm25.Search("text", topK: 10);
        Assert.Equal(2, keywordHits.Count);
        Assert.All(keywordHits, h => Assert.False(h.chunk.Metadata.ContainsKey(Key)));
    }

    [Fact]
    public async Task ThePurposeProfile_IsPartOfTheStamp()
    {
        var sut = Sut();
        sut.EmbeddingPurposeOptions = new EmbeddingPurposeOptions("e5", _ => null);

        await RunAsync(sut, Context(("doc-1", 0)));

        Assert.Equal<MetadataValue>("model-a#purpose=e5", Assert.Single(await StoredAsync("doc-1")).Metadata[Key]);
    }

    /// <remarks>The corpus RAPTOR tree travels in the batch of the ingest that built it.</remarks>
    [Fact]
    public async Task AnotherDocumentsChunksInTheBatch_CarryTheModelToo()
    {
        await RunAsync(Sut(), Context(("doc-1", 0), ("raptor://corpus-tree", 0)));

        Assert.Equal<MetadataValue>("model-a", Assert.Single(await StoredAsync("raptor://corpus-tree")).Metadata[Key]);
    }

    /// <remarks>The sparse write stores the chunk again, metadata included, so it must not drop the stamp.</remarks>
    [Fact]
    public async Task TheSparseWrite_KeepsTheStamp()
    {
        var ctx = Context(("doc-1", 0));
        ctx.SparseVectors = [Sparse];

        await RunAsync(Sut(), ctx);

        var hit = Assert.Single(await _store.SearchSparseAsync(
            Sparse, new SearchOptions { TopK = 10 }, TestContext.Current.CancellationToken));
        Assert.Equal<MetadataValue>("model-a", hit.Chunk.Metadata[Key]);
        Assert.Equal<MetadataValue>("model-a", Assert.Single(await StoredAsync("doc-1")).Metadata[Key]);
    }

    [Fact]
    public async Task AValueTheChunkBrought_IsReplacedInTheVectorStore()
    {
        var ctx = Context(("doc-1", 0));
        ctx.EmbeddedChunks[0].Chunk.Metadata[Key] = "someone-elses";

        await RunAsync(Sut(), ctx);

        Assert.Equal<MetadataValue>("model-a", Assert.Single(await StoredAsync("doc-1")).Metadata[Key]);
    }

    [Theory]
    [InlineData(false, "model-a")]
    [InlineData(true, null)]
    public async Task WithoutVersioningOrWithoutAnIdentity_NothingIsStamped(bool versioning, string? modelId)
    {
        var sut = Sut();
        sut.VersionStore = versioning ? sut.VersionStore : null;
        sut.VersioningOptions = new EmbeddingVersioningOptions { ModelId = modelId };

        await RunAsync(sut, Context(("doc-1", 0)));

        Assert.False(Assert.Single(await StoredAsync("doc-1")).Metadata.ContainsKey(Key));
    }

    private StorageBehavior Sut() => new()
    {
        VectorStore = _store,
        Bm25Index = _bm25,
        DataManager = _dataManager,
        VersionStore = Substitute.For<IEmbeddingVersionStore>(),
        VersioningOptions = new EmbeddingVersioningOptions { ModelId = "model-a" },
    };

    private static async Task RunAsync(StorageBehavior sut, IngestionContext ctx) =>
        _ = await sut.HandleAsync(
            ctx, TestContext.Current.CancellationToken, (_, _) => throw new InvalidOperationException("storage is terminal"));

    private async Task<IReadOnlyList<TextChunk>> StoredAsync(string documentId) =>
        await _store.GetChunksAsync(
            [.. Enumerable.Range(0, 5).Select(i => new ChunkKey(documentId, i))], TestContext.Current.CancellationToken);

    private static IngestionContext Context(params (string DocumentId, int Index)[] chunks)
    {
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "doc-1.txt" },
        };
        foreach (var (documentId, index) in chunks)
        {
            var chunk = new TextChunk
            {
                Text = "text",
                DocumentId = new DocumentId(documentId),
                ChunkIndex = index,
                Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["tag"] = "kept" },
            };
            ctx.Chunks.Add(chunk);
            ctx.EmbeddedChunks.Add(new EmbeddedChunk { Chunk = chunk, Embedding = new float[] { 0.5f } });
        }

        return ctx;
    }
}
