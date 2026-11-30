using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Xunit;

namespace Rag.NET.Tests.Ingestion;

public class PipelineIngestorTests
{
    private static PipelineIngestor CreateSut(
        IVectorStore? vectorStore = null,
        IBm25Index? bm25 = null,
        IParentChunkStore? parentStore = null,
        IRagDataManager? dataManager = null,
        IEmbeddingVersionStore? versionStore = null,
        IEnumerable<IDocumentScopedStore>? documentScopedStores = null,
        Pipeline<IngestionContext, IngestionResult>? pipeline = null,
        IEnumerable<IDocumentDeletionHook>? deletionHooks = null) =>
        new()
        {
            Pipeline = pipeline ?? new Pipeline<IngestionContext, IngestionResult>(
                (ctx, _) => ValueTask.FromResult(
                    new IngestionResult { DocumentId = ctx.Metadata.DocumentId, ChunksStored = 0 })),
            VectorStore = vectorStore ?? Substitute.For<IVectorStore>(),
            Bm25Index = bm25 ?? Substitute.For<IBm25Index>(),
            ChunkingOptions = new ChunkingOptions(),
            ParentStore = parentStore,
            DataManager = dataManager,
            VersionStore = versionStore,
            DocumentScopedStores = documentScopedStores ?? [],
            DeletionHooks = deletionHooks ?? [],
        };

    [Fact]
    public async Task IngestAsync_CreatesContextAndExecutesPipeline()
    {
        IngestionContext? capturedCtx = null;
        var pipeline = new Pipeline<IngestionContext, IngestionResult>((ctx, _) =>
        {
            capturedCtx = ctx;
            return ValueTask.FromResult(new IngestionResult { DocumentId = ctx.Metadata.DocumentId, ChunksStored = 3 });
        });
        var sut = CreateSut(pipeline: pipeline);
        var metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt", ContentType = "text/plain" };
        using var stream = new MemoryStream("hello"u8.ToArray());
        var ct = TestContext.Current.CancellationToken;

        var result = await sut.IngestAsync(stream, metadata, cancellationToken: ct);

        Assert.NotNull(capturedCtx);
        Assert.Same(stream, capturedCtx!.Stream);
        Assert.Same(metadata, capturedCtx.Metadata);
        Assert.True(result.IsSuccess);
        Assert.Equal(new DocumentId("doc-1"), result.Value.DocumentId);
        Assert.Equal(3, result.Value.ChunksStored);
    }

    [Fact]
    public async Task DeleteAsync_RemovesFromAllRegisteredStores()
    {
        var vectorStore = Substitute.For<IVectorStore>();
        var bm25 = Substitute.For<IBm25Index>();
        var parentStore = Substitute.For<IParentChunkStore>();
        var dataManager = Substitute.For<IRagDataManager>();
        var sut = CreateSut(vectorStore: vectorStore, bm25: bm25, parentStore: parentStore, dataManager: dataManager);
        var ct = TestContext.Current.CancellationToken;

        await sut.DeleteAsync("doc-1", ct);

        await vectorStore.Received(1).DeleteByDocumentIdAsync("doc-1", ct);
        bm25.Received(1).Remove("doc-1");
        parentStore.Received(1).Remove("doc-1");
        dataManager.Received(1).Remove("doc-1");
    }

    /// <summary>
    /// Deleting a document tells every registered document-scoped store to forget it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The gap this closes is #338, and it was silent by construction.</b>
    /// <c>IRaptorLeafStore</c> lives in a package core cannot reference, so deletion never reached
    /// it: the leaves survived, the next corpus build read their text back, and the summary landed
    /// under <c>raptor://corpus-tree</c> carrying no document id — unattributable, unremovable and
    /// searchable. <c>RemoveDocumentAsync</c> had existed since #331 with zero production callers.
    /// </para>
    /// <para>
    /// Two stores rather than one, because the collection is the point: the interface exists so
    /// packages core cannot name may register their own, and a loop that only ever ran once would
    /// not show that.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task DeleteAsync_TellsEveryDocumentScopedStoreToForgetTheDocument()
    {
        var first = Substitute.For<IDocumentScopedStore>();
        var second = Substitute.For<IDocumentScopedStore>();
        var sut = CreateSut(documentScopedStores: [first, second]);
        var ct = TestContext.Current.CancellationToken;

        await sut.DeleteAsync("doc-1", ct);

        await first.Received(1).RemoveDocumentAsync("doc-1", ct);
        await second.Received(1).RemoveDocumentAsync("doc-1", ct);
    }

