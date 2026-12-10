using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// #1129: detection runs, removals and report publications are ordered by the graph store's version
/// and generations, across store instances, and readers match a report chunk to its community only
/// within one generation.
/// </summary>
public sealed class GraphPublicationGenerationTests : IDisposable
{
    private static readonly float[] Vector = [0.1f, 0.2f, 0.3f];

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ragnet-generation-{Guid.NewGuid():N}.db");

    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder = FixedEmbedder();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    [Fact]
    public async Task AnOlderSnapshotIsRefusedThroughAnotherStoreInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var olderStore = new SqliteGraphStore(_file);
        await using var newerStore = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(olderStore);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var olderGate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = Behaviour(GatedChat(olderGate), olderStore, chunks);
        var newer = Behaviour(Answering("newer report"), newerStore, chunks);

        var olderRun = older.DetectNowAsync(Context("doc-0"), chunks, ct);
        await newerStore.AddEntitiesAsync([new GraphEntity("A5", "Org", "Company A5")], ct);
        Assert.True(await newer.DetectNowAsync(Context("doc-1"), chunks, ct) > 0);
        olderGate.SetResult(Reply("older report"));

        Assert.Equal(0, await olderRun);
        var published = await PublishedAsync(vectors);
        Assert.NotEmpty(published);
        Assert.All(published, r => Assert.Equal("newer report", r.Chunk.Text));
    }

    /// <remarks>
    /// Two runs read the same snapshot. Both are built from the same rows, so the one finishing
    /// last may replace the other's set, under its own generation: the communities and the stored
    /// chunks then both come from that run.
    /// </remarks>
    [Fact]
    public async Task ARunFromTheSameSnapshotFinishingLastReplacesTheSetUnderItsOwnGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var firstGate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Behaviour(GatedChat(firstGate), store, chunks);
        var second = Behaviour(Answering("second report"), store, chunks);

        var firstRun = first.DetectNowAsync(Context("doc-0"), chunks, ct);
        Assert.True(await second.DetectNowAsync(Context("doc-1"), chunks, ct) > 0);
        var secondGeneration = (await store.GetReportPublicationAsync(ct))!.Generation;
        firstGate.SetResult(Reply("first report"));
        Assert.True(await firstRun > 0);

        var state = (await store.GetReportPublicationAsync(ct))!;
        Assert.True(state.Generation > secondGeneration);
        var published = await PublishedAsync(vectors);
        Assert.NotEmpty(published);
        Assert.All(published, r => Assert.Equal("first report", r.Chunk.Text));
        Assert.All((await store.GetFullGraphAsync(ct)).Communities, c => Assert.Equal("first report", c.ReportSummary));
        Assert.Equal([state.Generation], state.Unretired);
    }

    [Fact]
    public async Task ARemovalThroughAnotherInstanceDuringDetectionDiscardsTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var detecting = new SqliteGraphStore(_file);
        await using var removing = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(detecting);
        await detecting.AddEntitiesAsync(
            [new GraphEntity("A1", "Org", "secret text") { SourceDocumentId = "doc-secret", SourceChunkIds = ["doc-secret_0"] }], ct);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var gate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = Behaviour(GatedChat(gate), detecting, chunks);

        var run = sut.DetectNowAsync(Context("doc-0"), chunks, ct);
        _ = await removing.RemoveDocumentAsync("doc-secret", ct);
        gate.SetResult(Reply("STALE report quoting secret text"));

        Assert.Equal(0, await run);
        Assert.Empty(await PublishedAsync(vectors));
        Assert.True((await detecting.GetReportPublicationAsync(ct))!.Due);
    }

    /// <remarks>
    /// The removal here clears no report, because no community has one yet, so only the retry mark
    /// the refused run left in the store makes the next ingest detect at an unchanged entity count.
    /// </remarks>
    [Fact]
    public async Task ARefusedRunLeavesDetectionDueInTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        await store.AddEntitiesAsync(
            [new GraphEntity("A1", "Org", "secret text") { SourceDocumentId = "doc-secret", SourceChunkIds = ["doc-secret_0"] }], ct);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var gate = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = gate.Task;
        var chat = Substitute.For<IChatClient>();
        _ = chat.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => answer);
        var sut = Behaviour(chat, store, chunks);

        var run = sut.DetectNowAsync(Context("doc-0"), chunks, ct);
        _ = await store.RemoveDocumentAsync("doc-secret", ct);
        gate.SetResult(Reply("stale"));
        Assert.Equal(0, await run);
        Assert.True((await store.GetReportPublicationAsync(ct))!.Due);

        answer = Task.FromResult(Reply("fresh report"));
        await sut.HandleAsync(Context("doc-1"), ct, Next);

        var published = await PublishedAsync(vectors);
        Assert.NotEmpty(published);
        Assert.All(published, r => Assert.Equal("fresh report", r.Chunk.Text));
        Assert.False((await store.GetReportPublicationAsync(ct))!.Due);
    }

    [Fact]
    public async Task ReportChunksGoUnderTheirGenerationsIdAndCarryIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);

        Assert.True(await Behaviour(Answering("report"), store, chunks).DetectNowAsync(Context("doc-0"), chunks, ct) > 0);

        var generation = (await store.GetReportPublicationAsync(ct))!.Generation;
        var published = await PublishedAsync(vectors);
        Assert.NotEmpty(published);
        Assert.All(published, r =>
        {
            Assert.Equal($"{GraphProjectionRebuilder.ReportDocumentId}/{generation}", r.Chunk.DocumentId.Value);
            Assert.Equal(generation.ToString(CultureInfo.InvariantCulture), r.Chunk.Metadata["community_generation"].ToString());
        });
        Assert.All((await store.GetFullGraphAsync(ct)).Communities, c => Assert.Equal(generation, c.Generation));
    }

    /// <remarks>
    /// Two publishers on separate store instances commit in one order and store their chunks in the
    /// other. The chunk store must end up holding only the newer generation, which the record names.
    /// </remarks>
    [Fact]
    public async Task PublicationsFinishingOutOfOrderLeaveOnlyTheNewerGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var firstStore = new SqliteGraphStore(_file);
        await using var secondStore = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(firstStore);
        using var vectors = new InMemoryVectorStore();
        var held = new HeldStoreVectorStore(vectors);
        var first = Behaviour(Answering("first report"), firstStore, new GraphChunkStore(held));
        var second = Behaviour(Answering("second report"), secondStore, new GraphChunkStore(vectors));

        var firstRun = first.DetectNowAsync(Context("doc-0"), new GraphChunkStore(held), ct);
        await held.Reached.Task.WaitAsync(ct);
        Assert.True(await second.DetectNowAsync(Context("doc-1"), new GraphChunkStore(vectors), ct) > 0);
        held.Release.SetResult();
        _ = await firstRun;

        var published = await PublishedAsync(vectors);
        Assert.NotEmpty(published);
        Assert.All(published, r => Assert.Equal("second report", r.Chunk.Text));
        var state = (await firstStore.GetReportPublicationAsync(ct))!;
        Assert.False(state.Due);
        Assert.Equal([state.Generation], state.Unretired);
    }

    [Fact]
    public async Task TheFirstPublicationRetiresLegacyReportChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        await vectors.StoreAsync([ReportChunk(GraphProjectionRebuilder.ReportDocumentId, 1, "legacy report", generation: 0)], ct);
        var chunks = new GraphChunkStore(vectors);

        Assert.True(await Behaviour(Answering("report"), store, chunks).DetectNowAsync(Context("doc-0"), chunks, ct) > 0);

        Assert.DoesNotContain(await PublishedAsync(vectors), r => string.Equals(r.Chunk.Text, "legacy report", StringComparison.Ordinal));
    }

    /// <remarks>
    /// Without a report store, detection hands its chunks to the ingest and the router stores them.
    /// With the graph store, the router publishes them the same way: under their generation's id,
    /// retiring the earlier generation's chunks.
    /// </remarks>
    [Fact]
    public async Task TheRouterPublishesReportChunksUnderTheirGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var router = new GraphChunkRoutingBehavior(chunks, store);

        foreach (var report in new[] { "first report", "second report" })
        {
            var detection = new CommunityDetectionBehavior(
                Answering(report), _embedder, store, new GraphRagOptions { Enabled = true }, []);
            var ctx = Context($"doc-{report}");
            Assert.True(await detection.DetectNowAsync(ctx, publishTo: null, ct) > 0);
            await router.HandleAsync(ctx, ct, Next);
        }

        var state = (await store.GetReportPublicationAsync(ct))!;
        var published = await PublishedAsync(vectors);
        Assert.NotEmpty(published);
        Assert.All(published, r =>
        {
            Assert.Equal("second report", r.Chunk.Text);
            Assert.Equal($"{GraphProjectionRebuilder.ReportDocumentId}/{state.Generation}", r.Chunk.DocumentId.Value);
        });
        Assert.False(state.Due);
        Assert.Equal([state.Generation], state.Unretired);
    }

    /// <remarks>
    /// Without a report store, a generation is published only once the router has stored its
    /// chunks. A router whose store fails leaves the publication due for the next ingest.
    /// </remarks>
    [Fact]
    public async Task AGenerationRoutedThroughAFailingStoreStaysDue()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        var router = new GraphChunkRoutingBehavior(new GraphChunkStore(new FailingStoreVectorStore(vectors)), store);
        var detection = new CommunityDetectionBehavior(
            Answering("report"), _embedder, store, new GraphRagOptions { Enabled = true }, []);
        var ctx = Context("doc-0");

        Assert.True(await detection.DetectNowAsync(ctx, publishTo: null, ct) > 0);
        Assert.True((await store.GetReportPublicationAsync(ct))!.Due);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await router.HandleAsync(ctx, ct, Next));

        Assert.True((await store.GetReportPublicationAsync(ct))!.Due);
    }

    /// <remarks>
    /// A batch holding reports but no graph chunks of its own document still replaces that
    /// document's earlier ones, but only after the reports are published: a failed publication
    /// leaves them (#1213).
    /// </remarks>
    [Fact]
    public async Task AFailedPublicationLeavesTheDocumentsEarlierGraphChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        await vectors.StoreAsync([ReportChunk("doc-0", 1, "earlier graph chunk", 0)], ct);
        var router = new GraphChunkRoutingBehavior(new GraphChunkStore(new FailingStoreVectorStore(vectors)), store);
        var detection = new CommunityDetectionBehavior(
            Answering("report"), _embedder, store, new GraphRagOptions { Enabled = true }, []);
        var ctx = Context("doc-0");
        Assert.True(await detection.DetectNowAsync(ctx, publishTo: null, ct) > 0);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await router.HandleAsync(ctx, ct, Next));

        var kept = await vectors.GetChunksAsync([new ChunkKey("doc-0", -1)], ct);
        Assert.Single(kept);
    }

    /// <remarks>
    /// The router without the graph store cannot record a generation as published, so detection
    /// would stay due and run on every ingest. It refuses such a batch before writing anything.
    /// </remarks>
    [Fact]
    public async Task TheRouterWithoutTheGraphStoreRefusesReportChunksWithAGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        await vectors.StoreAsync([ReportChunk("doc-0", 1, "earlier graph chunk", 0)], ct);
