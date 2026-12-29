using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Polly;
using Polly.Retry;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Resilience;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Pipeline;

/// <summary>
/// <c>StampStoredChunksAsync</c> writes the recorded model on chunks stored before chunks carried
/// one, without embedding anything (#1104).
/// </summary>
public sealed class StampStoredChunksTests : IDisposable
{
    private const string Key = "embedding_model";

    private readonly InMemoryVectorStore _store = new();
    private readonly InMemoryVectorStore _secondary = new();
    private readonly List<EmbeddingVersionStamp> _recorded = [];

    public void Dispose()
    {
        _store.Dispose();
        _secondary.Dispose();
    }

    [Fact]
    public async Task DocumentsOfTwoModels_GetTheirOwn_NoStampIsReplaced_AndTheRestIsCounted()
    {
        Record("doc-a", "model-a");
        Record("doc-b", "model-b");
        await SeedAsync(
            _store,
            Chunk("doc-a", 0), Chunk("doc-a", 1), Chunk("doc-a", 2, stamp: "model-c"),
            Chunk("doc-b", 0), Chunk("doc-unrecorded", 0), Chunk("doc-a", 3, withDocumentId: false));

        var result = await StampAsync(_store);

        Assert.Equal(3, result.Stamped);
        Assert.Equal(2, result.Unstamped);
        Assert.Equal(
            ["doc-a/0=model-a", "doc-a/1=model-a", "doc-a/2=model-c", "doc-a/3=", "doc-b/0=model-b", "doc-unrecorded/0="],
            await StampsAsync(_store));
    }

    [Fact]
    public async Task ASecondCall_ChangesNothing()
    {
        Record("doc-a", "model-a");
        await SeedAsync(_store, Chunk("doc-a", 0));
        _ = await StampAsync(_store);

        var again = await StampAsync(_store);

        Assert.Equal(0, again.Stamped);
        Assert.Equal(0, again.Unstamped);
    }

    /// <remarks>RAPTOR summaries and graph chunks carry no <c>document_id</c> in their metadata.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheGivenModel_StampsWhatIsLeft_WhenEveryRecordedStampNamesIt(bool anyRecorded)
    {
        if (anyRecorded)
            Record("doc-a", "model-a");
        await SeedAsync(
            _store, Chunk("doc-a", 0), Chunk("doc-a", 1, withDocumentId: false), Chunk("doc-a", 2, stamp: "model-c"));

        var result = await StampAsync(_store, "model-a");

        Assert.Equal(2, result.Stamped);
        Assert.Equal(0, result.Unstamped);
        Assert.Equal(["doc-a/0=model-a", "doc-a/1=model-a", "doc-a/2=model-c"], await StampsAsync(_store));
    }

    [Theory]
    [InlineData("model-a", "model-b")]
    [InlineData("model-b", "model-b")]
    public async Task TheGivenModel_IsNotUsed_WhenARecordedStampNamesAnother(string first, string second)
    {
        Record("doc-a", first);
        Record("doc-b", second);
        await SeedAsync(_store, Chunk("doc-a", 0), Chunk("doc-a", 1, withDocumentId: false));

        var result = await StampAsync(_store, "model-a");

        Assert.Equal(1, result.Stamped);
        Assert.Equal(1, result.Unstamped);
        Assert.Equal([$"doc-a/0={first}", "doc-a/1="], await StampsAsync(_store));
    }