    /// <remarks>
    /// A deletion hook hears about a delete and nothing else (#1112). GraphRAG uses it for data an
    /// ingest writes after StorageBehavior has purged the document-scoped stores, which a scoped
    /// store would have deleted again straight after it was written.
    /// </remarks>
    [Fact]
    public async Task DeleteAsync_CallsEveryDeletionHook()
    {
        var first = Substitute.For<IDocumentDeletionHook>();
        var second = Substitute.For<IDocumentDeletionHook>();
        var sut = CreateSut(deletionHooks: [first, second]);
        var ct = TestContext.Current.CancellationToken;

        await sut.DeleteAsync("doc-1", ct);

        await first.Received(1).OnDocumentDeletedAsync("doc-1", ct);
        await second.Received(1).OnDocumentDeletedAsync("doc-1", ct);
    }

    [Fact]
    public async Task IngestAsync_DoesNotCallDeletionHooks()
    {
        var hook = Substitute.For<IDocumentDeletionHook>();
        var sut = CreateSut(deletionHooks: [hook]);
        var metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt", ContentType = "text/plain" };
        using var stream = new MemoryStream("hello"u8.ToArray());

        _ = await sut.IngestAsync(
            stream, metadata, new IngestionOptions { Overwrite = true },
            cancellationToken: TestContext.Current.CancellationToken);

        await hook.DidNotReceiveWithAnyArgs().OnDocumentDeletedAsync(default!, TestContext.Current.CancellationToken);
    }