#pragma warning disable CS0618 // The obsolete constructor is the subject of this test.
        var router = new GraphChunkRoutingBehavior(new GraphChunkStore(vectors));
#pragma warning restore CS0618
        var detection = new CommunityDetectionBehavior(
            Answering("report"), _embedder, store, new GraphRagOptions { Enabled = true }, []);
        var ctx = Context("doc-0");
        Assert.True(await detection.DetectNowAsync(ctx, publishTo: null, ct) > 0);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await router.HandleAsync(ctx, ct, Next));

        Assert.Contains(nameof(IGraphStore), refused.Message, StringComparison.Ordinal);
        Assert.Single(await PublishedAsync(vectors));
    }

    /// <remarks>
    /// The removal lands after the run read the version it checks at, inside the content check.
    /// The published set was built from that same version, so the retry mark must be the version
    /// after the removal, or the store would not report the publication due.
    /// </remarks>
    [Fact]
    public async Task ARemovalDuringTheContentCheckArmsTheRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        await store.AddEntitiesAsync(
            [new GraphEntity("A1", "Org", "secret text") { SourceDocumentId = "doc-secret", SourceChunkIds = ["doc-secret_0"] }], ct);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        Assert.True(await Behaviour(Answering("first"), store, chunks).DetectNowAsync(Context("doc-0"), chunks, ct) > 0);
        Assert.False((await store.GetReportPublicationAsync(ct))!.Due);
        var hooked = new HookedGraphStore(store)
        {
            OnFirstEntitiesRead = () => store.RemoveDocumentAsync("doc-secret", ct),
        };

        Assert.Equal(0, await Behaviour(Answering("second"), hooked, chunks).DetectNowAsync(Context("doc-1"), chunks, ct));

        Assert.True((await store.GetReportPublicationAsync(ct))!.Due);
    }

    /// <remarks>
    /// A rebuild read the graph empty, and another writer filled it before the rebuild checked.
    /// The rebuild must not commit an empty set over the entities.
    /// </remarks>
    [Fact]
    public async Task ARebuildThatReadAnEmptyGraphCommitsNothingOnceEntitiesExist()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var hooked = new HookedGraphStore(store) { AfterFirstLoad = () => SeedTwoCliquesAsync(store) };

        Assert.Equal(0, await Behaviour(Answering("report"), hooked, chunks).DetectNowAsync(Context("doc-0"), chunks, ct));

        Assert.Equal(0, (await store.GetReportPublicationAsync(ct))!.Generation);
    }

    /// <remarks>
    /// One run ends while another still runs. A due publication must not start a third run beside
    /// the one still running, as a missing report could not before #1129.
    /// </remarks>
    [Fact]
    public async Task ADuePublicationStartsNoRunWhileAnotherStillRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        await SeedTwoCliquesAsync(store);
        using var vectors = new InMemoryVectorStore();
        var chunks = new GraphChunkStore(vectors);
        var calls = 0;
        var firstTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // runB's two calls, both held on gateB. Counting before they arrive would charge a late one
        // to HandleAsync (#1223).
        var allFour = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateA = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateB = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Picked by call number in the same step that counts the call, so a call cannot take a
        // gate meant for another run, whatever the interleaving.
        TaskCompletionSource<ChatResponse>[] gates = [gateA, gateA, gateB, gateB];
        var chat = Substitute.For<IChatClient>();
        _ = chat.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref calls);
                switch (call)
                {
                    case 2:
                        firstTwo.TrySetResult();
                        break;
                    case 4:
                        allFour.TrySetResult();
                        break;
                }

                return call <= gates.Length ? gates[call - 1].Task : Task.FromResult(Reply("extra"));
            });
        var sut = Behaviour(chat, store, chunks);

        var runA = sut.DetectNowAsync(Context("doc-a"), chunks, ct);
        await firstTwo.Task.WaitAsync(ct);
        var runB = sut.DetectNowAsync(Context("doc-b"), chunks, ct);
        gateA.SetResult(Reply("a"));
        _ = await runA;
        await store.MarkReportsDueAsync(long.MaxValue / 2, ct);
        // A runB that ends before its two calls, by a fault or otherwise, fails here instead of
        // hanging until ct cancels.
        if (await Task.WhenAny(allFour.Task, runB).WaitAsync(ct) == runB)
        {
            _ = await runB;
            Assert.Fail("runB ended before making its two chat calls.");
        }

        var before = Volatile.Read(ref calls);

        await sut.HandleAsync(Context("doc-c"), ct, Next);

        Assert.Equal(before, Volatile.Read(ref calls));
        gateB.SetResult(Reply("b"));
        _ = await runB;
    }

    [Theory]
    [InlineData("graphrag://communities", true)]
    [InlineData("graphrag://communities/12", true)]
    [InlineData("graphrag://communities/customer", false)]
    [InlineData("graphrag://communities/", false)]
    [InlineData("graphrag://communities/12/a", false)]
    public void OnlyTheReportIdsAreReserved(string documentId, bool reserved) =>
        Assert.Equal(reserved, ReservedDocumentId.IsReserved(documentId));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportChunkOfAnEarlierGenerationIsNotMapped(bool guarded)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        using var documents = new InMemoryVectorStore();
        using var vectors = new InMemoryVectorStore();
        await store.AddEntitiesAsync([new GraphEntity("ALPHA", "Thing", "alpha") { SourceChunkIds = ["public_0"] }], ct);
        await documents.StoreAsync([Article("public", 0, "alpha is public")], ct);
        var version = (await store.GetGraphVersionAsync(ct))!.Value;
        var first = await store.CommitCommunitiesAsync([new Community(1, 0, ["ALPHA"], "first report")], version, version, ct);
        await vectors.StoreAsync([ReportChunk("graphrag://communities/1", 1, "first report", first.Generation)], ct);
        _ = await store.CommitCommunitiesAsync([new Community(1, 0, ["ALPHA"], "second report")], version, version, ct);
        var model = new RecordingChatClient();
        var sut = new GraphGlobalSearchBehavior(
            model, new GraphRagGlobalSearchOptions(), new GraphChunkStore(vectors), _embedder, store, documents,
            guarded ? [new DroppingGuard(_ => false)] : []);

        await sut.HandleAsync(Retrieval(), ct, NoResults);

        Assert.DoesNotContain(model.Prompts, p => p.Contains("report", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReportChunkWithoutAGenerationIsNotMappedToAVersionedCommunity()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        using var documents = new InMemoryVectorStore();
        using var vectors = new InMemoryVectorStore();
        await store.AddEntitiesAsync([new GraphEntity("ALPHA", "Thing", "alpha")], ct);
        var version = (await store.GetGraphVersionAsync(ct))!.Value;
        _ = await store.CommitCommunitiesAsync([new Community(1, 0, ["ALPHA"], "current report")], version, version, ct);
        await vectors.StoreAsync([ReportChunk(GraphProjectionRebuilder.ReportDocumentId, 1, "legacy report", generation: 0)], ct);
        var model = new RecordingChatClient();
        var sut = new GraphGlobalSearchBehavior(
            model, new GraphRagGlobalSearchOptions(), new GraphChunkStore(vectors), _embedder, store, documents, []);

        await sut.HandleAsync(Retrieval(), ct, NoResults);

        Assert.DoesNotContain(model.Prompts, p => p.Contains("report", StringComparison.Ordinal));
    }

    /// <remarks>
    /// A republication between the guarded path's two community reads can keep the report text
    /// identical while the members' sources changed. The generation tells the two reads apart.
    /// </remarks>
    [Fact]
    public async Task AReportRepublishedWithTheSameTextBetweenTheGuardedReadsIsNotMapped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteGraphStore(_file);
        using var documents = new InMemoryVectorStore();
        using var vectors = new InMemoryVectorStore();
        await store.AddEntitiesAsync([new GraphEntity("ALPHA", "Thing", "alpha") { SourceChunkIds = ["public_0"] }], ct);
        await documents.StoreAsync([Article("public", 0, "alpha is public")], ct);
        var version = (await store.GetGraphVersionAsync(ct))!.Value;
        Community[] communities = [new Community(1, 0, ["ALPHA"], "the report")];
        var first = await store.CommitCommunitiesAsync(communities, version, version, ct);
        await vectors.StoreAsync([ReportChunk("graphrag://communities/1", 1, "the report", first.Generation)], ct);
        var racing = new RepublishingGraphStore(store, communities, version);
        var model = new RecordingChatClient();
        var sut = new GraphGlobalSearchBehavior(
            model, new GraphRagGlobalSearchOptions(), new GraphChunkStore(vectors), _embedder, racing, documents,
            [new DroppingGuard(_ => false)]);

        await sut.HandleAsync(Retrieval(), ct, NoResults);

        Assert.True(racing.Republished);
        Assert.DoesNotContain(model.Prompts, p => p.Contains("the report", StringComparison.Ordinal));
    }

    private CommunityDetectionBehavior Behaviour(IChatClient chat, IGraphStore store, GraphChunkStore chunks) =>
        new(chat, _embedder, store, new GraphRagOptions { Enabled = true }, [], chunks);

    private static async Task SeedTwoCliquesAsync(IGraphStore store)
    {
        string[] groupA = ["A1", "A2", "A3", "A4"];
        string[] groupB = ["B1", "B2", "B3", "B4"];
        await store.AddEntitiesAsync([.. groupA.Concat(groupB).Select(n => new GraphEntity(n, "Org", $"Company {n}"))]);
        var relationships = new List<GraphRelationship>();
        for (var i = 0; i < 4; i++)
        {
            for (var j = i + 1; j < 4; j++)
            {
                relationships.Add(new GraphRelationship(groupA[i], groupA[j], "works with"));
                relationships.Add(new GraphRelationship(groupB[i], groupB[j], "works with"));
            }
        }

        await store.AddRelationshipsAsync(relationships);
    }

    private static IngestionContext Context(string documentId) => new()
    {
        Stream = Stream.Null,
        Metadata = new DocumentMetadata { DocumentId = new DocumentId(documentId), FileName = "test.txt" },
    };

    private static RetrievalContext Retrieval() => new()
    {
        Query = "What are the main themes?",
        Options = new RetrievalOptions(),
    };

    private static ValueTask<IngestionResult> Next(IngestionContext c, CancellationToken _) =>
        ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 });

    private static ValueTask<IReadOnlyList<SearchResult>> NoResults(RetrievalContext ctx, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<SearchResult>>([]);

    private static ChatResponse Reply(string text) => new([new ChatMessage(ChatRole.Assistant, text)]);

    private static IChatClient Answering(string text) => GatedChat(CompletedWith(Reply(text)));

    private static TaskCompletionSource<ChatResponse> CompletedWith(ChatResponse response)
    {
        var source = new TaskCompletionSource<ChatResponse>();
        source.SetResult(response);
        return source;
    }

    private static IChatClient GatedChat(TaskCompletionSource<ChatResponse> gate)
    {
        var chat = Substitute.For<IChatClient>();
        _ = chat.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => gate.Task);
        return chat;
    }

    private static IEmbeddingGenerator<string, Embedding<float>> FixedEmbedder()
    {
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        _ = embedder.GenerateAsync(
                Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult<GeneratedEmbeddings<Embedding<float>>>(
                new(callInfo.Arg<IEnumerable<string>>()!.Select(_ => new Embedding<float>(Vector)).ToList())));
        return embedder;
    }

    private static async Task<IReadOnlyList<SearchResult>> PublishedAsync(InMemoryVectorStore store) =>
        await store.SearchAsync(Vector, new SearchOptions { TopK = 100 }, TestContext.Current.CancellationToken);

    private static EmbeddedChunk ReportChunk(string documentId, int communityId, string text, long generation)
    {
        var metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
        {
            ["graph_type"] = "community_report",
            ["community_id"] = communityId.ToString(CultureInfo.InvariantCulture),
            ["community_level"] = "0",
        };
        if (generation > 0)
        {
            metadata["community_generation"] = generation.ToString(CultureInfo.InvariantCulture);
        }

        return new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(documentId), ChunkIndex = -communityId, Metadata = metadata },
            Embedding = Vector,
        };
    }

    private static EmbeddedChunk Article(string documentId, int index, string text) => new()
    {
        Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(documentId), ChunkIndex = index },
        Embedding = Vector,
    };

    /// <summary>Holds the first store until released, so another publisher can finish first.</summary>
    private sealed class HeldStoreVectorStore(InMemoryVectorStore inner) : IVectorStore
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            Reached.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await inner.StoreAsync(chunks, cancellationToken);
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);
    }

    /// <summary>Forwards everything to a SQLite store, version members too, with hooks on the first reads.</summary>
    private sealed class HookedGraphStore(SqliteGraphStore inner) : IGraphStore
    {
        private int _loads;
        private int _entityReads;

        /// <summary>Runs after the first whole-graph read has returned its rows.</summary>
        public Func<Task>? AfterFirstLoad { get; init; }

        /// <summary>Runs before the first batch entity read reads the store.</summary>
        public Func<Task>? OnFirstEntitiesRead { get; init; }

        public async Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default)
        {
            var snapshot = await inner.GetFullGraphAsync(ct);
            if (Interlocked.Increment(ref _loads) == 1 && AfterFirstLoad is not null)
            {
                await AfterFirstLoad();
            }

            return snapshot;
        }

        public async Task<IReadOnlyList<GraphEntity>> GetEntitiesAsync(IReadOnlyList<string> names, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _entityReads) == 1 && OnFirstEntitiesRead is not null)
            {
                await OnFirstEntitiesRead();
            }

            return await inner.GetEntitiesAsync(names, ct);
        }

        public Task<long?> GetGraphVersionAsync(CancellationToken ct = default) => inner.GetGraphVersionAsync(ct);

        public Task<CommunityCommit> CommitCommunitiesAsync(
            IReadOnlyList<Community> communities, long builtFromVersion, long checkedAtVersion, CancellationToken ct = default) =>
            inner.CommitCommunitiesAsync(communities, builtFromVersion, checkedAtVersion, ct);

        public Task<ReportPublicationState?> GetReportPublicationAsync(CancellationToken ct = default) =>
            inner.GetReportPublicationAsync(ct);

        public Task<bool> MarkReportsPublishedAsync(long generation, CancellationToken ct = default) =>
            inner.MarkReportsPublishedAsync(generation, ct);

        public Task MarkReportsRetiredAsync(IReadOnlyList<long> generations, CancellationToken ct = default) =>
            inner.MarkReportsRetiredAsync(generations, ct);

        public Task MarkReportsDueAsync(long version, CancellationToken ct = default) => inner.MarkReportsDueAsync(version, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(names, ct);

        public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default) =>
            inner.AddEntitiesAsync(entities, ct);

        public Task SetPageRankScoresAsync(IReadOnlyDictionary<string, double> scores, CancellationToken ct = default) =>
            inner.SetPageRankScoresAsync(scores, ct);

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

        public Task<IReadOnlyList<Community>> GetCommunitiesAsync(IReadOnlyCollection<int> ids, CancellationToken ct = default) =>
            inner.GetCommunitiesAsync(ids, ct);

        public Task<IReadOnlyList<int>> RemoveDocumentAsync(string documentId, CancellationToken ct = default) =>
            inner.RemoveDocumentAsync(documentId, ct);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default) =>
            inner.DeleteByDocumentIdAsync(documentId, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A vector store whose every store fails.</summary>
    private sealed class FailingStoreVectorStore(InMemoryVectorStore inner) : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("store failed");

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);
    }

    /// <summary>Commits the same communities again, under a new generation, after the first community read.</summary>
    private sealed class RepublishingGraphStore(SqliteGraphStore inner, IReadOnlyList<Community> communities, long version) : IGraphStore
    {
        public bool Republished { get; private set; }

        public async Task<IReadOnlyList<Community>> GetCommunitiesAsync(
            IReadOnlyCollection<int> ids, CancellationToken ct = default)
        {
            var read = await inner.GetCommunitiesAsync(ids, ct);
            if (!Republished)
            {
                Republished = true;
                _ = await inner.CommitCommunitiesAsync(communities, version, version, ct);
            }

            return read;
        }

        public Task<IReadOnlyList<GraphEntity>> GetEntitiesAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetEntitiesAsync(names, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(names, ct);

        public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default) =>
            inner.AddEntitiesAsync(entities, ct);

        public Task SetPageRankScoresAsync(IReadOnlyDictionary<string, double> scores, CancellationToken ct = default) =>
            inner.SetPageRankScoresAsync(scores, ct);

        public Task AddRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default) =>
            inner.AddRelationshipsAsync(relationships, ct);

        public Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(string entityName, int depth, CancellationToken ct = default) =>
            inner.GetNeighborsAsync(entityName, depth, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(string entityName, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(entityName, ct);

        public Task SetCommunitiesAsync(IReadOnlyList<Community> value, CancellationToken ct = default) =>
            inner.SetCommunitiesAsync(value, ct);

        public Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(string entityName, CancellationToken ct = default) =>
            inner.GetCommunitiesForEntityAsync(entityName, ct);

        public Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default) => inner.GetFullGraphAsync(ct);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default) =>
            inner.DeleteByDocumentIdAsync(documentId, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Lock _gate = new();

        public List<string> Prompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                foreach (var message in messages)
                {
                    Prompts.Add(message.Text);
                }
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "partial")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
