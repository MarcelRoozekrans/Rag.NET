using Microsoft.Extensions.AI;
using NSubstitute;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Search;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// Pins how often <see cref="CommunityDetectionBehavior"/> recomputes the whole graph, and that the
/// on-demand rebuild ignores the threshold.
/// </summary>
/// <remarks>
/// <para>
/// <b>#300.</b> Detection is a whole-graph operation — load the graph, run Leiden and PageRank over
/// it, write every score back — on a per-document ingestion behaviour. It therefore ran once per
/// ingested document against a graph growing throughout: on a 17,648-document corpus, 17,648
/// whole-graph recomputes.
/// </para>
/// <para>
/// <b>Nothing was gained by the repetition</b>, and <see cref="FiveRunsLeaveTheSameCommunitiesAsOne"/>
/// is what establishes that: detection is a pure function of the graph and each run overwrites the
/// last, so five runs leave exactly what one leaves. That test is the justification for debouncing
/// rather than a description of it — without it, skipping detections would be trading correctness
/// for speed instead of dropping work that was already being thrown away.
/// </para>
/// <para>
/// Counting tests rather than timing ones: the count is deterministic and the cost is not.
/// </para>
/// </remarks>
public sealed class CommunityDetectionCostTests : IAsyncDisposable
{
    private readonly IChatClient _chatClient = Substitute.For<IChatClient>();
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder =
        Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
    private readonly SqliteGraphStore _inner = new(":memory:");

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    /// <summary>
    /// Makes the substitutes answer, so detection reaches report generation instead of throwing.
    /// </summary>
    /// <remarks>
    /// Without this the substitute <c>IChatClient</c> returns null and <c>GenerateCommunityReports</c>
    /// throws a <see cref="NullReferenceException"/> — which would fail these tests for a reason that
    /// has nothing to do with how often detection runs.
    /// </remarks>
    private void SetupModels()
    {
        _ = _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse([new ChatMessage(ChatRole.Assistant, "A summary of the community.")]));