    /// <summary>None registered is the ordinary case, not a missing dependency.</summary>
    [Fact]
    public async Task DeleteAsync_WithNoDocumentScopedStores_DoesNotThrow()
    {
        var sut = CreateSut(documentScopedStores: []);
        await sut.DeleteAsync("doc-1", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DeleteAsync_RemovesEmbeddingVersionStamp()
    {
        var versionStore = Substitute.For<IEmbeddingVersionStore>();
        var sut = CreateSut(versionStore: versionStore);
        var ct = TestContext.Current.CancellationToken;

        await sut.DeleteAsync("doc-1", ct);

        await versionStore.Received(1).RemoveAsync("doc-1", ct);
    }

    [Fact]
    public async Task DeleteAsync_WhenOptionalStoresNull_DoesNotThrow()
    {
        var sut = CreateSut();
        await sut.DeleteAsync("doc-1", TestContext.Current.CancellationToken);
        // Should not throw
    }

    [Fact]
    public async Task IngestAsync_OpensDocumentIdScope_CoveringThePipelineExecution()
    {
        var logger = new FakeLogger<PipelineIngestor>();
        var pipeline = new Pipeline<IngestionContext, IngestionResult>((ctx, _) =>
        {
            // A behavior logging mid-pipeline should inherit the document_id scope
            // PipelineIngestor opened around Pipeline.ExecuteAsync.
            ScopeProbeLog.Emit(logger);
            return ValueTask.FromResult(new IngestionResult { DocumentId = ctx.Metadata.DocumentId, ChunksStored = 1 });
        });
        var sut = CreateSut(pipeline: pipeline);
        sut.Logger = logger;
        var metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-42"), FileName = "f.txt", ContentType = "text/plain" };

        _ = await sut.IngestAsync(new MemoryStream(), metadata, cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(logger.Collector.GetSnapshot());
        var scope = Assert.Single(record.Scopes);
        var state = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object>>>(scope);
        var pair = Assert.Single(state);
        Assert.Equal("document_id", pair.Key);
        Assert.Equal("doc-42", pair.Value);
    }

    private static DocumentMetadata Metadata(string id) =>
        new() { DocumentId = new DocumentId(id), FileName = "f.txt", ContentType = "text/plain" };

    /// <summary>A pipeline that holds each run open until the test releases it (#1129).</summary>
    private sealed class HeldPipeline
    {
        private readonly Lock _gate = new();
        private readonly List<(string Id, TaskCompletionSource Entered, TaskCompletionSource Release)> _runs = [];

        public int Running;
        public int MaxRunning;

        public Pipeline<IngestionContext, IngestionResult> Pipeline => new(async (ctx, _) =>
        {
            var run = (ctx.Metadata.DocumentId.Value, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (_gate)
            {
                _runs.Add(run);
                Running++;
                MaxRunning = Math.Max(MaxRunning, Running);
            }

            run.Item2.SetResult();
            await run.Item3.Task;
            lock (_gate)
            {
                Running--;
            }

            return new IngestionResult { DocumentId = ctx.Metadata.DocumentId, ChunksStored = 1 };
        });

        public async Task WaitForRunsAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (_gate)
                {
                    if (_runs.Count >= count)
                    {
                        return;
                    }
                }

                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            throw new TimeoutException($"Expected {count} pipeline runs.");
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _runs.Count;
                }
            }
        }

        public void Release(int index)
        {
            lock (_gate)
            {
                _runs[index].Release.SetResult();
            }
        }
    }

    [Fact]
    public async Task DeleteAsync_DuringTheDocumentsIngest_WaitsForItToFinish()
    {
        // #1129: a delete that completed while the document's ingest was still running left behind
        // whatever that ingest wrote afterwards, in every store.
        var held = new HeldPipeline();
        var vectorStore = Substitute.For<IVectorStore>();
        var hook = Substitute.For<IDocumentDeletionHook>();
        var sut = CreateSut(vectorStore: vectorStore, pipeline: held.Pipeline, deletionHooks: [hook]);
        var ct = TestContext.Current.CancellationToken;

        var ingest = sut.IngestAsync(new MemoryStream(), Metadata("doc-1"), cancellationToken: ct);
        await held.WaitForRunsAsync(1);
        var delete = sut.DeleteAsync("doc-1", ct);
        await Task.Delay(100, ct);

        Assert.False(delete.IsCompleted);
        await vectorStore.DidNotReceive().DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await hook.DidNotReceive().OnDocumentDeletedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        held.Release(0);
        Assert.True((await ingest).IsSuccess);
        await delete;

        await vectorStore.Received(1).DeleteByDocumentIdAsync("doc-1", ct);
        await hook.Received(1).OnDocumentDeletedAsync("doc-1", ct);
    }

    [Fact]
    public async Task IngestAsync_OfOneDocumentTwice_RunsOneAfterTheOther()
    {
        var held = new HeldPipeline();
        var sut = CreateSut(pipeline: held.Pipeline);
        var ct = TestContext.Current.CancellationToken;

        var first = sut.IngestAsync(new MemoryStream(), Metadata("doc-1"), cancellationToken: ct);
        await held.WaitForRunsAsync(1);
        var second = sut.IngestAsync(new MemoryStream(), Metadata("doc-1"), cancellationToken: ct);
        await Task.Delay(100, ct);

        Assert.Equal(1, held.Count);

        held.Release(0);
        await held.WaitForRunsAsync(2);
        held.Release(1);
        Assert.True((await first).IsSuccess);
        Assert.True((await second).IsSuccess);
        Assert.Equal(1, held.MaxRunning);
    }

    [Fact]
    public async Task IngestAsync_OfDifferentDocuments_RunsInParallel()
    {
        var held = new HeldPipeline();
        var sut = CreateSut(pipeline: held.Pipeline);
        var ct = TestContext.Current.CancellationToken;

        var first = sut.IngestAsync(new MemoryStream(), Metadata("doc-1"), cancellationToken: ct);
        var second = sut.IngestAsync(new MemoryStream(), Metadata("doc-2"), cancellationToken: ct);
        await held.WaitForRunsAsync(2);

        Assert.Equal(2, held.MaxRunning);
        held.Release(0);
        held.Release(1);
        Assert.True((await first).IsSuccess);
        Assert.True((await second).IsSuccess);
    }

    [Fact]
    public async Task DeleteAsync_WhileWaitingForTheIngest_CanBeCancelled()
    {
        var held = new HeldPipeline();
        var vectorStore = Substitute.For<IVectorStore>();
        var sut = CreateSut(vectorStore: vectorStore, pipeline: held.Pipeline);
        var ct = TestContext.Current.CancellationToken;

        var ingest = sut.IngestAsync(new MemoryStream(), Metadata("doc-1"), cancellationToken: ct);
        await held.WaitForRunsAsync(1);
        using var cts = new CancellationTokenSource();
        var delete = sut.DeleteAsync("doc-1", cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delete);
        await vectorStore.DidNotReceive().DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        held.Release(0);
        Assert.True((await ingest).IsSuccess);

        // The lock is free again once both have finished.
        await sut.DeleteAsync("doc-1", ct);
        await vectorStore.Received(1).DeleteByDocumentIdAsync("doc-1", ct);
    }

    [Fact]
    public async Task DeleteAsync_WhenAStoreThrows_ReleasesTheDocument()
    {
        var vectorStore = Substitute.For<IVectorStore>();
        vectorStore.DeleteByDocumentIdAsync("doc-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("store down")), Task.CompletedTask);
        var held = new HeldPipeline();
        var sut = CreateSut(vectorStore: vectorStore, pipeline: held.Pipeline);
        var ct = TestContext.Current.CancellationToken;

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.DeleteAsync("doc-1", ct));

        var ingest = sut.IngestAsync(new MemoryStream(), Metadata("doc-1"), cancellationToken: ct);
        await held.WaitForRunsAsync(1);
        held.Release(0);
        Assert.True((await ingest).IsSuccess);
    }
}