    /// <remarks>
    /// The record names the new model, while a chunk without a stamp is one the re-index did not
    /// reach, so either way of stamping would name the wrong model (#1367).
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("model-new")]
    public async Task ADocumentWhoseReindexDidNotFinish_IsLeftAlone(string? unstampedModelId)
    {
        Record("doc-a", "model-new", dimension: 0);
        Record("doc-b", "model-new");
        await SeedAsync(_store, Chunk("doc-a", 0, stamp: "model-new"), Chunk("doc-a", 1), Chunk("doc-b", 0));

        var result = await StampAsync(_store, unstampedModelId);

        Assert.Equal(1, result.Stamped);
        Assert.Equal(1, result.Unstamped);
        Assert.Equal(["doc-a/0=model-new", "doc-a/1=", "doc-b/0=model-new"], await StampsAsync(_store));
    }

    /// <remarks>The version store records what was written, and a federation writes to its primary only.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFederation_IsStampedInItsPrimaryOnly(bool decorated)
    {
        Record("doc-a", "model-a");
        await SeedAsync(_store, Chunk("doc-a", 0));
        await SeedAsync(_secondary, Chunk("doc-a", 0), Chunk("doc-x", 0));
        IVectorStore store = new FederatedVectorStore([_store, _secondary], new FederatedStoreOptions());
        if (decorated)
            store = ResilientVectorStore.Create(store, ResiliencePipeline.Empty);

        var result = await StampAsync(store, "model-a");

        Assert.Equal(1, result.Stamped);
        Assert.Equal(0, result.Unstamped);
        Assert.Equal(["doc-a/0=model-a"], await StampsAsync(_store));
        Assert.Equal(["doc-a/0=", "doc-x/0="], await StampsAsync(_secondary));
    }

    [Fact]
    public async Task ADecoratedStore_IsStampedThroughItsDecorator()
    {
        Record("doc-a", "model-a");
        await SeedAsync(_store, Chunk("doc-a", 0));

        var result = await StampAsync(ResilientVectorStore.Create(_store, ResiliencePipeline.Empty));

        Assert.Equal(1, result.Stamped);
    }

    /// <remarks>The write skips the federation, to leave its other members alone, but not the pipeline.</remarks>
    [Fact]
    public async Task ADecoratedFederation_RetriesTheWriteToItsPrimary()
    {
        Record("doc-a", "model-a");
        var primary = Substitute.For<IVectorStore, IChunkMetadataWritable>();
        var writable = (IChunkMetadataWritable)primary;
        writable.SupportsMetadataWrite.Returns(true);
        writable.SetChunkMetadataAsync(
                Key, "model-a", Arg.Any<IDictionary<string, MetadataValue>?>(), false, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<long>(new IOException("transient")), Task.FromResult(2L));
        var retry = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions { MaxRetryAttempts = 1, Delay = TimeSpan.Zero, UseJitter = false })
            .Build();

        var result = await StampAsync(ResilientVectorStore.Create(
            new FederatedVectorStore([primary, _secondary], new FederatedStoreOptions()), retry));

        Assert.Equal(2, result.Stamped);
    }

    [Fact]
    public async Task AStoreThatCannotSetMetadata_IsRefused_NamingTheReindex()
    {
        Record("doc-a", "model-a");

        var plain = await Assert.ThrowsAsync<NotSupportedException>(() => StampAsync(Substitute.For<IVectorStore>()));
        var decorated = await Assert.ThrowsAsync<NotSupportedException>(
            () => StampAsync(ResilientVectorStore.Create(Substitute.For<IVectorStore>(), ResiliencePipeline.Empty)));

        Assert.All([plain, decorated], e =>
        {
            Assert.Contains(nameof(RagPipelineReindexExtensions.ReindexStaleAsync), e.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(EmbeddingVersioningOptions.IncludeUnstamped), e.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task WithoutAVersionStore_ItIsRefused()
    {
        await using var services = new ServiceCollection().AddSingleton<IVectorStore>(_store).BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Substitute.For<IRagPipeline>().StampStoredChunksAsync(
                services, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("UseEmbeddingVersioning", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABlankModel_IsRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() => StampAsync(_store, " "));

    private async Task<ChunkStampResult> StampAsync(IVectorStore store, string? unstampedModelId = null)
    {
        var versions = Substitute.For<IEmbeddingVersionStore>();
        versions.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_recorded);
        await using var services = new ServiceCollection().AddSingleton(versions).AddSingleton(store).BuildServiceProvider();
        return await Substitute.For<IRagPipeline>().StampStoredChunksAsync(
            services, unstampedModelId, TestContext.Current.CancellationToken);
    }

    private void Record(string documentId, string modelId, int dimension = 1) => _recorded.Add(new EmbeddingVersionStamp
    {
        DocumentId = documentId, ModelId = modelId, Dimension = dimension, EmbeddedAt = DateTimeOffset.UnixEpoch,
    });

    private static Task SeedAsync(InMemoryVectorStore store, params EmbeddedChunk[] chunks) =>
        store.StoreAsync(chunks, TestContext.Current.CancellationToken);

    private static async Task<string[]> StampsAsync(InMemoryVectorStore store)
    {
        var hits = await store.SearchAsync(
            new float[] { 1f }, new SearchOptions { TopK = 100 }, TestContext.Current.CancellationToken);
        return
        [
            .. hits.Select(h => h.Chunk)
                .Select(c => FormattableString.Invariant(
                    $"{c.DocumentId.Value}/{c.ChunkIndex}={(c.Metadata.TryGetValue(Key, out var model) ? model.ToString() : "")}"))
                .Order(StringComparer.Ordinal),
        ];
    }

    private static EmbeddedChunk Chunk(string documentId, int index, string? stamp = null, bool withDocumentId = true)
    {
        var chunk = new TextChunk { Text = "text", DocumentId = new DocumentId(documentId), ChunkIndex = index };
        if (withDocumentId)
            chunk.Metadata["document_id"] = documentId;
        if (stamp is not null)
            chunk.Metadata[Key] = stamp;
        return new EmbeddedChunk { Chunk = chunk, Embedding = new float[] { 1f } };
    }
}