        _ = _embedder.GenerateAsync(
                Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var texts = callInfo.Arg<IEnumerable<string>>()!.ToList();
                return Task.FromResult<GeneratedEmbeddings<Embedding<float>>>(
                    new(texts.Select(_ => new Embedding<float>(new float[] { 0.1f, 0.2f, 0.3f })).ToList()));
            });
    }

    /// <remarks>
    /// The default threshold is a 10% growth in entity count. These five documents add no entities
    /// after the seed, so exactly one detection should happen — the first.
    /// </remarks>
    [Fact]
    public async Task TheGrowthThresholdStopsEveryDocumentRecomputing()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var counting = new CountingGraphStore(_inner);
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting, new GraphRagOptions { Enabled = true });

        for (var i = 0; i < 5; i++)
        {
            await RunOnceAsync(sut, $"doc-{i}");
        }

        // One detection, not five. The expensive half — Leiden, PageRank, the score write-back and
        // report generation — runs once.
        Assert.Equal(1, counting.PageRankWriteBacks);

        // The graph is still LOADED every document, and that is deliberate rather than an oversight:
        // the entity count is the growth signal and IGraphStore offers no cheaper count. Pinned so
        // the remaining cost is visible instead of being mistaken for zero.
        Assert.Equal(5, counting.FullGraphLoads);
    }

    /// <remarks>
    /// The escape hatch, checked in the direction that matters. A threshold of zero must restore the
    /// pre-#300 behaviour exactly, or the option is documentation rather than a setting.
    /// </remarks>
    [Fact]
    public async Task AThresholdOfZeroRestoresDetectionOnEveryDocument()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var counting = new CountingGraphStore(_inner);
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting,
            new GraphRagOptions { Enabled = true, CommunityDetectionGrowthThreshold = 0 });

        for (var i = 0; i < 5; i++)
        {
            await RunOnceAsync(sut, $"doc-{i}");
        }

        Assert.Equal(5, counting.PageRankWriteBacks);
    }

    /// <remarks>
    /// <para>
    /// The other half of the trade. Debouncing is only safe because there is a way to say "make the
    /// projections current now", so the rebuild must run even when the threshold would have skipped.
    /// </para>
    /// <para>
    /// Sequenced deliberately: ingest first so the threshold is primed and would refuse, then
    /// rebuild. A rebuild tested on a fresh instance would pass without exercising the bypass at all.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task RebuildRunsEvenWhenTheThresholdWouldSkip()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var counting = new CountingGraphStore(_inner);
        var behaviour = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting, new GraphRagOptions { Enabled = true });

        await RunOnceAsync(behaviour, "doc-0");   // primes the threshold
        await RunOnceAsync(behaviour, "doc-1");   // skipped
        Assert.Equal(1, counting.PageRankWriteBacks);

        using var vectorStore = new InMemoryVectorStore();
        using var chunkStore = new InMemoryVectorStore();
        var sut = new GraphProjectionRebuilder(
            behaviour, new GraphChunkStore(chunkStore), vectorStore, new InMemoryBm25Index());

        var communities = await sut.RebuildAsync(TestContext.Current.CancellationToken);

        Assert.True(communities > 0, "The rebuild detected no communities over a seeded graph.");
        Assert.Equal(2, counting.PageRankWriteBacks);
    }

    /// <remarks>
    /// Without a graph version the report set has one shared id, and <see cref="GraphChunkReembedder"/>
    /// re-embeds it under that id's document lock. A publication takes the same lock, so a re-embed
    /// read before it cannot store the old set back over the new one (#1189).
    /// </remarks>
    [Fact]
    public async Task AnUnversionedRebuildPublishesUnderTheSharedReportSetsLock()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        await SeedTwoCliquesAsync();
        var behaviour = new CommunityDetectionBehavior(
            _chatClient, _embedder, new CountingGraphStore(_inner), new GraphRagOptions { Enabled = true });
        using var vectorStore = new InMemoryVectorStore();
        using var chunkStore = new InMemoryVectorStore();
        var sut = new GraphProjectionRebuilder(
            behaviour, new GraphChunkStore(chunkStore), vectorStore, new InMemoryBm25Index());

        // The reports are embedded just before they are published, so once the embedder is called
        // the rebuild is past the model calls; only the lock can hold it from here.
        var embedded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _embedder.When(e => e.GenerateAsync(
                Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>()))
            .Do(_ => embedded.TrySetResult());

        Task<int> rebuild;
        using (await DocumentLocks.Shared.AcquireAsync(GraphProjectionRebuilder.ReportDocumentId, ct))
        {
            rebuild = sut.RebuildAsync(ct);
            await embedded.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await Task.Delay(100, ct);
            Assert.False(rebuild.IsCompleted);
            Assert.Empty(await chunkStore.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 100 }, ct));
        }

        Assert.True(await rebuild > 0);
        Assert.NotEmpty(await chunkStore.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 100 }, ct));
    }

    /// <remarks>
    /// Reports are addressable: they go under a synthetic document id rather than whichever article
    /// happened to trigger detection, so deleting that id removes exactly the reports. They go to
    /// <see cref="GraphChunkStore"/>, where global search reads them; the rebuilder wrote them to
    /// the document store until #1112.
    /// </remarks>
    [Fact]
    public async Task RebuildStoresReportsInTheGraphChunkStoreUnderTheSyntheticDocumentId()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var behaviour = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true });

        using var vectorStore = new InMemoryVectorStore();
        using var chunkStore = new InMemoryVectorStore();
        var sut = new GraphProjectionRebuilder(
            behaviour, new GraphChunkStore(chunkStore), vectorStore, new InMemoryBm25Index());

        _ = await sut.RebuildAsync(TestContext.Current.CancellationToken);

        var stored = await chunkStore.SearchAsync(
            new float[] { 0.1f, 0.2f, 0.3f },
            new SearchOptions { TopK = 100 },
            TestContext.Current.CancellationToken);
        var inDocumentStore = await vectorStore.SearchAsync(
            new float[] { 0.1f, 0.2f, 0.3f },
            new SearchOptions { TopK = 100 },
            TestContext.Current.CancellationToken);

        Assert.Empty(inDocumentStore);
        Assert.NotEmpty(stored);
        var generation = (await _inner.GetReportPublicationAsync(TestContext.Current.CancellationToken))!.Generation;
        Assert.All(stored, r => Assert.Equal(
            $"{GraphProjectionRebuilder.ReportDocumentId}/{generation}", r.Chunk.DocumentId.Value));
        Assert.All(stored, r => Assert.Equal(
            "community_report", r.Chunk.Metadata["graph_type"].ToString()));
    }

    /// <remarks>
    /// The claim that only the last run matters, made checkable. Five runs and one run leave the
    /// same communities behind, so four fifths of the work here changed nothing observable.
    /// </remarks>
    [Fact]
    public async Task FiveRunsLeaveTheSameCommunitiesAsOne()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true });

        await RunOnceAsync(sut, "doc-0");
        var afterOne = await SnapshotCommunitiesAsync();

        for (var i = 1; i < 5; i++)
        {
            await RunOnceAsync(sut, $"doc-{i}");
        }

        Assert.Equal(afterOne, await SnapshotCommunitiesAsync(), StringComparer.Ordinal);
    }

    /// <remarks>
    /// Removing a document drops the reports of the communities it touched (#1112). The next
    /// ingest must write them again even when the growth threshold would skip detection, or global
    /// search would go without those reports until the graph grew by another 10%.
    /// </remarks>
    [Fact]
    public async Task AMissingReportMakesDetectionDueBelowTheThreshold()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        await SeedTwoCliquesAsync();
        var counting = new CountingGraphStore(_inner);
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting, new GraphRagOptions { Enabled = true });

        await RunOnceAsync(sut, "doc-0");
        await RunOnceAsync(sut, "doc-1");
        Assert.Equal(1, counting.PageRankWriteBacks);

        var communities = (await _inner.GetFullGraphAsync(ct)).Communities;
        await _inner.SetCommunitiesAsync(
            [communities[0] with { ReportSummary = null }, .. communities.Skip(1)], ct);

        await RunOnceAsync(sut, "doc-2");

        Assert.Equal(2, counting.PageRankWriteBacks);
        var restored = (await _inner.GetFullGraphAsync(ct)).Communities;
        Assert.NotEmpty(restored);
        Assert.All(restored, c => Assert.NotNull(c.ReportSummary));
    }

    /// <remarks>
    /// Two ingests can load the same snapshot with a report missing. Only one may run detection:
    /// the other would repeat Leiden, PageRank and every report call for the same graph.
    /// </remarks>
    [Fact]
    public async Task AMissingReportStartsOneDetectionWhileAnotherRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTwoCliquesAsync();
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true });
        SetupModels();
        await RunOnceAsync(sut, "doc-0");
        var communities = (await _inner.GetFullGraphAsync(ct)).Communities;
        await _inner.SetCommunitiesAsync([communities[0] with { ReportSummary = null }, .. communities.Skip(1)], ct);

        var gate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _chatClient.ClearReceivedCalls();
        _ = _chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => gate.Task);

        var first = RunOnceAsync(sut, "doc-1");
        var second = RunOnceAsync(sut, "doc-2");
        gate.SetResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "A summary of the community.")]));
        await Task.WhenAll(first, second);

        var reportCalls = _chatClient.ReceivedCalls().Count(c => string.Equals(
            c.GetMethodInfo().Name, nameof(IChatClient.GetResponseAsync), StringComparison.Ordinal));
        Assert.Equal((await _inner.GetFullGraphAsync(ct)).Communities.Count, reportCalls);
    }

    /// <remarks>
    /// One set under one id, with one index per report, so the router can replace the set and no
    /// two reports share a key. They went under the document that triggered detection before.
    /// </remarks>
    [Fact]
    public async Task ReportChunksGoUnderTheirGenerationsReportIdWithDistinctIndices()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true });
        var ctx = CreateContext("doc-0");

        _ = await sut.HandleAsync(
            ctx,
            TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(
                new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        var reports = ctx.EmbeddedChunks.ConvertAll(c => c.Chunk);
        Assert.NotEmpty(reports);
        var generation = (await _inner.GetReportPublicationAsync(TestContext.Current.CancellationToken))!.Generation;
        Assert.All(reports, r => Assert.Equal(
            $"{GraphProjectionRebuilder.ReportDocumentId}/{generation}", r.DocumentId.Value));
        Assert.Equal(reports.Count, reports.Select(r => r.ChunkIndex).Distinct().Count());
    }

    /// <remarks>
    /// Rebuilds before #1112 wrote reports to the document store. A rebuild clears those, and
    /// replaces the set in the chunk store, so neither store keeps a report the graph no longer has.
    /// </remarks>
    [Fact]
    public async Task RebuildClearsLegacyReportsAndReplacesTheCurrentSet()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        await SeedTwoCliquesAsync();
        var behaviour = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true });
        using var vectorStore = new InMemoryVectorStore();
        using var chunkStore = new InMemoryVectorStore();
        var stale = new EmbeddedChunk
        {
            Chunk = new TextChunk
            {
                Text = "stale report",
                DocumentId = new DocumentId(GraphProjectionRebuilder.ReportDocumentId),
                ChunkIndex = -99,
                Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["graph_type"] = "community_report" },
            },
            Embedding = new float[] { 0.1f, 0.2f, 0.3f },
        };
        await vectorStore.StoreAsync([stale], ct);
        await chunkStore.StoreAsync([stale], ct);

        var rebuilder = new GraphProjectionRebuilder(
            behaviour, new GraphChunkStore(chunkStore), vectorStore, new InMemoryBm25Index());
        _ = await rebuilder.RebuildAsync(ct);

        var all = new SearchOptions { TopK = 100 };
        Assert.Empty(await vectorStore.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, all, ct));
        var reports = await chunkStore.SearchAsync(new float[] { 0.1f, 0.2f, 0.3f }, all, ct);
        Assert.NotEmpty(reports);
        Assert.DoesNotContain(reports, r => string.Equals(r.Chunk.Text, "stale report", StringComparison.Ordinal));
    }

    /// <summary>Each community's id and report, in id order, for comparing two states.</summary>
    private static List<string> Describe(IReadOnlyList<Community> communities) =>
        [.. communities.OrderBy(c => c.Id).Select(c => $"{c.Id}:{c.ReportSummary}")];

    private static ChatResponse Reply(string text) => new([new ChatMessage(ChatRole.Assistant, text)]);

    private static IChatClient GatedChat(TaskCompletionSource<ChatResponse> gate)
    {
        var chat = Substitute.For<IChatClient>();
        _ = chat.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => gate.Task);
        return chat;
    }

    private async Task<List<string>> PublishedReportsAsync(InMemoryVectorStore store) =>
        [.. (await store.SearchAsync(
                new float[] { 0.1f, 0.2f, 0.3f }, new SearchOptions { TopK = 100 }, TestContext.Current.CancellationToken))
            .Select(r => r.Chunk.Text)];

    /// <remarks>
    /// A run writes its reports from a snapshot, for minutes. A document removed meanwhile must
    /// not have its text committed and published afterwards (#1112): the run is discarded, and the
    /// next ingest writes the reports again.
    /// </remarks>
    [Fact]
    public async Task ARemovalDuringDetectionDiscardsTheRunsReports()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        await SeedTwoCliquesAsync();
        await _inner.AddEntitiesAsync(
            [new GraphEntity("A1", "Org", "secret text") { SourceDocumentId = "doc-secret", SourceChunkIds = ["doc-secret_0"] }], ct);
        using var chunkStore = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(chunkStore);
        var gate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = gate.Task;
        var chat = Substitute.For<IChatClient>();
        _ = chat.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => answer);
        var sut = new CommunityDetectionBehavior(
            chat, _embedder, _inner, new GraphRagOptions { Enabled = true }, [], chunks);

        var run = sut.DetectNowAsync(CreateContext("doc-0"), chunks, ct);
        await new GraphDocumentDeletionHook(_inner, chunks).OnDocumentDeletedAsync("doc-secret", ct);
        gate.SetResult(Reply("STALE report quoting secret text"));

        Assert.Equal(0, await run);
        Assert.Empty(await PublishedReportsAsync(chunkStore));
        Assert.DoesNotContain(
            (await _inner.GetFullGraphAsync(ct)).Communities,
            c => c.ReportSummary?.Contains("STALE", StringComparison.Ordinal) == true);

        // The same behaviour, through an ordinary ingest at an unchanged entity count: only the
        // discarded run's due publication makes it detect.
        answer = Task.FromResult(Reply("fresh report"));
        await RunOnceAsync(sut, "doc-1");
        var published = await PublishedReportsAsync(chunkStore);
        Assert.NotEmpty(published);
        Assert.All(published, text => Assert.Equal("fresh report", text));
    }

    /// <remarks>
    /// Two runs can overlap, an ingest and a rebuild for one. On a store that keeps no graph
    /// version, the one that started first and finishes last must not replace the newer run's
    /// report set with its own. The decorator hides the SQLite store's version; a store with one
    /// orders runs by the snapshot they read instead (#1129).
    /// </remarks>
    [Fact]
    public async Task AnOlderRunFinishingLastDoesNotReplaceANewerReportSet()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        await SeedTwoCliquesAsync();
        using var chunkStore = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(chunkStore);
        var unversioned = new CountingGraphStore(_inner);
        var olderGate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerGate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = new CommunityDetectionBehavior(
            GatedChat(olderGate), _embedder, unversioned, new GraphRagOptions { Enabled = true }, [], chunks);
        var newer = new CommunityDetectionBehavior(
            GatedChat(newerGate), _embedder, unversioned, new GraphRagOptions { Enabled = true }, [], chunks);

        var olderRun = older.DetectNowAsync(CreateContext("doc-0"), chunks, ct);
        var newerRun = newer.DetectNowAsync(CreateContext("doc-1"), chunks, ct);
        newerGate.SetResult(Reply("newer report"));
        Assert.True(await newerRun > 0);
        var newerCommunities = Describe((await _inner.GetFullGraphAsync(ct)).Communities);
        Assert.NotEmpty(newerCommunities);
        olderGate.SetResult(Reply("older report"));

        Assert.Equal(0, await olderRun);
        var published = await PublishedReportsAsync(chunkStore);
        Assert.NotEmpty(published);
        Assert.All(published, text => Assert.Equal("newer report", text));
        Assert.Equal(newerCommunities, Describe((await _inner.GetFullGraphAsync(ct)).Communities));
    }

    /// <remarks>
    /// The old set is deleted before the new one is stored. If storing fails, the graph holds
    /// reports global search cannot find, so the next ingest must detect and publish again even
    /// though the graph has not grown.
    /// </remarks>
    [Fact]
    public async Task AFailedPublishMakesDetectionDueOnTheNextIngest()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var counting = new CountingGraphStore(_inner);
        using var inner = new InMemoryVectorStore();
        var failing = new FailOnceVectorStore(inner);
        var sut = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting, new GraphRagOptions { Enabled = true }, [], new GraphChunkStore(failing));

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnceAsync(sut, "doc-0"));
        await RunOnceAsync(sut, "doc-1");

        Assert.Equal(2, counting.PageRankWriteBacks);
        Assert.NotEmpty(await PublishedReportsAsync(inner));
    }

    /// <remarks>
    /// A publish that failed after deleting the old set leaves the graph with reports global search
    /// cannot find. The retry it makes due can fail too, here while embedding; the publication must
    /// still be due on the ingest after that, although the graph has not grown.
    /// </remarks>
    [Fact]
    public async Task APublicationStaysDueUntilARetrySucceeds()
    {
        SetupModels();
        await SeedTwoCliquesAsync();
        var counting = new CountingGraphStore(_inner);
        using var inner = new InMemoryVectorStore();
        var embeddings = 0;
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        _ = embedder.GenerateAsync(
                Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (++embeddings == 2)
                {
                    throw new InvalidOperationException("embedding failed");
                }

                var texts = callInfo.Arg<IEnumerable<string>>()!.ToList();
                return Task.FromResult<GeneratedEmbeddings<Embedding<float>>>(
                    new(texts.Select(_ => new Embedding<float>(new float[] { 0.1f, 0.2f, 0.3f })).ToList()));
            });
        var sut = new CommunityDetectionBehavior(
            _chatClient, embedder, counting, new GraphRagOptions { Enabled = true }, [],
            new GraphChunkStore(new FailOnceVectorStore(inner)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnceAsync(sut, "doc-0"));
        await Assert.ThrowsAsync<ModelCallException>(() => RunOnceAsync(sut, "doc-1"));
        await RunOnceAsync(sut, "doc-2");
        await RunOnceAsync(sut, "doc-3");

        Assert.Equal(3, counting.PageRankWriteBacks);
        Assert.NotEmpty(await PublishedReportsAsync(inner));
    }

    /// <remarks>
    /// A rebuild that read an empty graph clears the report set. Its ticket does not order its
    /// read: a run with an older ticket can read the graph after ingestion filled it and publish
    /// first. The rebuild must then leave that set alone.
    /// </remarks>
    [Fact]
    public async Task ARebuildThatReadAnEmptyGraphKeepsASetPublishedSince()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        var olderRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emptyRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counting = new CountingGraphStore(_inner)
        {
            BeforeLoad = load => load == 1 ? olderRead.Task : Task.CompletedTask,
            AfterLoad = load => load == 2 ? emptyRead.Task : Task.CompletedTask,
        };
        using var chunkStore = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(chunkStore);
        var older = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting, new GraphRagOptions { Enabled = true }, [], chunks);
        var rebuild = new CommunityDetectionBehavior(
            _chatClient, _embedder, counting, new GraphRagOptions { Enabled = true }, [], chunks);

        var olderRun = older.DetectNowAsync(CreateContext("doc-0"), chunks, ct);
        var emptyRun = rebuild.DetectNowAsync(CreateContext("doc-1"), chunks, ct);
        await SeedTwoCliquesAsync();
        olderRead.SetResult();
        Assert.True(await olderRun > 0);
        emptyRead.SetResult();

        Assert.Equal(0, await emptyRun);
        Assert.NotEmpty(await PublishedReportsAsync(chunkStore));
    }

    /// <remarks>
    /// The report prompt names each member's type. A write that changes a member's type keeps its
    /// description prefix, so the snapshot check has to compare the type as well.
    /// </remarks>
    [Fact]
    public async Task ATypeChangedSinceTheSnapshotMakesItStale()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTwoCliquesAsync();
        var snapshot = await _inner.GetFullGraphAsync(ct);
        await _inner.AddEntitiesAsync([new GraphEntity("A1", "Person", "Company A1") { SourceDocumentId = "doc-x" }], ct);
        var now = Assert.Single(await _inner.GetEntitiesAsync(["A1"], ct));
        Assert.Equal("Person", now.Type);
        Assert.StartsWith("Company A1", now.Description, StringComparison.Ordinal);

        Assert.False(await GraphSnapshotCheck.IsCurrentAsync(
            _inner, snapshot, [new Community(0, 0, ["A1", "A2"], null)], ct));
    }

    /// <remarks>
    /// A re-ingest can replace a description with a longer one that merely starts with it. That is
    /// not an addition: an addition appends a whole entry after the store's newline separator.
    /// </remarks>
    [Fact]
    public async Task ADescriptionReplacedByALongerOneMakesTheSnapshotStale()
    {
        var ct = TestContext.Current.CancellationToken;
        await _inner.AddEntitiesAsync([new GraphEntity("Acme", "Org", "Acme has 1 employee") { SourceDocumentId = "doc-a" }], ct);
        var snapshot = await _inner.GetFullGraphAsync(ct);
        IReadOnlyList<Community> members = [new Community(0, 0, ["Acme"], null)];

        await _inner.AddEntitiesAsync([new GraphEntity("Acme", "Org", "Acme opened an office") { SourceDocumentId = "doc-b" }], ct);
        Assert.True(await GraphSnapshotCheck.IsCurrentAsync(_inner, snapshot, members, ct));

        _ = await _inner.RemoveDocumentAsync("doc-b", ct);
        _ = await _inner.RemoveDocumentAsync("doc-a", ct);
        await _inner.AddEntitiesAsync(
            [new GraphEntity("Acme", "Org", "Acme has 1 employee-owned subsidiary") { SourceDocumentId = "doc-a" }], ct);

        Assert.False(await GraphSnapshotCheck.IsCurrentAsync(_inner, snapshot, members, ct));
    }

    /// <remarks>
    /// The legacy cleanup deletes reports from the document store. When that is also the chunk
    /// store, it must leave the live set to the gated replacement, so a rebuild that fails while
    /// embedding keeps the reports global search has.
    /// </remarks>
    [Fact]
    public async Task ARebuildThatFailsKeepsTheReportsOfAChunkStoreSharedWithTheDocumentStore()
    {
        var ct = TestContext.Current.CancellationToken;
        SetupModels();
        await SeedTwoCliquesAsync();
        using var shared = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(shared);
        var first = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true }, [], chunks);
        Assert.True(await first.DetectNowAsync(CreateContext("doc-0"), chunks, ct) > 0);
        Assert.NotEmpty(await PublishedReportsAsync(shared));

        var failing = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        _ = failing.GenerateAsync(
                Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<GeneratedEmbeddings<Embedding<float>>>>(_ => throw new InvalidOperationException("embedding failed"));
        var behaviour = new CommunityDetectionBehavior(
            _chatClient, failing, _inner, new GraphRagOptions { Enabled = true }, [], chunks);
        using var bm25 = new InMemoryBm25Index();
        var rebuilder = new GraphProjectionRebuilder(behaviour, chunks, shared, bm25);

        _ = await Assert.ThrowsAsync<ModelCallException>(() => rebuilder.RebuildAsync(ct));

        Assert.NotEmpty(await PublishedReportsAsync(shared));
    }

    /// <summary>A vector store whose first store fails.</summary>
    private sealed class FailOnceVectorStore(InMemoryVectorStore inner) : Rag.NET.Abstractions.IVectorStore
    {
        private bool _failed;

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                throw new InvalidOperationException("store failed");
            }

            return inner.StoreAsync(chunks, cancellationToken);
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);
    }

    private async Task RunOnceAsync(CommunityDetectionBehavior sut, string documentId) =>
        await sut.HandleAsync(
            CreateContext(documentId),
            TestContext.Current.CancellationToken,
            (c, ct) => ValueTask.FromResult(
                new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

    /// <summary>Community membership as a comparable, order-independent shape.</summary>
    private async Task<List<string>> SnapshotCommunitiesAsync()
    {
        var graph = await _inner.GetFullGraphAsync(TestContext.Current.CancellationToken);
        var members = new List<string>();
        foreach (var entity in graph.Entities)
        {
            var communities = await _inner.GetCommunitiesForEntityAsync(
                entity.Name, TestContext.Current.CancellationToken);
            foreach (var community in communities)
            {
                members.Add($"{entity.Name}->{community.Id}@{community.Level}");
            }
        }

        members.Sort(StringComparer.Ordinal);
        return members;
    }

    private async Task SeedTwoCliquesAsync()
    {
        await _inner.AddEntitiesAsync([
            new GraphEntity("A1", "Org", "Company A1"), new GraphEntity("A2", "Org", "Company A2"),
            new GraphEntity("A3", "Org", "Company A3"), new GraphEntity("A4", "Org", "Company A4"),
            new GraphEntity("B1", "Org", "Company B1"), new GraphEntity("B2", "Org", "Company B2"),
            new GraphEntity("B3", "Org", "Company B3"), new GraphEntity("B4", "Org", "Company B4"),
        ]);

        // A pairwise clique needs the indices.
        var relationships = new List<GraphRelationship>();
        string[] groupA = ["A1", "A2", "A3", "A4"];
        string[] groupB = ["B1", "B2", "B3", "B4"];
        for (var i = 0; i < 4; i++)
        {
            for (var j = i + 1; j < 4; j++)
            {
                relationships.Add(new GraphRelationship(groupA[i], groupA[j], "works with"));
                relationships.Add(new GraphRelationship(groupB[i], groupB[j], "works with"));
            }
        }

        await _inner.AddRelationshipsAsync(relationships);
    }

    private static IngestionContext CreateContext(string documentId) => new()
    {
        Stream = Stream.Null,
        Metadata = new DocumentMetadata { DocumentId = new DocumentId(documentId), FileName = "test.txt" },
    };

    /// <summary>Delegates to a real store and counts the two whole-graph operations.</summary>
    /// <remarks>
    /// A decorator over the real <see cref="SqliteGraphStore"/> rather than a substitute, so Leiden
    /// and PageRank run against a real graph and the counts describe real work rather than a
    /// scripted one.
    /// </remarks>
    private sealed class CountingGraphStore(IGraphStore inner) : IGraphStore
    {
        public int FullGraphLoads { get; private set; }

        public int PageRankWriteBacks { get; private set; }

        /// <summary>Awaited before a load reads the store, given the load's number from 1.</summary>
        public Func<int, Task>? BeforeLoad { get; init; }

        /// <summary>Awaited after a load has read the store, before it returns.</summary>
        public Func<int, Task>? AfterLoad { get; init; }

        public async Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default)
        {
            var load = ++FullGraphLoads;
            if (BeforeLoad is not null)
            {
                await BeforeLoad(load).ConfigureAwait(false);
            }

            var snapshot = await inner.GetFullGraphAsync(ct).ConfigureAwait(false);
            if (AfterLoad is not null)
            {
                await AfterLoad(load).ConfigureAwait(false);
            }

            return snapshot;
        }

        public Task SetPageRankScoresAsync(IReadOnlyDictionary<string, double> scores, CancellationToken ct = default)
        {
            PageRankWriteBacks++;
            return inner.SetPageRankScoresAsync(scores, ct);
        }

        public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default) =>
            inner.AddEntitiesAsync(entities, ct);

        public Task AddRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default) =>
            inner.AddRelationshipsAsync(relationships, ct);

        public Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(string entityName, int depth, CancellationToken ct = default) =>
            inner.GetNeighborsAsync(entityName, depth, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(string entityName, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(entityName, ct);

        public Task SetCommunitiesAsync(IReadOnlyList<Community> communities, CancellationToken ct = default) =>
            inner.SetCommunitiesAsync(communities, ct);

        public Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(string entityName, CancellationToken ct = default) =>
            inner.GetCommunitiesForEntityAsync(entityName, ct);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default) =>
            inner.DeleteByDocumentIdAsync(documentId, ct);

        // Forwarded like a real store answers them, so the snapshot check before a commit (#1112)
        // does not fall back to the interface default's whole-graph read and inflate the count.
        public Task<IReadOnlyList<GraphEntity>> GetEntitiesAsync(
            IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetEntitiesAsync(names, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
            IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(names, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// A projection rebuild removes the report postings earlier rebuilds left in the BM25 index.
    /// </summary>
    /// <remarks>
    /// #487 made the rebuilder replace the reports' BM25 postings alongside their vectors in the
    /// document stores. Since #1112 reports live in <see cref="GraphChunkStore"/> only, where
    /// global search reads them, so the postings an earlier rebuild wrote are stale and must go.
    /// </remarks>
    [Fact]
    public async Task RebuildAsync_RemovesReportPostingsEarlierRebuildsLeftInBm25()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bm25 = new InMemoryBm25Index();

        bm25.Add(new TextChunk
        {
            Text = "stale report quokka",
            DocumentId = new DocumentId(GraphProjectionRebuilder.ReportDocumentId),
            ChunkIndex = 0,
        });
        Assert.Single(bm25.Search("quokka", topK: 10));

        SetupModels();
        await SeedTwoCliquesAsync();
        var behaviour = new CommunityDetectionBehavior(
            _chatClient, _embedder, _inner, new GraphRagOptions { Enabled = true });

        using var vectorStore = new InMemoryVectorStore();
        using var chunkStore = new InMemoryVectorStore();
        var rebuilder = new GraphProjectionRebuilder(behaviour, new GraphChunkStore(chunkStore), vectorStore, bm25);

        var communities = await rebuilder.RebuildAsync(ct);
        Assert.True(communities > 0, "the fixture must produce at least one community for this to mean anything");

        Assert.Empty(bm25.Search("quokka", topK: 10));
    }
}
