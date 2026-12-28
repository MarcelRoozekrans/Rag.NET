using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Xunit;

namespace Rag.NET.Tests.Ingestion.Behaviors;

public class StorageAndEmbeddingBehaviorTests
{
    // ── Helpers ──────────────────────────────────────────────────────────────

    private static IngestionContext MakeContext(
        DocumentMetadata? metadata = null,
        IProgress<IngestionProgress>? progress = null)
    {
        return new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = metadata ?? new DocumentMetadata
            {
                DocumentId = new DocumentId("doc-1"),
                FileName = "test.txt",
                ContentType = "text/plain",
            },
            Progress = progress,
        };
    }

    private static ValueTask<IngestionResult> NeverCalledNext(IngestionContext ctx, CancellationToken _)
        => throw new InvalidOperationException("next should not have been called");

    // ── EmbeddingBehavior ────────────────────────────────────────────────────

    [Fact]
    public async Task EmbeddingBehavior_EmbedderCalledWithChunkTexts_AndEmbeddedChunksPopulated()
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();

        var chunk1 = new TextChunk { Text = "hello", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 };
        var chunk2 = new TextChunk { Text = "world", DocumentId = new DocumentId("doc-1"), ChunkIndex = 1 };

        var vec1 = new float[] { 0.1f, 0.2f };
        var vec2 = new float[] { 0.3f, 0.4f };

        embedder.GenerateAsync(
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<EmbeddingGenerationOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>(
            [
                new Embedding<float>(vec1),
                new Embedding<float>(vec2),
            ]));

        var sut = new EmbeddingBehavior { Embedder = embedder };

        var ctx = MakeContext();
        ctx.Chunks.Add(chunk1);
        ctx.Chunks.Add(chunk2);

        await sut.HandleAsync(ctx, ct, (c, _) => ValueTask.FromResult(
            new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        await embedder.Received(1).GenerateAsync(
            Arg.Is<IEnumerable<string>>(texts => texts!.SequenceEqual(new[] { "hello", "world" })),
            Arg.Any<EmbeddingGenerationOptions?>(),
            Arg.Any<CancellationToken>());

        Assert.Equal(2, ctx.EmbeddedChunks.Count);
        Assert.Same(chunk1, ctx.EmbeddedChunks[0].Chunk);
        Assert.Same(chunk2, ctx.EmbeddedChunks[1].Chunk);
        Assert.Equal(vec1, ctx.EmbeddedChunks[0].Embedding.ToArray());
        Assert.Equal(vec2, ctx.EmbeddedChunks[1].Embedding.ToArray());
    }

    [Fact]
    public async Task EmbeddingBehavior_ReportsEmbeddingProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<EmbeddingGenerationOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>(
            [
                new Embedding<float>(new float[] { 1f }),
            ]));

        var reports = new List<IngestionProgress>();
        var progress = Substitute.For<IProgress<IngestionProgress>>();
        progress.When(p => p.Report(Arg.Any<IngestionProgress>()))
            .Do(ci => reports.Add(ci.Arg<IngestionProgress>()!));

        var sut = new EmbeddingBehavior { Embedder = embedder };
        var ctx = MakeContext(progress: progress);
        ctx.Chunks.Add(new TextChunk { Text = "hi", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 });

        await sut.HandleAsync(ctx, ct, (c, _) => ValueTask.FromResult(
            new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        Assert.Single(reports);
        Assert.Equal(IngestionProgressStage.Embedding, reports[0].Stage);
        Assert.Equal(1, reports[0].Current);
        Assert.Equal(1, reports[0].Total);
    }

    // ── StorageBehavior ───────────────────────────────────────────────────────

    /// <summary>
    /// Previous append-only entries are purged for ids the context names, not only for the
    /// document being ingested.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One ingest can carry chunks belonging to another document.</b> Under
    /// <c>RaptorTreeScope.Corpus</c> the RAPTOR behaviour appends the whole corpus tree to whichever
    /// article triggered the rebuild, with each summary filed under <c>raptor://corpus-tree</c>.
    /// Purging only <c>Metadata.DocumentId</c> meant the previous tree's BM25 postings were never
    /// removed and every rebuild appended another full copy — unbounded growth of exactly the
    /// duplication this method exists to prevent (#336).
    /// </para>
    /// <para>
    /// The vector store is purged for these ids too (#1103). It upserts on
    /// <c>(DocumentId, ChunkIndex)</c>, so it never doubled, but a rebuilt tree with fewer
    /// summaries than the last one left the surplus searchable. The ingesting document's own id is
    /// still not deleted from the vector store: see <c>StorageBehavior.StoreVectorsAsync</c>. This
    /// test pins the fallback for a store without
    /// <see cref="IVectorStore.SupportsDeleteFromChunkIndex"/>: delete, then write.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Storage_PurgesAdditionalDocumentIds_FromEveryStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var bm25 = Substitute.For<IBm25Index>();
        var dataManager = Substitute.For<IRagDataManager>();
        var calls = new List<string>();
        vectorStore.DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => { calls.Add($"delete {call.ArgAt<string>(0)}"); return Task.CompletedTask; });
        vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add("store " + string.Join(",", call.ArgAt<IReadOnlyList<EmbeddedChunk>>(0).Select(c => c.Chunk.DocumentId.Value)));
                return Task.CompletedTask;
            });

        var sut = new StorageBehavior
        {
            VectorStore = vectorStore,
            Bm25Index = bm25,
            DataManager = dataManager,
        };

        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "hello", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 },
            Embedding = new float[] { 0.5f },
        });
        ctx.EmbeddedChunks.Add(new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "summary", DocumentId = new DocumentId("raptor://corpus-tree"), ChunkIndex = 0 },
            Embedding = new float[] { 0.5f },
        });

        _ = await sut.HandleAsync(ctx, ct, NeverCalledNext);

        bm25.Received(1).Remove("raptor://corpus-tree");
        dataManager.Received(1).Remove("raptor://corpus-tree");

        bm25.Received(1).Remove(ctx.Metadata.DocumentId);

        // This store can only delete a whole document, so each is deleted before its own chunks are
        // written, or the delete would take the new version with it (#1368).
        Assert.Equal(["delete doc-1", "store doc-1", "delete raptor://corpus-tree", "store raptor://corpus-tree"], calls);
    }

    private static IVectorStore RecordingTailDeleteStore(List<string> calls, bool sparse = false)
    {
        var vectorStore = sparse ? Substitute.For<IVectorStore, ISparseSearchable>() : Substitute.For<IVectorStore>();
        vectorStore.SupportsDeleteFromChunkIndex.Returns(true);
        vectorStore.DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => { calls.Add($"delete {call.ArgAt<string>(0)}"); return Task.CompletedTask; });
        vectorStore.DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => { calls.Add($"delete {call.ArgAt<string>(0)} from {call.ArgAt<int>(1)}"); return Task.CompletedTask; });
        vectorStore.StoreAsync(Arg.Any<IReadOnlyList<EmbeddedChunk>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add("store " + string.Join(",", call.ArgAt<IReadOnlyList<EmbeddedChunk>>(0)
                    .Select(c => $"{c.Chunk.DocumentId.Value}#{c.Chunk.ChunkIndex}")));
                return Task.CompletedTask;
            });
        return vectorStore;
    }

    private static EmbeddedChunk Embedded(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk { Text = $"{documentId}#{chunkIndex}", DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex },
        Embedding = new float[] { 0.5f },
    };

    /// <summary>
    /// A store that can delete from a chunk index gets the replaced document written first and its
    /// surplus trimmed after, so a failure at any step leaves the document searchable (#1211).
    /// </summary>
    [Fact]
    public async Task Storage_WritesAReplacedDocumentFirst_ThenTrimsItsTail()
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingTailDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 1));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            ["store doc-1#0,raptor://corpus-tree#1,raptor://corpus-tree#0", "delete doc-1 from 1", "delete raptor://corpus-tree from 2"],
            calls);
    }

    /// <summary>
    /// A replaced document with nothing to write this time is trimmed from zero: all of it goes.
    /// </summary>
    [Fact]
    public async Task Storage_TrimsAReplacedDocumentWithNoNewChunks_FromZero()
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingTailDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(["store doc-1#0", "delete doc-1 from 1", "delete raptor://corpus-tree from 0"], calls);
    }

    /// <summary>
    /// With only the tail delete, write-then-trim is sound only when the new chunks cover every index
    /// below the bound: the upsert must have replaced each of them. A gap falls back to
    /// delete-then-write.
    /// </summary>
    [Theory]
    [InlineData(new[] { 1, 2 })]
    [InlineData(new[] { 0, 2 })]
    public async Task Storage_FallsBackToDeleteThenWrite_WhenTheNewIndicesDoNotStartAtZeroWithoutGaps(int[] indices)
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingTailDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        foreach (var index in indices)
            ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", index));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            [
                "store doc-1#0",
                "delete doc-1 from 1",
                "delete raptor://corpus-tree",
                "store " + string.Join(",", indices.Select(i => $"raptor://corpus-tree#{i}")),
            ],
            calls);
    }

    /// <summary>
    /// On a store that can only trim the tail, only the corpus tree is known to number every
    /// version from 0. Any other id could have held negative indices the tail trim does not reach,
    /// so it keeps delete-then-write.
    /// </summary>
    [Fact]
    public async Task Storage_DeletesFirst_ForAReplacedDocumentOtherThanTheCorpusTree()
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingTailDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(["store doc-1#0", "delete doc-1 from 1", "delete custom://set", "store custom://set#0"], calls);
    }

    private static IVectorStore RecordingRangeDeleteStore(List<string> calls, bool sparse = false)
    {
        var vectorStore = RecordingTailDeleteStore(calls, sparse);
        vectorStore.SupportsDeleteChunkIndexRange.Returns(true);
        vectorStore.DeleteByDocumentIdAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add(string.Create(
                    CultureInfo.InvariantCulture, $"delete {call.ArgAt<string>(0)} {Bound(call.ArgAt<int>(1))}..{Bound(call.ArgAt<int>(2))}"));
                return Task.CompletedTask;
            });
        return vectorStore;

        static string Bound(int index) => index switch
        {
            int.MinValue => "min",
            int.MaxValue => "max",
            _ => index.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// A store that can delete a range of chunk indices gets any replaced document written first
    /// and everything outside its new run trimmed after, on both sides, so a previous version's
    /// negative indices go too and the corpus tree is no special case (#1213).
    /// </summary>
    [Theory]
    [InlineData("raptor://corpus-tree")]
    [InlineData("custom://set")]
    public async Task Storage_WritesAReplacedDocumentFirst_ThenTrimsBothSides_OnARangeStore(string id)
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingRangeDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add(id);
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded(id, 1));
        ctx.EmbeddedChunks.Add(Embedded(id, 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal([$"store doc-1#0,{id}#1,{id}#0", "delete doc-1 1..max", $"delete {id} min..-1", $"delete {id} 2..max"], calls);
    }

    /// <summary>Graph chunks run down from -1, and the run is trimmed below and above the same way.</summary>
    [Fact]
    public async Task Storage_TrimsAroundANegativeRun_OnARangeStore()
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingRangeDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", -1));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", -2));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            ["store doc-1#0,custom://set#-1,custom://set#-2", "delete doc-1 1..max", "delete custom://set min..-3", "delete custom://set 0..max"],
            calls);
    }

    /// <summary>A replaced document with nothing to write this time is deleted whole, after the write.</summary>
    [Fact]
    public async Task Storage_DeletesAReplacedDocumentWithNoNewChunks_AfterTheWrite_OnARangeStore()
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingRangeDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(["store doc-1#0", "delete doc-1 1..max", "delete custom://set"], calls);
    }

    /// <summary>
    /// A gap is trimmed after the write like the rest, and a duplicate index is no gap: neither makes
    /// a range store delete first (#1368).
    /// </summary>
    [Theory]
    [InlineData(new[] { -1, -3 }, new[] { "min..-4", "-2..-2", "0..max" })]
    [InlineData(new[] { 0, 0 }, new[] { "min..-1", "1..max" })]
    public async Task Storage_TrimsEachGap_AfterTheWrite_OnARangeStore(int[] indices, string[] trims)
    {
        var calls = new List<string>();
        var sut = new StorageBehavior { VectorStore = RecordingRangeDeleteStore(calls), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        foreach (var index in indices)
            ctx.EmbeddedChunks.Add(Embedded("custom://set", index));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            [
                "store doc-1#0," + string.Join(",", indices.Select(i => string.Create(CultureInfo.InvariantCulture, $"custom://set#{i}"))),
                "delete doc-1 1..max",
                .. trims.Select(t => $"delete custom://set {t}"),
            ],
            calls);
    }

    /// <summary>
    /// A federation is not sparse-searchable itself, but its primary, which takes every write, can
    /// hold sparse vectors; writing first would leave them on the rewritten indices, so it deletes
    /// first like the primary would.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Storage_DeletesFirst_OnAFederationWhosePrimaryIsSparseCapable(bool sparsePrimary)
    {
        var calls = new List<string>();
        var federation = new Rag.NET.Storage.FederatedVectorStore(
            [RecordingRangeDeleteStore(calls, sparsePrimary), Substitute.For<IVectorStore>()], new FederatedStoreOptions());
        var sut = new StorageBehavior { VectorStore = federation, Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            sparsePrimary
                ? ["delete doc-1 0..max", "store doc-1#0", "delete custom://set", "store custom://set#0"]
                : ["store doc-1#0,custom://set#0", "delete doc-1 1..max", "delete custom://set min..-1", "delete custom://set 1..max"],
            calls);
    }

    /// <summary>
    /// A dense write does not replace a sparse vector on every store, so writing first would leave
    /// the previous tree's sparse vectors on the rewritten indices. Sparse stores delete first.
    /// </summary>
    [Fact]
    public async Task Storage_DeletesFirst_OnASparseCapableStore()
    {
        var calls = new List<string>();
        var sut = new StorageBehavior
        {
            VectorStore = RecordingTailDeleteStore(calls, sparse: true),
            Bm25Index = Substitute.For<IBm25Index>(),
        };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            ["delete doc-1 from 0", "store doc-1#0", "delete raptor://corpus-tree", "store raptor://corpus-tree#0"], calls);
    }

    /// <summary>
    /// #1215 on the tail path: a sparse store with only the tail delete that can clear sparse
    /// vectors writes the tree first, clears its run's sparse vectors, then trims the tail.
    /// </summary>
    [Fact]
    public async Task Storage_WritesFirst_ClearsSparseThenTrimsTheTail_OnASparseStoreThatCanClear()
    {
        var calls = new List<string>();
        var vectorStore = RecordingTailDeleteStore(calls, sparse: true);
        var sparse = (ISparseSearchable)vectorStore;
        sparse.SupportsDeleteSparseVectors.Returns(true);
        sparse.DeleteSparseVectorsAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add($"clear sparse {call.ArgAt<string>(0)} {call.ArgAt<int>(1)}..{call.ArgAt<int>(2)}");
                return Task.CompletedTask;
            });
        var sut = new StorageBehavior { VectorStore = vectorStore, Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 1));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            [
                "store doc-1#0,raptor://corpus-tree#0,raptor://corpus-tree#1",
                "clear sparse doc-1 0..0",
                "clear sparse raptor://corpus-tree 0..1",
                "delete doc-1 from 1",
                "delete raptor://corpus-tree from 2",
            ],
            calls);
    }

    /// <summary>
    /// #1230: on a sparse store whose dense write replaces the whole record, as Pinecone and Qdrant
    /// do, the write has already dropped the previous sparse vectors, so the replacement writes
    /// first and trims without a clear, even on a store that cannot clear.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Storage_WritesFirst_WithoutAClear_OnASparseStoreWhoseDenseWriteReplacesSparse(bool rangeDelete)
    {
        var calls = new List<string>();
        var vectorStore = rangeDelete ? RecordingRangeDeleteStore(calls, sparse: true) : RecordingTailDeleteStore(calls, sparse: true);
        var sparse = (ISparseSearchable)vectorStore;
        sparse.DenseWriteReplacesSparseVectors.Returns(true);
        var sut = new StorageBehavior { VectorStore = vectorStore, Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 1));

        _ = await sut.HandleAsync(ctx, TestContext.Current.CancellationToken, NeverCalledNext);

        Assert.Equal(
            rangeDelete
                ?
                [
                    "store doc-1#0,raptor://corpus-tree#0,raptor://corpus-tree#1",
                    "delete doc-1 1..max",
                    "delete raptor://corpus-tree min..-1",
                    "delete raptor://corpus-tree 2..max",
                ]
                :
                [
                    "store doc-1#0,raptor://corpus-tree#0,raptor://corpus-tree#1",
                    "delete doc-1 from 1",
                    "delete raptor://corpus-tree from 2",
                ],
            calls);
        await sparse.DidNotReceiveWithAnyArgs().DeleteSparseVectorsAsync(default!, default, default, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The point of #1211, end to end: when the write of a rebuilt tree fails, the standing tree
    /// is still searchable, because nothing was deleted before the write.
    /// </summary>
    [Fact]
    public async Task Storage_KeepsTheStandingTree_WhenWritingItsReplacementFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new Rag.NET.Storage.InMemoryVectorStore();
        await inner.StoreAsync([Embedded("raptor://corpus-tree", 0), Embedded("raptor://corpus-tree", 1)], ct);
        var sut = new StorageBehavior { VectorStore = new FailingWriteStore(inner), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));

        await Assert.ThrowsAsync<IOException>(async () => await sut.HandleAsync(ctx, ct, NeverCalledNext));

        var standing = await inner.GetChunksAsync(
            [new ChunkKey("raptor://corpus-tree", 0), new ChunkKey("raptor://corpus-tree", 1)], ct);
        Assert.Equal(2, standing.Count);
    }

    /// <summary>
    /// #1215: a sparse-capable store keeps the standing tree when the write of its replacement
    /// fails, as a dense store does, because it can clear the rewritten indices' sparse vectors
    /// after the write instead of deleting the tree before it.
    /// </summary>
    [Fact]
    public async Task Storage_KeepsTheStandingTree_OnASparseStore_WhenWritingItsReplacementFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = new Rag.NET.Storage.InMemoryVectorStore();
        await inner.StoreAsync([Embedded("raptor://corpus-tree", 0), Embedded("raptor://corpus-tree", 1)], ct);
        var sut = new StorageBehavior { VectorStore = new FailingWriteSparseStore(inner), Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));

        await Assert.ThrowsAsync<IOException>(async () => await sut.HandleAsync(ctx, ct, NeverCalledNext));

        var standing = await inner.GetChunksAsync(
            [new ChunkKey("raptor://corpus-tree", 0), new ChunkKey("raptor://corpus-tree", 1)], ct);
        Assert.Equal(2, standing.Count);
    }

    /// <summary>
    /// #1215: written first on the in-memory store, a rebuilt tree keeps none of the previous
    /// tree's sparse vectors: not on the rewritten indices, and not above them.
    /// </summary>
    [Fact]
    public async Task Storage_LeavesNoPreviousSparseVector_WhenWritingASparseStoreFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new Rag.NET.Storage.InMemoryVectorStore();
        var sparse = new SparseVector { Indices = new[] { 7 }, Values = new[] { 1f } };
        await store.StoreAsync([Embedded("raptor://corpus-tree", 0), Embedded("raptor://corpus-tree", 1)], ct);
        await store.StoreSparseAsync(
            [(Embedded("raptor://corpus-tree", 0), sparse), (Embedded("raptor://corpus-tree", 1), sparse)], ct);
        var sut = new StorageBehavior { VectorStore = store, Bm25Index = Substitute.For<IBm25Index>() };
        var ctx = MakeContext();
        ctx.AdditionalAppendOnlyPurgeIds.Add("raptor://corpus-tree");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("raptor://corpus-tree", 0));

        _ = await sut.HandleAsync(ctx, ct, NeverCalledNext);

        Assert.Empty(await store.SearchSparseAsync(sparse, new SearchOptions { TopK = 10 }, ct));
        var tree = await store.GetChunksAsync(
            [new ChunkKey("raptor://corpus-tree", 0), new ChunkKey("raptor://corpus-tree", 1)], ct);
        Assert.Equal([0], tree.Select(c => c.ChunkIndex));
    }

    // Fails every write that holds a tree chunk, so delete-first, which writes the ingesting
    // document alone before its delete, reaches the delete and loses the standing tree.
    private sealed class FailingWriteSparseStore(Rag.NET.Storage.InMemoryVectorStore inner) : IVectorStore, ISparseSearchable
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            chunks.Any(c => string.Equals(c.Chunk.DocumentId.Value, "raptor://corpus-tree", StringComparison.Ordinal))
                ? throw new IOException("write failed")
                : inner.StoreAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public bool SupportsDeleteChunkIndexRange => true;

        public Task DeleteByDocumentIdAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);

        public Task StoreSparseAsync(
            IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items, CancellationToken cancellationToken = default) =>
            inner.StoreSparseAsync(items, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
            SparseVector query, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchSparseAsync(query, options, cancellationToken);

        public bool SupportsDeleteSparseVectors => true;

        public Task DeleteSparseVectorsAsync(
            string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
            inner.DeleteSparseVectorsAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
    }

    private sealed class FailingWriteStore(Rag.NET.Storage.InMemoryVectorStore inner) : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            throw new IOException("write failed");

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public bool SupportsDeleteFromChunkIndex => true;

        public Task DeleteByDocumentIdAsync(string documentId, int fromChunkIndex, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, fromChunkIndex, cancellationToken);
    }

    [Fact]
    public async Task StorageBehavior_CallsVectorStore_Bm25_And_DataManager()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var bm25 = Substitute.For<IBm25Index>();
        var dataManager = Substitute.For<IRagDataManager>();

        var sut = new StorageBehavior
        {
            VectorStore = vectorStore,
            Bm25Index = bm25,
            DataManager = dataManager,
        };

        var chunk = new TextChunk { Text = "hello", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 };
        var embeddedChunk = new EmbeddedChunk { Chunk = chunk, Embedding = new float[] { 0.5f } };

        var ctx = MakeContext();
        ctx.Chunks.Add(chunk);
        ctx.EmbeddedChunks.Add(embeddedChunk);

        var result = await sut.HandleAsync(ctx, ct, NeverCalledNext);

        await vectorStore.Received(1).StoreAsync(
            Arg.Is<IReadOnlyList<EmbeddedChunk>>(chunks => chunks!.SequenceEqual(ctx.EmbeddedChunks)), ct);
        bm25.Received(1).Add(chunk);
        dataManager.Received(1).Add(ctx.Metadata, ctx.Chunks);

        Assert.Equal("doc-1", result.DocumentId);
        Assert.Equal(1, result.ChunksStored);
    }

    /// <summary>
    /// Storing is a replace, not an append: the previous ingest's BM25 postings and
    /// data-manager rows are dropped <em>before</em> the new ones go in, with no dependence on
    /// <c>IngestionOptions.Overwrite</c>. Ordering is the whole point — removing after adding
    /// would delete the document outright.
    /// </summary>
    [Fact]
    public async Task StorageBehavior_RemovesPreviousEntriesBeforeAdding_WithoutOverwriteOption()
    {
        var ct = TestContext.Current.CancellationToken;
        var bm25 = Substitute.For<IBm25Index>();
        var dataManager = Substitute.For<IRagDataManager>();

        var sut = new StorageBehavior
        {
            VectorStore = Substitute.For<IVectorStore>(),
            Bm25Index = bm25,
            DataManager = dataManager,
        };

        var chunk = new TextChunk { Text = "hello", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 };
        var ctx = MakeContext();
        ctx.Chunks.Add(chunk);
        ctx.EmbeddedChunks.Add(new EmbeddedChunk { Chunk = chunk, Embedding = new float[] { 0.5f } });

        Assert.Null(ctx.Options); // the webhook path never sets options — the case the fix targets

        await sut.HandleAsync(ctx, ct, NeverCalledNext);

        Received.InOrder(() =>
        {
            bm25.Remove("doc-1");
            bm25.Add(chunk);
        });
        Received.InOrder(() =>
        {
            dataManager.Remove("doc-1");
            dataManager.Add(ctx.Metadata, ctx.Chunks);
        });
    }

    [Fact]
    public async Task StorageBehavior_IsTerminal_NextIsNeverCalled()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var bm25 = Substitute.For<IBm25Index>();

        var sut = new StorageBehavior
        {
            VectorStore = vectorStore,
            Bm25Index = bm25,
            DataManager = null,
        };

        var ctx = MakeContext();
        ctx.EmbeddedChunks.Add(new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "x", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 },
            Embedding = new float[] { 1f },
        });

        // NeverCalledNext will throw if called
        var result = await sut.HandleAsync(ctx, ct, NeverCalledNext);

        Assert.Equal("doc-1", result.DocumentId);
    }

    [Fact]
    public async Task StorageBehavior_NullDataManager_DoesNotThrow()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var bm25 = Substitute.For<IBm25Index>();

        var sut = new StorageBehavior
        {
            VectorStore = vectorStore,
            Bm25Index = bm25,
            DataManager = null,
        };

        var ctx = MakeContext();
        ctx.EmbeddedChunks.Add(new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "x", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 },
            Embedding = new float[] { 1f },
        });

        var ex = await Record.ExceptionAsync(() =>
            sut.HandleAsync(ctx, ct, NeverCalledNext).AsTask());

        Assert.Null(ex);
    }

    [Fact]
    public async Task StorageBehavior_ReportsStoringProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        var vectorStore = Substitute.For<IVectorStore>();
        var bm25 = Substitute.For<IBm25Index>();

        var reports = new List<IngestionProgress>();
        var progress = Substitute.For<IProgress<IngestionProgress>>();
        progress.When(p => p.Report(Arg.Any<IngestionProgress>()))
            .Do(ci => reports.Add(ci.Arg<IngestionProgress>()!));

        var sut = new StorageBehavior
        {
            VectorStore = vectorStore,
            Bm25Index = bm25,
            DataManager = null,
        };

        var ctx = MakeContext(progress: progress);
        ctx.EmbeddedChunks.Add(new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "x", DocumentId = new DocumentId("doc-1"), ChunkIndex = 0 },
            Embedding = new float[] { 1f },
        });

        await sut.HandleAsync(ctx, ct, NeverCalledNext);

        Assert.Single(reports);
        Assert.Equal(IngestionProgressStage.Storing, reports[0].Stage);
        Assert.Equal(1, reports[0].Current);
        Assert.Equal(1, reports[0].Total);
    }

    // ── StorageBehavior: embedding version stamping ──────────────────────────

    private sealed class FakeLogger : ILogger<StorageBehavior>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static IEmbeddingGenerator<string, Embedding<float>> MakeEmbedderWithMetadata(EmbeddingGeneratorMetadata? metadata)
    {
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GetService(typeof(EmbeddingGeneratorMetadata), Arg.Any<object?>()).Returns(metadata);
        return embedder;
    }

    private static StorageBehavior MakeStorageSut(
        IEmbeddingVersionStore? versionStore,
        IEmbeddingGenerator<string, Embedding<float>>? embedder,
        EmbeddingVersioningOptions? options = null,
        ILogger<StorageBehavior>? logger = null) =>
        new()
        {
            VectorStore = Substitute.For<IVectorStore>(),
            Bm25Index = Substitute.For<IBm25Index>(),
            VersionStore = versionStore,
            Embedder = embedder,
            VersioningOptions = options,
            Logger = logger,
        };

    private static IngestionContext MakeContextWithEmbeddedChunk(string docId = "doc-1", int dimension = 3)
    {
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = new DocumentMetadata { DocumentId = new DocumentId(docId), FileName = "test.txt", ContentType = "text/plain" },
        };
        var chunk = new TextChunk { Text = "hello", DocumentId = new DocumentId(docId), ChunkIndex = 0 };
        ctx.Chunks.Add(chunk);
        ctx.EmbeddedChunks.Add(new EmbeddedChunk { Chunk = chunk, Embedding = new float[dimension] });
        return ctx;
    }

    [Fact]
    public async Task StorageBehavior_StampsEmbeddingVersion_WhenIdentityResolves()
    {
        var ct = TestContext.Current.CancellationToken;
        var versionStore = Substitute.For<IEmbeddingVersionStore>();
        var embedder = MakeEmbedderWithMetadata(new EmbeddingGeneratorMetadata("openai", defaultModelId: "text-embedding-3-small"));
        var sut = MakeStorageSut(versionStore, embedder);
        var ctx = MakeContextWithEmbeddedChunk(dimension: 3);

        await sut.HandleAsync(ctx, ct, NeverCalledNext);

        await versionStore.Received(1).SetAsync("doc-1", "openai/text-embedding-3-small", 3, ct);
    }

    [Fact]
    public async Task StorageBehavior_StampsUsingOverrideModelId()
    {
        var ct = TestContext.Current.CancellationToken;
        var versionStore = Substitute.For<IEmbeddingVersionStore>();
        var sut = MakeStorageSut(versionStore, embedder: null, options: new EmbeddingVersioningOptions { ModelId = "custom-model" });
        var ctx = MakeContextWithEmbeddedChunk(dimension: 5);

        await sut.HandleAsync(ctx, ct, NeverCalledNext);

        await versionStore.Received(1).SetAsync("doc-1", "custom-model", 5, ct);
    }

    [Fact]
    public async Task StorageBehavior_IdentityUnresolvable_NoStamp_WarnsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var versionStore = Substitute.For<IEmbeddingVersionStore>();
        var logger = new FakeLogger();
        var sut = MakeStorageSut(versionStore, MakeEmbedderWithMetadata(metadata: null), logger: logger);

        await sut.HandleAsync(MakeContextWithEmbeddedChunk("doc-1"), ct, NeverCalledNext);
        await sut.HandleAsync(MakeContextWithEmbeddedChunk("doc-2"), ct, NeverCalledNext);

        await versionStore.DidNotReceiveWithAnyArgs().SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Single(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("identity is unresolvable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StorageBehavior_StampFailure_IngestionStillSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var versionStore = Substitute.For<IEmbeddingVersionStore>();
        versionStore.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("stamp boom")));
        var logger = new FakeLogger();
        var embedder = MakeEmbedderWithMetadata(new EmbeddingGeneratorMetadata("openai", defaultModelId: "m1"));
        var sut = MakeStorageSut(versionStore, embedder, logger: logger);
        var ctx = MakeContextWithEmbeddedChunk();

        var result = await sut.HandleAsync(ctx, ct, NeverCalledNext);

        Assert.Equal("doc-1", result.DocumentId);
        Assert.Equal(1, result.ChunksStored);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("Failed to stamp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StorageBehavior_ZeroChunks_DoesNotStamp()
    {
        var ct = TestContext.Current.CancellationToken;
        var versionStore = Substitute.For<IEmbeddingVersionStore>();
        var embedder = MakeEmbedderWithMetadata(new EmbeddingGeneratorMetadata("openai", defaultModelId: "m1"));
        var sut = MakeStorageSut(versionStore, embedder);
        var ctx = MakeContext();

        await sut.HandleAsync(ctx, ct, NeverCalledNext);

        await versionStore.DidNotReceiveWithAnyArgs().SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
