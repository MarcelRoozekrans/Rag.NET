using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Rag.NET.Raptor.Store;
using NSubstitute;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// <see cref="RaptorTreeRebuilder"/> is the on-demand counterpart to the corpus-scope ingest-time
/// growth threshold (Task 4): the way to say "make the tree current now" — after a bulk load,
/// before measuring, or on a schedule.
/// </summary>
public class RaptorTreeRebuilderTests
{
    private readonly RaptorTestContext _helpers = new();

    /// <summary>
    /// Holds the next summary call, after its build has taken its stamp and read the leaves, so a
    /// test can run another build to completion meanwhile.
    /// </summary>
    /// <returns>Completes when the call is held, and the release that lets it answer.</returns>
    private (Task Reached, TaskCompletionSource Release) HoldNextSummary()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;
        _helpers.ChatClient
            .GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    reached.SetResult();
                    await release.Task;
                }

                return new ChatResponse([new ChatMessage(ChatRole.Assistant, "a summary")]);
            });
        return (reached.Task, release);
    }

    /// <remarks>
    /// The assertion that matters: on a store that cannot delete from a chunk index, the delete
    /// must precede the store, because a rebuild producing fewer summaries than last time would
    /// otherwise leave the surplus behind as orphans that retrieval could still return.
    /// </remarks>
    [Fact]
    public async Task Rebuild_DeletesThePreviousTreeBeforeStoringTheNewOne()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);

        var vectorStore = Substitute.For<IVectorStore>();
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        await leafStore.InitializeAsync(TestContext.Current.CancellationToken);
        await leafStore.AddLeavesAsync(TwentyLeaves(), TestContext.Current.CancellationToken);

        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus };
        var behavior = new RaptorIngestionBehavior(_helpers.ChatClient, _helpers.Embedder, options, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index());

        var count = await rebuilder.RebuildAsync(TestContext.Current.CancellationToken);

        Assert.True(count > 0);
        Received.InOrder(() =>
        {
            _ = vectorStore.DeleteByDocumentIdAsync(RaptorCorpusDocumentId.Value, Arg.Any<CancellationToken>());
            _ = vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>());
        });
    }

    /// <remarks>
    /// A store that can delete from a chunk index gets the new tree first and the surplus trimmed
    /// after, from the new summary count: the standing tree is never absent from search (#1211).
    /// </remarks>
    [Fact]
    public async Task Rebuild_WritesTheNewTreeFirst_ThenTrimsTheSurplus_WhenTheStoreCan()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);

        var vectorStore = Substitute.For<IVectorStore>();
        vectorStore.SupportsDeleteFromChunkIndex.Returns(true);
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        await leafStore.InitializeAsync(TestContext.Current.CancellationToken);
        await leafStore.AddLeavesAsync(TwentyLeaves(), TestContext.Current.CancellationToken);

        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus };
        var behavior = new RaptorIngestionBehavior(_helpers.ChatClient, _helpers.Embedder, options, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index());

        var count = await rebuilder.RebuildAsync(TestContext.Current.CancellationToken);

        Assert.True(count > 0);
        Received.InOrder(() =>
        {
            _ = vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>());
            _ = vectorStore.DeleteByDocumentIdAsync(RaptorCorpusDocumentId.Value, count, Arg.Any<CancellationToken>());
        });
        await vectorStore.DidNotReceive().DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// When the write of the rebuilt tree fails, the standing tree stays in the store, and the
    /// BM25 postings are left as they were rather than replaced by a tree that was never stored.
    /// </remarks>
    [Fact]
    public async Task Rebuild_LeavesTheStandingTree_WhenTheWriteFails()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);

        var vectorStore = Substitute.For<IVectorStore>();
        vectorStore.SupportsDeleteFromChunkIndex.Returns(true);
        vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("write failed")));
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        await leafStore.InitializeAsync(TestContext.Current.CancellationToken);
        await leafStore.AddLeavesAsync(TwentyLeaves(), TestContext.Current.CancellationToken);

        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus };
        var behavior = new RaptorIngestionBehavior(_helpers.ChatClient, _helpers.Embedder, options, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index());

        await Assert.ThrowsAsync<IOException>(() => rebuilder.RebuildAsync(TestContext.Current.CancellationToken));

        await vectorStore.DidNotReceive().DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await vectorStore.DidNotReceive().DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// Without the baseline reset in <c>RaptorIngestionBehavior.CommitCorpusTreeBuild</c>, which the rebuilder calls,
    /// <c>_leavesAtLastBuild</c> would still be -1 after the rebuild, the sentinel would report
    /// "build now" for the very next ingest, and this test fails — which is the whole reason the
    /// rebuilder resets it once the tree is stored.
    /// </remarks>
    [Fact]
    public async Task Rebuild_ResetsTheGrowthBaseline_SoLaterIngestsDebounceFromTheRebuiltState()
    {
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);

        var vectorStore = Substitute.For<IVectorStore>();
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        await leafStore.InitializeAsync(TestContext.Current.CancellationToken);
        await leafStore.AddLeavesAsync(TwentyLeaves(), TestContext.Current.CancellationToken);

        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 };
        var behavior = new RaptorIngestionBehavior(_helpers.ChatClient, _helpers.Embedder, options, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index());

        await rebuilder.RebuildAsync(TestContext.Current.CancellationToken);
        var callsAfterRebuild = _helpers.ChatClient.ReceivedCalls().Count();

        // The rebuild set the baseline to 20. Two more leaves is 22, under the 30 the
        // 50% threshold requires, so ingesting them must not trigger another build.
        var next = _helpers.CreateContext(chunkCount: 2, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.Equal(callsAfterRebuild, _helpers.ChatClient.ReceivedCalls().Count());
    }

    // Four tight, well-separated blobs rather than twenty uniform random vectors. Uniform noise
    // has no cluster structure, so once SelectK stopped isolating every point into its own
    // component (#333) BIC read all twenty as a single Gaussian and the rebuild produced no
    // summaries at all — the count > 0 precondition below then failed before the ordering
    // assertion it exists to protect could ever run.
    private static IReadOnlyList<RaptorLeaf> TwentyLeaves()
    {
        var rng = new Random(Seed: 42);
        var leaves = new List<RaptorLeaf>(20);
        for (var i = 0; i < 20; i++)
        {
            var vector = new float[8];
            for (var d = 0; d < vector.Length; d++)
                vector[d] = (i / 5) + (float)(rng.NextDouble() * 0.1);

            leaves.Add(new RaptorLeaf($"doc-{i / 4}", i % 4, $"leaf text {i}", vector));
        }

        return leaves;
    }

    /// <summary>
    /// A rebuild replaces the tree's BM25 postings as well as its vectors.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is #487.</b> <c>RebuildAsync</c> wrote through <c>IVectorStore</c> and never touched
    /// <c>IBm25Index</c>, so after a rebuild the two stores disagreed: the vector store held the
    /// new tree while BM25 held whatever the ingest path last wrote. The rebuilt summaries were
    /// invisible to keyword and hybrid search and the stale ones were still being returned — and
    /// the guide offers <c>RebuildAsync</c> as the way to force a tree current.
    /// </para>
    /// <para>
    /// <b>It could not be fixed without #490 first.</b> Writing BM25 needs doc ids, and the only
    /// allocator was a counter private to <c>PipelineIngestor</c>; both rebuilders stubbed it as
    /// <c>() =&gt; 0</c>, which would have indexed the first summary and silently dropped every
    /// other one. The index allocates now, so a caller with no ingest in flight can write to it.
    /// </para>
    /// <para>
    /// Remove-then-add, for the reason the vector store is deleted first: clustering is not stable
    /// across runs, so a shorter tree must not leave the previous run's surplus behind.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task RebuildAsync_ReplacesTheTreesBm25Postings()
    {
        var ct = TestContext.Current.CancellationToken;
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);

        var vectorStore = Substitute.For<IVectorStore>();
        using var bm25 = new InMemoryBm25Index();

        // A previous tree's postings, which the rebuild must replace rather than accumulate.
        bm25.Add(new TextChunk
        {
            Text = "stale summary quokka",
            DocumentId = new DocumentId(RaptorCorpusDocumentId.Value),
            ChunkIndex = 0,
        });
        Assert.Single(bm25.Search("quokka", topK: 10));

        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);

        var options = new RaptorOptions { TreeScope = RaptorTreeScope.Corpus };
        var behavior = new RaptorIngestionBehavior(_helpers.ChatClient, _helpers.Embedder, options, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, bm25);

        var count = await rebuilder.RebuildAsync(ct);
        Assert.True(count > 0);

        // The stale posting is gone...
        Assert.Empty(bm25.Search("quokka", topK: 10));

        // ...and the rebuilt tree is lexically searchable, which it never was before.
        Assert.NotEmpty(bm25.Search("summary", topK: 10));
    }
    /// <summary>A sparse vector holding one term, which every summary of the rebuilt tree gets.</summary>
    private static readonly SparseVector SummaryTerm = new() { Indices = new[] { 7 }, Values = new[] { 1f } };

    /// <summary>A generator that returns <see cref="SummaryTerm"/> for every text.</summary>
    private static FakeSparseGenerator SummaryTermGenerator() => new(_ => SummaryTerm);

    /// <summary>A sparse generator that answers with <paramref name="generate"/> and counts its calls.</summary>
    private sealed class FakeSparseGenerator(Func<string, SparseVector> generate) : ISparseEmbeddingGenerator
    {
        public int Calls { get; private set; }

        public ValueTask<SparseVector> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(generate(text));
        }
    }

    private async Task<RaptorIngestionBehavior> CorpusBehaviorAsync(SqliteRaptorLeafStore leafStore, CancellationToken ct)
    {
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        return new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder, new RaptorOptions { TreeScope = RaptorTreeScope.Corpus }, leafStore);
    }

    /// <remarks>
    /// <b>This is #1229.</b> The rebuild wrote dense vectors and BM25 postings but no sparse vectors,
    /// and since #1215 it clears the previous tree's, so a rebuilt tree had no sparse presence at
    /// all: sparse and hybrid search never found its summaries, while the ingest path's tree, which
    /// passes <c>SparseEmbeddingBehavior</c>, was found.
    /// </remarks>
    [Fact]
    public async Task Rebuild_WritesTheRebuiltTreesSparseVectors_WhenGivenASparseGenerator()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        using var vectorStore = new InMemoryVectorStore();
        var rebuilder = new RaptorTreeRebuilder(
            behavior, vectorStore, new InMemoryBm25Index(), SummaryTermGenerator(), logger: null);

        var count = await rebuilder.RebuildAsync(ct);

        Assert.True(count > 0);
        var hits = await vectorStore.SearchSparseAsync(SummaryTerm, new SearchOptions { TopK = 100 }, ct);
        Assert.Equal(count, hits.Count);
        Assert.All(hits, hit => Assert.Equal(RaptorCorpusDocumentId.Value, hit.Chunk.DocumentId.Value));
    }

    /// <remarks>
    /// Degraded, not broken, as on the ingest path: the dense tree is already written when the
    /// sparse write fails, so the rebuild stands and BM25 is still refreshed.
    /// </remarks>
    [Fact]
    public async Task Rebuild_KeepsTheDenseTree_WhenTheSparseWriteFails()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        ((ISparseSearchable)vectorStore)
            .StoreSparseAsync(Arg.Any<IReadOnlyList<(EmbeddedChunk, SparseVector)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("sparse write failed")));
        using var bm25 = new InMemoryBm25Index();
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, bm25, SummaryTermGenerator(), logger: null);

        var count = await rebuilder.RebuildAsync(ct);

        Assert.True(count > 0);
        await vectorStore.Received().StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>());
        Assert.NotEmpty(bm25.Search("summary", topK: 10));
    }

    /// <remarks>
    /// Cancellation still propagates from the sparse write, but the dense tree is in the store by
    /// then, so BM25 must already hold it: the two would otherwise disagree until the next build.
    /// </remarks>
    [Fact]
    public async Task Rebuild_RefreshesBm25BeforeTheSparseWrite_SoACancelledSparseWriteLeavesThemAgreeing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        ((ISparseSearchable)vectorStore)
            .StoreSparseAsync(Arg.Any<IReadOnlyList<(EmbeddedChunk, SparseVector)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new OperationCanceledException()));
        using var bm25 = new InMemoryBm25Index();
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, bm25, SummaryTermGenerator(), logger: null);

        await Assert.ThrowsAsync<OperationCanceledException>(() => rebuilder.RebuildAsync(ct));

        Assert.NotEmpty(bm25.Search("summary", topK: 10));
    }

    /// <remarks>
    /// A failed sparse model call is a degraded rebuild too: the dense tree is written and no
    /// sparse vectors are, rather than the rebuild failing.
    /// </remarks>
    [Fact]
    public async Task Rebuild_KeepsTheDenseTree_WhenSparseGenerationFails()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        var generator = new FakeSparseGenerator(_ => throw new IOException("model down"));
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index(), generator, logger: null);

        var count = await rebuilder.RebuildAsync(ct);

        Assert.True(count > 0);
        await vectorStore.Received().StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>());
        await ((ISparseSearchable)vectorStore).DidNotReceive()
            .StoreSparseAsync(Arg.Any<IReadOnlyList<(EmbeddedChunk, SparseVector)>>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// A deliberate refusal is not a model failure (#938). The sparse vectors are generated before
    /// anything is written, so a refused rebuild leaves the standing tree untouched.
    /// </remarks>
    [Fact]
    public async Task Rebuild_FailsBeforeWriting_WhenTheSparseCallIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        var generator = new FakeSparseGenerator(_ => throw new CallRefusedException("over budget"));
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index(), generator, logger: null);

        await Assert.ThrowsAsync<CallRefusedException>(() => rebuilder.RebuildAsync(ct));

        await vectorStore.DidNotReceive().StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>());
        await vectorStore.DidNotReceive().DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// A rebuild that wrote nothing leaves the growth baseline where it was, so the next ingest
    /// still builds the tree the rebuild did not store. Here no tree was ever built, so that ingest
    /// builds at once; a baseline moved to the rebuild's 20 leaves would debounce it at 22.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rebuild_KeepsTheGrowthBaseline_WhenNothingWasWritten(bool refuseSparse)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);
        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        if (!refuseSparse)
        {
            vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new IOException("write failed")));
        }

        var generator = new FakeSparseGenerator(_ => refuseSparse ? throw new CallRefusedException("over budget") : SummaryTerm);
        var rebuilder = new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index(), generator, logger: null);

        await Assert.ThrowsAnyAsync<Exception>(() => rebuilder.RebuildAsync(ct));
        var callsAfterRebuild = _helpers.ChatClient.ReceivedCalls().Count();

        var next = _helpers.CreateContext(chunkCount: 2, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.True(_helpers.ChatClient.ReceivedCalls().Count() > callsAfterRebuild);
    }

    /// <remarks>
    /// An ingest claims a build at 30 leaves while a rebuild over the same 30 leaves is storing its
    /// tree. The rebuild then commits its baseline, and the ingest's storage fails. Handing the
    /// ingest's claim back must not undo the rebuild's commit: with the baseline back at 20, the
    /// next ingest at 32 leaves would build again instead of waiting for 45.
    /// </remarks>
    [Fact]
    public async Task Rebuild_KeepsItsBaseline_WhenAnIngestClaimedDuringItsWriteFails()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sqlite = new SqliteRaptorLeafStore(":memory:");
        var leafStore = new GatedLeafStore(sqlite);
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);

        // The baseline is 20 after a first rebuild; ten more leaves arrive outside ingestion.
        await new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index()).RebuildAsync(ct);
        await leafStore.AddLeavesAsync(
            [.. TwentyLeaves().Take(10).Select((l, i) => l with { DocumentId = "doc-extra", ChunkIndex = i })], ct);

        // The ingest claims while the rebuild writes, then waits for the corpus lock the rebuild holds.
        Task? ingest = null;
        var vectorStore = Substitute.For<IVectorStore>();
        vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var (claimed, release) = leafStore.HoldNextRead();
                ingest = behavior.HandleAsync(
                    _helpers.CreateContext(chunkCount: 0, documentId: "doc-mid"),
                    CancellationToken.None,
                    static (_, _) => throw new IOException("ingest storage failed")).AsTask();
                await claimed;
                release.SetResult();
            });

        await new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index()).RebuildAsync(ct);
        await Assert.ThrowsAsync<IOException>(() => ingest!);
        var callsBefore = _helpers.ChatClient.ReceivedCalls().Count();

        var next = _helpers.CreateContext(chunkCount: 2, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.Equal(callsBefore, _helpers.ChatClient.ReceivedCalls().Count());
    }

    /// <remarks>
    /// Two ingests claim builds, A at 30 leaves and then B at 45, and both fail, B first. Neither
    /// stored a tree, so the baseline goes back to the 20 of the last stored tree: once B's leaves
    /// are removed, an ingest at 31 leaves builds. A baseline left at A's 30 would wait for 45.
    /// </remarks>
    [Fact]
    public async Task Ingest_RestoresTheStoredBaseline_WhenNestedClaimsFailInReverseOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sqlite = new SqliteRaptorLeafStore(":memory:");
        var leafStore = new GatedLeafStore(sqlite);
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);
        await new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index()).RebuildAsync(ct);

        // A claims and holds while it summarises, so B claims, builds and fails to store first.
        var (aRead, releaseA) = HoldNextSummary();
        var a = behavior.HandleAsync(
            _helpers.CreateContext(chunkCount: 10, documentId: "doc-a"),
            CancellationToken.None,
            static (_, _) => throw new IOException("A's storage failed")).AsTask();
        await aRead;

        await Assert.ThrowsAsync<IOException>(async () => await behavior.HandleAsync(
            _helpers.CreateContext(chunkCount: 15, documentId: "doc-b"),
            CancellationToken.None,
            static (_, _) => throw new IOException("B's storage failed")));
        releaseA.SetResult();
        await Assert.ThrowsAsync<IOException>(() => a);

        await leafStore.RemoveDocumentAsync("doc-b", ct);
        var callsBefore = _helpers.ChatClient.ReceivedCalls().Count();
        var next = _helpers.CreateContext(chunkCount: 1, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.True(_helpers.ChatClient.ReceivedCalls().Count() > callsBefore);
    }

    /// <remarks>
    /// <b>This is #1243.</b> Ingest A claims a build at 30 leaves and, while it summarises, a rebuild
    /// stores a tree over 45. A's tree is the older one, so A must drop it instead of storing it over
    /// the rebuild's, while its own document's chunks are still stored. Nor may A's completion lower
    /// the baseline to 30: the next ingest at 46 leaves would build again instead of waiting for 68.
    /// </remarks>
    [Fact]
    public async Task Ingest_DropsItsOlderTree_WhenARebuildStoredANewerOneWhileItBuilt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sqlite = new SqliteRaptorLeafStore(":memory:");
        var leafStore = new GatedLeafStore(sqlite);
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index());
        await rebuilder.RebuildAsync(ct);

        var (aRead, releaseA) = HoldNextSummary();
        IngestionContext? stored = null;
        var a = behavior.HandleAsync(
            _helpers.CreateContext(chunkCount: 10, documentId: "doc-a"),
            CancellationToken.None,
            (c, _) =>
            {
                stored = c;
                return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });
            }).AsTask();
        await aRead;

        await leafStore.AddLeavesAsync(
            [.. TwentyLeaves().Take(15).Select((l, i) => l with { DocumentId = "doc-extra", ChunkIndex = i })], ct);
        Assert.True(await rebuilder.RebuildAsync(ct) > 0);
        releaseA.SetResult();
        await a;

        Assert.NotNull(stored);
        Assert.DoesNotContain(stored.EmbeddedChunks, c => string.Equals(c.Chunk.DocumentId.Value, RaptorCorpusDocumentId.Value, StringComparison.Ordinal));
        Assert.DoesNotContain(RaptorCorpusDocumentId.Value, stored.AdditionalAppendOnlyPurgeIds);
        Assert.Equal(10, stored.EmbeddedChunks.Count(c => string.Equals(c.Chunk.DocumentId.Value, "doc-a", StringComparison.Ordinal)));

        var callsBefore = _helpers.ChatClient.ReceivedCalls().Count();
        var next = _helpers.CreateContext(chunkCount: 1, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.Equal(callsBefore, _helpers.ChatClient.ReceivedCalls().Count());
    }

    /// <remarks>
    /// <b>This is #1243.</b> A rebuild reads 20 leaves and, while it summarises, an ingest stores a
    /// tree over 30. The rebuild's tree is the older one, so it writes nothing, dense, BM25 or
    /// sparse, and returns zero: it stored no summaries.
    /// </remarks>
    [Fact]
    public async Task Rebuild_WritesNothing_WhenAnIngestStoredANewerTreeWhileItBuilt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sqlite = new SqliteRaptorLeafStore(":memory:");
        var leafStore = new GatedLeafStore(sqlite);
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);
        await new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index()).RebuildAsync(ct);

        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        using var bm25 = new InMemoryBm25Index();
        var generator = SummaryTermGenerator();
        var (rebuildRead, releaseRebuild) = HoldNextSummary();
        var rebuild = new RaptorTreeRebuilder(behavior, vectorStore, bm25, generator, logger: null).RebuildAsync(ct);
        await rebuildRead;

        await behavior.HandleAsync(
            _helpers.CreateContext(chunkCount: 10, documentId: "doc-a"),
            CancellationToken.None,
            static (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));
        releaseRebuild.SetResult();

        Assert.Equal(0, await rebuild);
        Assert.Empty(vectorStore.ReceivedCalls());
        Assert.Empty(bm25.Search("summary", topK: 10));
    }

    /// <remarks>
    /// <b>This is #1243.</b> On Pinecone a sparse upsert replaces whole records, so a rebuild's sparse
    /// write that lands after an ingest stored a newer tree puts the older summaries back. The
    /// ingest that claims while the rebuild writes must wait for the rebuild's last write before it
    /// stores its own tree.
    /// </remarks>
    [Fact]
    public async Task Ingest_StoresItsTreeOnlyAfterTheRebuildsSparseWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);

        var ingestStoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storingDuringSparseWrite = true;
        Task? ingest = null;
        var vectorStore = Substitute.For<IVectorStore, ISparseSearchable>();
        ((ISparseSearchable)vectorStore)
            .StoreSparseAsync(Arg.Any<IReadOnlyList<(EmbeddedChunk, SparseVector)>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                ingest = behavior.HandleAsync(
                    _helpers.CreateContext(chunkCount: 10, documentId: "doc-a"),
                    CancellationToken.None,
                    (c, _) =>
                    {
                        ingestStoring.SetResult();
                        return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });
                    }).AsTask();

                // Long enough for the ingest to build in memory and reach its store if nothing holds it.
                var first = await Task.WhenAny(ingestStoring.Task, Task.Delay(TimeSpan.FromSeconds(2), ct));
                storingDuringSparseWrite = first == ingestStoring.Task;
            });

        await new RaptorTreeRebuilder(behavior, vectorStore, new InMemoryBm25Index(), SummaryTermGenerator(), logger: null)
            .RebuildAsync(ct);
        await ingest!;

        Assert.False(storingDuringSparseWrite);
        Assert.True(ingestStoring.Task.IsCompleted);
    }

    /// <remarks>
    /// Ingests A and B claim builds at 30 and 45 leaves. Whichever stores first, the baseline ends at
    /// B's 45, the newer clustering, so an ingest at 46 leaves waits for 68. When B stores first, A
    /// drops its older tree (#1243).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ingest_KeepsTheNewestStoredBaseline_WhicheverIngestStoresFirst(bool olderFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sqlite = new SqliteRaptorLeafStore(":memory:");
        var leafStore = new GatedLeafStore(sqlite);
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);
        await new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index()).RebuildAsync(ct);

        Task Ingest(int chunks, string documentId, TaskCompletionSource? storing = null, Task? storeAfter = null) =>
            behavior.HandleAsync(
                _helpers.CreateContext(chunkCount: chunks, documentId: documentId),
                CancellationToken.None,
                async (c, _) =>
                {
                    storing?.SetResult();
                    if (storeAfter is not null)
                        await storeAfter;
                    return new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 };
                }).AsTask();

        if (olderFirst)
        {
            // A sits in its store, holding the corpus lock, until B has claimed.
            var aStoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = Ingest(10, "doc-a", aStoring, bClaimed.Task);
            await aStoring.Task;
            var (bRead, releaseB) = leafStore.HoldNextRead();
            var b = Ingest(15, "doc-b");
            await bRead;
            releaseB.SetResult();
            bClaimed.SetResult();
            await a;
            await b;
        }
        else
        {
            // A claims and holds while it summarises; B claims, builds and stores first.
            var (aRead, releaseA) = HoldNextSummary();
            var a = Ingest(10, "doc-a");
            await aRead;
            await Ingest(15, "doc-b");
            releaseA.SetResult();
            await a;
        }

        var callsBefore = _helpers.ChatClient.ReceivedCalls().Count();
        var next = _helpers.CreateContext(chunkCount: 1, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.Equal(callsBefore, _helpers.ChatClient.ReceivedCalls().Count());
    }

    /// <remarks>
    /// Rebuild A takes its stamp first but reads the leaves after the corpus grew to 30; rebuild B
    /// starts later. Stamps follow the leaf reads, so B reads after A, never the 20 leaves under a
    /// newer stamp that would make A drop the fresher tree (#1243). Either may store last, so the
    /// check is on the stored tree: built over 30 leaves, an ingest at 31 does not build. Over 20,
    /// it would.
    /// </remarks>
    [Fact]
    public async Task Rebuild_StoresTheFreshestTree_WhenAnotherRebuildStartedLaterButCouldReadOlderLeaves()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sqlite = new SqliteRaptorLeafStore(":memory:");
        var leafStore = new GatedLeafStore(sqlite);
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0.50 }, leafStore);

        var (aReading, releaseA) = leafStore.HoldNextRead(beforeRead: true);
        var a = new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index()).RebuildAsync(ct);
        await aReading;
        var b = new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index()).RebuildAsync(ct);

        // Long enough for B to read the 20 leaves and store if nothing orders it after A's read.
        _ = await Task.WhenAny(b, Task.Delay(TimeSpan.FromSeconds(1), ct));
        await leafStore.AddLeavesAsync(
            [.. TwentyLeaves().Take(10).Select((l, i) => l with { DocumentId = "doc-extra", ChunkIndex = i })], ct);
        releaseA.SetResult();
        await a;
        await b;

        var callsBefore = _helpers.ChatClient.ReceivedCalls().Count();
        var next = _helpers.CreateContext(chunkCount: 1, documentId: "doc-late");
        await behavior.HandleAsync(next, CancellationToken.None, static (_, _) => ValueTask.FromResult(new IngestionResult { DocumentId = new DocumentId("doc-late"), ChunksStored = 0 }));

        Assert.Equal(callsBefore, _helpers.ChatClient.ReceivedCalls().Count());
    }

    /// <remarks>
    /// A rebuild over fewer than two leaves stores no tree but moves the baseline. That commit is
    /// not a newer tree, so an ingest that built one before it still stores its tree (#1243).
    /// </remarks>
    [Fact]
    public async Task Ingest_StoresItsTree_WhenALaterRebuildStoredNone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);
        var behavior = new RaptorIngestionBehavior(
            _helpers.ChatClient, _helpers.Embedder,
            new RaptorOptions { TreeScope = RaptorTreeScope.Corpus, CorpusGrowthThreshold = 0 }, leafStore);
        var rebuilder = new RaptorTreeRebuilder(behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index());
        await rebuilder.RebuildAsync(ct);

        var (aSummarising, releaseA) = HoldNextSummary();
        IngestionContext? stored = null;
        var a = behavior.HandleAsync(
            _helpers.CreateContext(chunkCount: 1, documentId: "doc-a"),
            CancellationToken.None,
            (c, _) =>
            {
                stored = c;
                return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });
            }).AsTask();
        await aSummarising;

        foreach (var documentId in TwentyLeaves().Select(l => l.DocumentId).Distinct(StringComparer.Ordinal))
            await leafStore.RemoveDocumentAsync(documentId, ct);
        Assert.Equal(0, await rebuilder.RebuildAsync(ct));
        releaseA.SetResult();
        await a;

        Assert.NotNull(stored);
        Assert.Contains(stored.EmbeddedChunks, c => string.Equals(c.Chunk.DocumentId.Value, RaptorCorpusDocumentId.Value, StringComparison.Ordinal));
    }

    /// <remarks>
    /// The corpus tree's id is reserved under corpus scope. The pipeline holds a document's lock for
    /// its ingest, so an ingest under this id would wait forever for the corpus tree's lock, which
    /// is the same lock; it fails at once instead.
    /// </remarks>
    [Fact]
    public async Task Ingest_RefusesTheCorpusTreesId_UnderCorpusScope()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        var called = false;

        await Assert.ThrowsAsync<ArgumentException>(async () => await behavior.HandleAsync(
            _helpers.CreateContext(chunkCount: 2, documentId: RaptorCorpusDocumentId.Value),
            ct,
            (c, _) =>
            {
                called = true;
                return ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });
            }));

        Assert.False(called);
        Assert.Equal(20, await leafStore.CountAsync(ct));
    }

    /// <remarks>
    /// The sparse generator is not called for a store that cannot hold sparse vectors, as
    /// <c>SparseEmbeddingBehavior</c> skips it there.
    /// </remarks>
    [Fact]
    public async Task Rebuild_DoesNotGenerateSparseVectors_ForADenseOnlyStore()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var leafStore = new SqliteRaptorLeafStore(":memory:");
        var behavior = await CorpusBehaviorAsync(leafStore, ct);
        var generator = SummaryTermGenerator();
        var rebuilder = new RaptorTreeRebuilder(
            behavior, Substitute.For<IVectorStore>(), new InMemoryBm25Index(), generator, logger: null);

        Assert.True(await rebuilder.RebuildAsync(ct) > 0);

        Assert.Equal(0, generator.Calls);
    }

    /// <remarks>
    /// <c>UseRaptor</c> hands the rebuilder the registered sparse generator, so the rebuilder a
    /// caller resolves writes sparse vectors without constructing it by hand.
    /// </remarks>
    [Fact]
    public async Task UseRaptor_GivesTheRebuilderTheRegisteredSparseGenerator()
    {
        var ct = TestContext.Current.CancellationToken;
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        var builder = ConfiguredRagBuilder.Create();
        using var vectorStore = new InMemoryVectorStore();
        builder.Services.AddSingleton(_helpers.ChatClient);
        builder.Services.AddSingleton(_helpers.Embedder);
        builder.Services.AddSingleton<IVectorStore>(vectorStore);
        builder.Services.AddSingleton<ISparseEmbeddingGenerator>(SummaryTermGenerator());
        builder.UseRaptor(o => o.TreeScope = RaptorTreeScope.Corpus, leafStorePath: ":memory:");
        await using var provider = builder.Services.BuildServiceProvider();
        var leafStore = provider.GetRequiredService<IRaptorLeafStore>();
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);

        var count = await provider.GetRequiredService<RaptorTreeRebuilder>().RebuildAsync(ct);

        Assert.True(count > 0);
        var hits = await vectorStore.SearchSparseAsync(SummaryTerm, new SearchOptions { TopK = 100 }, ct);
        Assert.Equal(count, hits.Count);
    }

    /// <remarks>
    /// The rebuilder writes to the vector store itself, so it stamps the tree itself (#1104). The
    /// keyword index keeps the summaries without the stamp, as at ingest.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UseRaptor_WithVersioning_TheRebuiltTreeCarriesTheModelInTheVectorStoreOnly(bool versioning)
    {
        var ct = TestContext.Current.CancellationToken;
        _helpers.SetupChatClient("a summary");
        _helpers.SetupEmbedder(dims: 8);
        var builder = ConfiguredRagBuilder.Create();
        using var vectorStore = new InMemoryVectorStore();
        using var bm25 = new InMemoryBm25Index();
        builder.Services.AddSingleton(_helpers.ChatClient);
        builder.Services.AddSingleton(_helpers.Embedder);
        builder.Services.AddSingleton<IVectorStore>(vectorStore);
        builder.Services.AddSingleton<IBm25Index>(bm25);
        builder.Services.AddSingleton<ISparseEmbeddingGenerator>(SummaryTermGenerator());
        if (versioning)
        {
            builder.Services.AddSingleton(Substitute.For<IEmbeddingVersionStore>());
            builder.Services.AddSingleton(new EmbeddingVersioningOptions { ModelId = "model-a" });
        }

        builder.UseRaptor(o => o.TreeScope = RaptorTreeScope.Corpus, leafStorePath: ":memory:");
        await using var provider = builder.Services.BuildServiceProvider();
        var leafStore = provider.GetRequiredService<IRaptorLeafStore>();
        await leafStore.InitializeAsync(ct);
        await leafStore.AddLeavesAsync(TwentyLeaves(), ct);

        var count = await provider.GetRequiredService<RaptorTreeRebuilder>().RebuildAsync(ct);

        Assert.True(count > 0);
        MetadataValue? expected = versioning ? (MetadataValue)"model-a" : (MetadataValue?)null;
        var stored = await vectorStore.GetChunksAsync(
            [.. Enumerable.Range(0, count).Select(i => new ChunkKey(RaptorCorpusDocumentId.Value, i))], ct);
        Assert.Equal(count, stored.Count);
        Assert.All(stored, c => Assert.Equal(expected, Stamp(c)));
        var sparse = await vectorStore.SearchSparseAsync(SummaryTerm, new SearchOptions { TopK = 100 }, ct);
        Assert.Equal(count, sparse.Count);
        Assert.All(sparse, h => Assert.Equal(expected, Stamp(h.Chunk)));
        var keyword = provider.GetRequiredService<IBm25Index>().Search("summary", topK: 100);
        Assert.NotEmpty(keyword);
        Assert.All(keyword, h => Assert.Null(Stamp(h.chunk)));
    }

    private static MetadataValue? Stamp(TextChunk chunk) =>
        chunk.Metadata.TryGetValue("embedding_model", out var value) ? value : (MetadataValue?)null;
}
