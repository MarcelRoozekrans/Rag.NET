using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Xunit;

namespace Rag.NET.Tests.Pipeline;

/// <summary>
/// <see cref="IReindexParticipant"/> (#1189): stores outside core re-embed with the documents, in
/// two phases around core's delete and store, and once per run for corpus-level data.
/// </summary>
public partial class ReindexStaleTests
{
    /// <summary>
    /// Logs its prepare and write into the vector store's operation log, so a test sees the order,
    /// and embeds its own text through the run's embedding.
    /// </summary>
    private sealed class FakeParticipant(List<string> log) : IReindexParticipant
    {
        public Func<string, bool> Holds { get; init; } = _ => true;
        public Exception? FailPrepare { get; set; }
        public Exception? FailWrite { get; set; }
        public IReadOnlyList<ReindexOutcome> CorpusOutcomes { get; init; } = [];
        public Exception? FailCorpus { get; init; }
        public List<string> Prepared { get; } = [];
        public List<(string ModelId, ReadOnlyMemory<float> Vector)> Written { get; } = [];
        public List<ReindexCorpusMode> CorpusModes { get; } = [];
        public List<string> CorpusModelIds { get; } = [];

        public async Task<IReindexWrite?> PrepareDocumentAsync(
            string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default)
        {
            log.Add($"prepare:{documentId}");
            Prepared.Add(documentId);
            if (FailPrepare is not null)
                throw FailPrepare;
            if (!Holds(documentId))
                return null;

            var vectors = await embedding.EmbedDocumentsAsync([$"graph of {documentId}"], cancellationToken);
            return new Write(this, log, documentId, embedding.ModelId, vectors[0]);
        }

        public Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
            ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default)
        {
            CorpusModes.Add(mode);
            CorpusModelIds.Add(embedding.ModelId);
            if (FailCorpus is not null)
                throw FailCorpus;
            return Task.FromResult(CorpusOutcomes);
        }

        private sealed class Write(
            FakeParticipant owner, List<string> log, string documentId, string modelId, ReadOnlyMemory<float> vector)
            : IReindexWrite
        {
            public Task WriteAsync(CancellationToken cancellationToken = default)
            {
                owner.Written.Add((modelId, vector));
                log.Add($"write:{documentId}");
                if (owner.FailWrite is not null)
                    throw owner.FailWrite;
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>A version store that logs its stamps into the same operation log.</summary>
    private sealed class LoggingVersionStore(FakeVersionStore inner, List<string> log) : IEmbeddingVersionStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetAsync(string documentId, string modelId, int dimension, CancellationToken cancellationToken = default)
        {
            log.Add($"stamp:{documentId}");
            return inner.SetAsync(documentId, modelId, dimension, cancellationToken);
        }

        public Task<IReadOnlyList<EmbeddingVersionStamp>> GetAllAsync(CancellationToken cancellationToken = default) =>
            inner.GetAllAsync(cancellationToken);

        public Task RemoveAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.RemoveAsync(documentId, cancellationToken);
    }

    private static Task<ReindexResult> ReindexWith(
        IEmbeddingVersionStore versionStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IVectorStore vectorStore,
        IRagDataManager? dataManager,
        IEnumerable<IReindexParticipant> participants,
        EmbeddingPurposeOptions? purposes = null,
        EmbeddingVersioningOptions? options = null) =>
        Pipeline().ReindexStaleAsync(
            versionStore, embedder, vectorStore, purposes, participants, dataManager, options,
            ingestionOptions: null, sparseGenerator: null, logger: null, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AParticipant_PreparesBeforeTheDelete_AndWritesAfterTheStore_BeforeTheStamp()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var vectorStore = new RecordingVectorStore();
        var participant = new FakeParticipant(vectorStore.Operations);

        var result = await ReindexWith(
            new LoggingVersionStore(versionStore, vectorStore.Operations), CurrentEmbedder(), vectorStore,
            MakeDataManager(("doc-1", ["a", "b"])), [participant]);

        Assert.Equal(["doc-1"], result.Reindexed);
        // The first stamp says unfinished, the last is the real one (#1367).
        Assert.Equal(["prepare:doc-1", "stamp:doc-1", "delete:doc-1", "store:2", "write:doc-1", "stamp:doc-1"], vectorStore.Operations);
        var written = Assert.Single(participant.Written);
        Assert.Equal(CurrentModel, written.ModelId);
        Assert.Equal(3, written.Vector.Length);
    }

    [Fact]
    public async Task AParticipant_EmbedsAsDocument_ThroughThePurposeHook_InTheRunsBatches()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var embedder = new PurposeRecordingEmbeddingGeneratorWithModel();
        var participant = new FakeParticipant([]);

        var result = await ReindexWith(
            versionStore, embedder, new RecordingVectorStore(), MakeDataManager(("doc-1", ["a"])), [participant],
            purposes: Embeddings.PurposeHooks.Options("e5"));

        Assert.Equal(["doc-1"], result.Reindexed);
        var graphCall = Assert.Single(embedder.Calls, c => c.Inputs.SequenceEqual(["graph of doc-1"], StringComparer.Ordinal));
        Assert.Same(Embeddings.PurposeHooks.Document, graphCall.Options);
        Assert.Equal(CurrentModel + "#purpose=e5", participant.Written[0].ModelId);
    }

    [Fact]
    public async Task AParticipantThatHoldsNothing_ReturnsNoWrite_AndTheDocumentIsReindexed()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var vectorStore = new RecordingVectorStore();
        var participant = new FakeParticipant(vectorStore.Operations) { Holds = _ => false };

        var result = await ReindexWith(
            versionStore, CurrentEmbedder(), vectorStore, MakeDataManager(("doc-1", ["a"])), [participant]);

        Assert.Equal(["doc-1"], result.Reindexed);
        Assert.Equal(["prepare:doc-1", "delete:doc-1", "store:1"], vectorStore.Operations);
        Assert.Equal((CurrentModel, 3), versionStore.Rows["doc-1"]);
    }

    [Fact]
    public async Task AFailedPrepare_FailsTheDocument_WritesNothing_AndTheNextRunRetriesIt()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var vectorStore = new RecordingVectorStore();
        var participant = new FakeParticipant(vectorStore.Operations) { FailPrepare = new InvalidOperationException("graph read boom") };
        var dataManager = MakeDataManager(("doc-1", ["a"]));

        var first = await ReindexWith(versionStore, CurrentEmbedder(), vectorStore, dataManager, [participant]);

        var failure = Assert.Single(first.Failed);
        Assert.Equal("doc-1", failure.DocumentId);
        Assert.Contains("graph read boom", failure.Error, StringComparison.Ordinal);
        Assert.Empty(first.Reindexed);
        Assert.Equal(["prepare:doc-1"], vectorStore.Operations);
        Assert.Equal(("legacy-model", 3), versionStore.Rows["doc-1"]);

        participant.FailPrepare = null;
        var second = await ReindexWith(versionStore, CurrentEmbedder(), vectorStore, dataManager, [participant]);

        Assert.Equal(["doc-1"], second.Reindexed);
        Assert.Single(participant.Written);
        Assert.Equal((CurrentModel, 3), versionStore.Rows["doc-1"]);
    }

    [Fact]
    public async Task AFailedWrite_FailsTheDocument_AndLeavesAnUnfinishedStamp()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var vectorStore = new RecordingVectorStore();
        var participant = new FakeParticipant(vectorStore.Operations) { FailWrite = new InvalidOperationException("graph write boom") };
        var dataManager = MakeDataManager(("doc-1", ["a"]));

        var first = await ReindexWith(versionStore, CurrentEmbedder(), vectorStore, dataManager, [participant]);

        var failure = Assert.Single(first.Failed);
        Assert.Contains("graph write boom", failure.Error, StringComparison.Ordinal);
        Assert.Equal((CurrentModel, 0), versionStore.Rows["doc-1"]);

        participant.FailWrite = null;
        var second = await ReindexWith(versionStore, CurrentEmbedder(), vectorStore, dataManager, [participant]);

        Assert.Equal(["doc-1"], second.Reindexed);
        Assert.Equal((CurrentModel, 3), versionStore.Rows["doc-1"]);
    }

    [Fact]
    public async Task AFreshDocument_PreparesNoParticipant()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = (CurrentModel, 3);
        var participant = new FakeParticipant([]);

        var result = await ReindexWith(
            versionStore, CurrentEmbedder(), new RecordingVectorStore(), MakeDataManager(("doc-1", ["a"])), [participant]);

        Assert.Empty(result.Reindexed);
        Assert.Empty(participant.Prepared);
    }

    [Fact]
    public async Task AnUnstampedDocument_IncludedInTheRun_PreparesTheParticipant()
    {
        var versionStore = new FakeVersionStore();
        var participant = new FakeParticipant([]);
        var dataManager = WithDocuments(MakeDataManager(("doc-1", ["a"])), "doc-1");

        var result = await ReindexWith(
            versionStore, CurrentEmbedder(), new RecordingVectorStore(), dataManager, [participant],
            options: new EmbeddingVersioningOptions { IncludeUnstamped = true });

        Assert.Equal(["doc-1"], result.Reindexed);
        Assert.Equal(["doc-1"], participant.Prepared);
    }

    [Fact]
    public async Task TheCorpusPass_RunsOncePerRun_AndItsOutcomesLandInTheResult()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var participant = new FakeParticipant([])
        {
            CorpusOutcomes =
            [
                new ReindexOutcome("set-a", ReindexOutcomeKind.Reindexed),
                new ReindexOutcome("set-b", ReindexOutcomeKind.ReportedStale),
                new ReindexOutcome("set-c", ReindexOutcomeKind.Failed, "set boom"),
                new ReindexOutcome("set-d", ReindexOutcomeKind.Unstamped),
            ],
        };

        var result = await ReindexWith(
            versionStore, CurrentEmbedder(), new RecordingVectorStore(), MakeDataManager(("doc-1", ["a"])), [participant],
            options: new EmbeddingVersioningOptions { IncludeUnstamped = true });

        Assert.Equal(["doc-1", "set-a"], result.Reindexed);
        Assert.Equal(["set-b"], result.ReportedStale);
        Assert.Equal([("set-c", "set boom")], result.Failed);
        Assert.Equal(["set-d"], result.Unstamped);
        var mode = Assert.Single(participant.CorpusModes);
        Assert.False(mode.ReportOnly);
        Assert.True(mode.IncludeUnstamped);
        Assert.Equal([CurrentModel], participant.CorpusModelIds);
    }

    [Fact]
    public async Task WithoutADataManager_TheCorpusPassOnlyReports()
    {
        var participant = new FakeParticipant([]);

        _ = await ReindexWith(new FakeVersionStore(), CurrentEmbedder(), new RecordingVectorStore(), dataManager: null, [participant]);

        var mode = Assert.Single(participant.CorpusModes);
        Assert.True(mode.ReportOnly);
        Assert.False(mode.IncludeUnstamped);
    }

    [Fact]
    public async Task ACorpusPassThatThrows_IsListedUnderTheParticipantsTypeName_AndTheRunCompletes()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var throwing = new FakeParticipant([]) { FailCorpus = new InvalidOperationException("corpus boom") };
        var other = new FakeParticipant([]) { CorpusOutcomes = [new ReindexOutcome("set-a", ReindexOutcomeKind.Reindexed)] };

        var result = await ReindexWith(
            versionStore, CurrentEmbedder(), new RecordingVectorStore(), MakeDataManager(("doc-1", ["a"])), [throwing, other]);

        Assert.Equal(["doc-1", "set-a"], result.Reindexed);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(typeof(FakeParticipant).FullName, failure.DocumentId);
        Assert.Contains("corpus boom", failure.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheServiceProviderOverload_ResolvesTheParticipants()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        var vectorStore = new RecordingVectorStore();
        var participant = new FakeParticipant(vectorStore.Operations);

        var services = new ServiceCollection()
            .AddSingleton<IEmbeddingVersionStore>(versionStore)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(CurrentEmbedder())
            .AddSingleton<IVectorStore>(vectorStore)
            .AddSingleton(MakeDataManager(("doc-1", ["a"])))
            .AddSingleton<IReindexParticipant>(participant)
            .BuildServiceProvider();

        var result = await Pipeline().ReindexStaleAsync(services, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["doc-1"], result.Reindexed);
        Assert.Equal(["prepare:doc-1", "delete:doc-1", "store:1", "write:doc-1"], vectorStore.Operations);
        Assert.Single(participant.CorpusModes);
    }

    [Fact]
    public async Task TheExplicitOverloadsWithoutParticipants_CallNone()
    {
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("legacy-model", 3);
        versionStore.Rows["doc-2"] = ("legacy-model", 3);
        var vectorStore = new RecordingVectorStore();
        var dataManager = MakeDataManager(("doc-1", ["a"]), ("doc-2", ["b"]));

        var result = await Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), vectorStore, dataManager, cancellationToken: TestContext.Current.CancellationToken);
        var purposed = await Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), vectorStore, embeddingPurpose: null, dataManager, options: null,
            ingestionOptions: null, sparseGenerator: null, logger: null, TestContext.Current.CancellationToken);

        Assert.Equal(["doc-1", "doc-2"], result.Reindexed);
        Assert.Empty(purposed.Reindexed);
        Assert.DoesNotContain(vectorStore.Operations, op => op.StartsWith("prepare:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheExplicitOverloadWithParticipants_ThrowsOnANullCollection()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ReindexWith(new FakeVersionStore(), CurrentEmbedder(), new RecordingVectorStore(), null, participants: null!));
    }

    /// <summary>The recording generator, with the model metadata the version stamp needs.</summary>
    private sealed class PurposeRecordingEmbeddingGeneratorWithModel : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly Embeddings.PurposeRecordingEmbeddingGenerator _inner = new();

        public IReadOnlyList<(IReadOnlyList<string> Inputs, EmbeddingGenerationOptions? Options)> Calls => _inner.Calls;

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.GenerateAsync(values, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata)
                ? new EmbeddingGeneratorMetadata("openai", defaultModelId: "text-embedding-3-small")
                : null;

        public void Dispose() => _inner.Dispose();
    }

    /// <summary>A store that replaces by key and can delete a range, over an in-memory one.</summary>
    private sealed class RangeStore : IVectorStore, IDisposable
    {
        public Rag.NET.Storage.InMemoryVectorStore Inner { get; } = new();
        public List<string> Operations { get; } = [];
        public bool FailWrites { get; set; }

        /// <summary>How many chunks a failing write stores before it throws.</summary>
        public int StoredBeforeFailure { get; set; }
        public bool SupportsDeleteChunkIndexRange => true;

        public async Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            if (FailWrites)
            {
                await Inner.StoreAsync([.. chunks.Take(StoredBeforeFailure)], cancellationToken);
                throw new InvalidOperationException("the store is down");
            }

            Operations.Add($"store:{chunks.Count}");
            await Inner.StoreAsync(chunks, cancellationToken);
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
        {
            Operations.Add("delete-all");
            return Inner.DeleteByDocumentIdAsync(documentId, cancellationToken);
        }

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
        {
            Operations.Add("trim");
            return Inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
        }

        public async Task<List<int>> IndicesAsync()
        {
            var keys = Enumerable.Range(-5, 20).Select(i => new ChunkKey("doc-1", i)).ToList();
            return [.. (await Inner.GetChunksAsync(keys, TestContext.Current.CancellationToken)).Select(c => c.ChunkIndex).Order()];
        }

        public void Dispose() => Inner.Dispose();
    }

    /// <summary>Keeps one chunk of its own in the document store, at index 2.</summary>
    private sealed class DocumentStoreParticipant(RangeStore store, string chunkDocumentId = "doc-1") : IReindexParticipant
    {
        public IVectorStore? DocumentStore => store;

        public int Prepared { get; private set; }

        public Task<IReindexWrite?> PrepareDocumentAsync(
            string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default)
        {
            Prepared++;
            return Task.FromResult<IReindexWrite?>(new Write(store, chunkDocumentId));
        }

        public Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
            ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReindexOutcome>>([]);

        private sealed class Write(RangeStore store, string chunkDocumentId) : IReindexWrite
        {
            public IReadOnlyList<EmbeddedChunk> DocumentChunks => [StoredChunk(2, chunkDocumentId)];

            public Task WriteAsync(CancellationToken cancellationToken = default)
            {
                store.Operations.Add("write");
                return Task.CompletedTask;
            }
        }
    }

    private static EmbeddedChunk StoredChunk(int index, string documentId) => new()
    {
        Chunk = new TextChunk { Text = $"text {index}", DocumentId = new DocumentId(documentId), ChunkIndex = index },
        Embedding = new float[3],
    };

    [Fact]
    public async Task ReindexStale_OnAStoreThatCanDeleteARange_WritesInPlace_WithAParticipantsDocumentChunks()
    {
        using var store = new RangeStore();
        await store.Inner.StoreAsync([.. Enumerable.Range(0, 5).Select(i => StoredChunk(i, "doc-1"))], TestContext.Current.CancellationToken);
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("old/model", 3);

        var result = await Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), store, null, [new DocumentStoreParticipant(store)],
            MakeDataManager(("doc-1", ["a", "b"])), null, null, null, null, CancellationToken.None);

        Assert.Equal(["doc-1"], result.Reindexed);
        Assert.Equal(["store:3", "trim", "trim", "write"], store.Operations);
        Assert.Equal([0, 1, 2], await store.IndicesAsync());
    }

    [Fact]
    public async Task ReindexStale_OnAStoreThatCanDeleteARange_KeepsEveryChunkWhenTheWriteFails()
    {
        using var store = new RangeStore();
        await store.Inner.StoreAsync([.. Enumerable.Range(0, 5).Select(i => StoredChunk(i, "doc-1"))], TestContext.Current.CancellationToken);
        store.FailWrites = true;
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("old/model", 3);

        var result = await Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), store, null, [],
            MakeDataManager(("doc-1", ["a", "b"])), null, null, null, null, CancellationToken.None);

        Assert.Equal("doc-1", Assert.Single(result.Failed).DocumentId);
        Assert.Equal([0, 1, 2, 3, 4], await store.IndicesAsync());
        Assert.Equal((CurrentModel, 0), versionStore.Rows["doc-1"]);
    }

    [Fact]
    public async Task ReindexStale_WhenAParticipantReturnsAnotherDocumentsChunk_FailsBeforeWriting()
    {
        using var store = new RangeStore();
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("old/model", 3);

        var result = await Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), store, null, [new DocumentStoreParticipant(store, "doc-2")],
            MakeDataManager(("doc-1", ["a", "b"])), null, null, null, null, CancellationToken.None);

        var (documentId, error) = Assert.Single(result.Failed);
        Assert.Equal("doc-1", documentId);
        Assert.Contains("doc-2", error, StringComparison.Ordinal);
        Assert.Contains(nameof(DocumentStoreParticipant), error, StringComparison.Ordinal);
        Assert.Empty(store.Operations);
        Assert.Equal("old/model", versionStore.Rows["doc-1"].ModelId);
    }

    [Fact]
    public async Task ReindexStale_WhenAParticipantKeepsChunksInAnotherStore_FailsBeforeAskingIt()
    {
        using var store = new RangeStore();
        using var other = new RangeStore();
        var participant = new DocumentStoreParticipant(other);
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("old/model", 3);

        var result = await Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), store, null, [participant],
            MakeDataManager(("doc-1", ["a", "b"])), null, null, null, null, CancellationToken.None);

        var (documentId, error) = Assert.Single(result.Failed);
        Assert.Equal("doc-1", documentId);
        Assert.Contains(nameof(DocumentStoreParticipant), error, StringComparison.Ordinal);
        Assert.Equal(0, participant.Prepared);
        Assert.Empty(store.Operations);
        Assert.Empty(other.Operations);
    }

    [Fact]
    public async Task ReindexStale_AfterAWriteThatStoredOnlySomeChunks_FinishesOnTheNextRun()
    {
        using var store = new RangeStore();
        await store.Inner.StoreAsync([.. Enumerable.Range(0, 5).Select(i => StoredChunk(i, "doc-1"))], TestContext.Current.CancellationToken);
        store.FailWrites = true;
        store.StoredBeforeFailure = 1;
        var versionStore = new FakeVersionStore();
        versionStore.Rows["doc-1"] = ("old/model", 3);
        Task<ReindexResult> RunAsync() => Pipeline().ReindexStaleAsync(
            versionStore, CurrentEmbedder(), store, null, [new DocumentStoreParticipant(store)],
            MakeDataManager(("doc-1", ["a", "b"])), null, null, null, null, CancellationToken.None);

        var failed = await RunAsync();

        Assert.Equal("doc-1", Assert.Single(failed.Failed).DocumentId);
        Assert.Equal([0, 1, 2, 3, 4], await store.IndicesAsync());
        Assert.Equal((CurrentModel, 0), versionStore.Rows["doc-1"]);

        store.FailWrites = false;
        var retried = await RunAsync();

        Assert.Equal(["doc-1"], retried.Reindexed);
        Assert.Equal([0, 1, 2], await store.IndicesAsync());
        var stored = await store.Inner.GetChunksAsync(
            [new ChunkKey("doc-1", 0), new ChunkKey("doc-1", 1)], TestContext.Current.CancellationToken);
        Assert.Equal(["a", "b"], stored.OrderBy(c => c.ChunkIndex).Select(c => c.Text), StringComparer.Ordinal);
        Assert.Equal((CurrentModel, 3), versionStore.Rows["doc-1"]);
    }
}
