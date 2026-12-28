using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>Rebuilds the corpus-level RAPTOR tree on demand, over every stored leaf.</summary>
/// <remarks>
/// <para>
/// Ingestion debounces tree building on corpus growth
/// (<see cref="RaptorOptions.CorpusGrowthThreshold"/>), which keeps the ingest cheap and leaves the
/// tree up to that fraction stale. This type is the other half of that trade: the way to say "make
/// it current now" — after a bulk load, before measuring, or on a schedule.
/// </para>
/// <para>
/// <b>The old tree is replaced wholesale.</b> Clustering is not stable across runs and may return
/// fewer summaries than last time, so the surplus has to go or it would remain as orphans that
/// retrieval could still return. On a store that supports
/// <see cref="IVectorStore.SupportsDeleteFromChunkIndex"/> the new tree is written first and the
/// surplus trimmed after, so a failed write leaves the old tree searchable (#1211); on any other
/// store the old tree is deleted first. Either touches only
/// <see cref="RaptorCorpusDocumentId.Value"/>.
/// </para>
/// <para>
/// <b>Sparse vectors too (#1229).</b> Given an <see cref="ISparseEmbeddingGenerator"/> and a store
/// that is <see cref="ISparseSearchable"/>, the rebuild writes the new summaries' sparse vectors
/// after their dense ones, as ingestion does. Without them a rebuilt tree had no sparse presence,
/// because the replacement clears the previous tree's sparse vectors (#1215) or a dense write drops
/// them (#1230). Degraded, not broken: a failed sparse model call or sparse write is logged and the
/// dense tree stands. A deliberate refusal, <see cref="CallRefusedException"/>, fails the rebuild
/// before anything is written (#938).
/// </para>
/// <para>
/// Not safe to run concurrently with itself against one store: two rebuilds would interleave a
/// delete with the other's write. Callers scheduling this should serialise it.
/// </para>
/// </remarks>
public sealed partial class RaptorTreeRebuilder
{
    private readonly RaptorIngestionBehavior behavior;
    private readonly IVectorStore vectorStore;
    private readonly IBm25Index bm25Index;
    private readonly ISparseEmbeddingGenerator? sparseGenerator;
    private readonly ILogger logger;

    /// <summary>Creates a rebuilder that writes dense vectors and BM25 postings only.</summary>
    /// <param name="behavior">The tree-building implementation, shared with the ingestion path.</param>
    /// <param name="vectorStore">Where the summary chunks are written.</param>
    /// <param name="bm25Index">Where the summaries' postings are written.</param>
    public RaptorTreeRebuilder(RaptorIngestionBehavior behavior, IVectorStore vectorStore, IBm25Index bm25Index)
        : this(behavior, vectorStore, bm25Index, sparseGenerator: null, logger: null)
    {
    }

    /// <summary>Creates a rebuilder that also writes the summaries' sparse vectors.</summary>
    /// <param name="behavior">The tree-building implementation, shared with the ingestion path.</param>
    /// <param name="vectorStore">Where the summary chunks are written.</param>
    /// <param name="bm25Index">Where the summaries' postings are written.</param>
    /// <param name="sparseGenerator">
    /// Generates the summaries' sparse vectors; <see langword="null"/>, or a store that is not
    /// <see cref="ISparseSearchable"/>, writes none.
    /// </param>
    /// <param name="logger">Logs a sparse failure; <see langword="null"/> logs nothing.</param>
    public RaptorTreeRebuilder(
        RaptorIngestionBehavior behavior,
        IVectorStore vectorStore,
        IBm25Index bm25Index,
        ISparseEmbeddingGenerator? sparseGenerator,
        ILogger<RaptorTreeRebuilder>? logger)
    {
        ArgumentNullException.ThrowIfNull(behavior);
        ArgumentNullException.ThrowIfNull(vectorStore);
        ArgumentNullException.ThrowIfNull(bm25Index);
        this.behavior = behavior;
        this.vectorStore = vectorStore;
        this.bm25Index = bm25Index;
        this.sparseGenerator = sparseGenerator;
        this.logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// The model stamped on the tree's copy in the vector store (#1104). <c>UseRaptor</c> sets it; a
    /// rebuilder made with a constructor stamps nothing.
    /// </summary>
    internal ActiveEmbeddingModel? StampModel { get; init; }

    /// <summary>Rebuilds the tree over every stored leaf and replaces the stored summaries.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>
    /// How many summaries the rebuild stored; zero when the corpus holds fewer than two leaves, or
    /// when a newer tree was stored while the rebuild ran.
    /// </returns>
    public async Task<int> RebuildAsync(CancellationToken cancellationToken = default)
    {
        // An uncapped call scope, or the caller's, so UseCallBudgets with Strict lets this through (#1106).
        using var budget = LlmCallScope.BeginUncapped();
        var ctx = new IngestionContext
        {
            Stream = Stream.Null,
            Metadata = new DocumentMetadata
            {
                DocumentId = new DocumentId(RaptorCorpusDocumentId.Value),
                FileName = RaptorCorpusDocumentId.Value,
            },
        };

        var build = await behavior.BuildCorpusTreeNowAsync(ctx, cancellationToken).ConfigureAwait(false);
        var count = build.Count;
        if (count == 0)
        {
            // Nothing to store, and nothing that a later ingest could build either.
            behavior.CommitCorpusTreeBuild(build);
            return 0;
        }

        // Generated before anything is written, so a refusal leaves the standing tree as it is.
        var sparseVectors = await GenerateSparseAsync(ctx.EmbeddedChunks, cancellationToken).ConfigureAwait(false);

        return await StoreAsync(ctx.EmbeddedChunks, build, sparseVectors, cancellationToken).ConfigureAwait(false)
            ? count
            : 0;
    }

    /// <summary>
    /// Writes the tree, its BM25 postings and its sparse vectors under the corpus tree's lock, unless
    /// a newer tree was stored while this one was built.
    /// </summary>
    /// <returns>Whether the tree was written.</returns>
    private async Task<bool> StoreAsync(
        List<EmbeddedChunk> summaries, RaptorIngestionBehavior.CorpusTreeBuild build, List<SparseVector>? sparseVectors,
        CancellationToken cancellationToken)
    {
        // Held across every write, so an ingest-time corpus build stores its tree before or after
        // all of them, never between (#1243).
        using var held = await DocumentLocks.Shared
            .AcquireAsync(RaptorCorpusDocumentId.Value, cancellationToken).ConfigureAwait(false);
        if (behavior.IsCorpusTreeBuildSuperseded(build))
        {
            LogRebuildSuperseded(logger);
            return false;
        }

        // BM25 below keeps the summaries without the stamp, as ingestion does.
        var stamped = EmbeddingModelStamp.Apply(summaries, StampModel?.Id);
        await DocumentReplacement
            .StoreReplacingAsync(vectorStore, stamped, [RaptorCorpusDocumentId.Value], cancellationToken)
            .ConfigureAwait(false);

        // The baseline moves only now that the tree is stored, so a rebuild that failed or was
        // refused before this point leaves ingestion debouncing from the last stored tree.
        behavior.CommitCorpusTreeBuild(build);

        // BM25 too, which this used to skip entirely (#487). Without it a rebuild left the two
        // stores disagreeing: the vector store held the new tree while BM25 held whatever the
        // ingest path last wrote, so the rebuilt summaries were invisible to keyword and hybrid
        // search and the stale ones were still returned. Remove-then-add because clustering is not
        // stable across runs, so a shorter tree must not leave the surplus behind. It runs only
        // after the vector store accepted the new tree, and before the sparse write, whose
        // cancellation would otherwise leave BM25 on the old tree.
        bm25Index.Remove(RaptorCorpusDocumentId.Value);
        foreach (ref readonly var embedded in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(summaries))
        {
            bm25Index.Add(embedded.Chunk);
        }

        // After the dense write, which cleared or dropped the previous tree's sparse vectors.
        if (sparseVectors is not null)
        {
            await StoreSparseAsync(stamped, sparseVectors, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Generates the summaries' sparse vectors, or returns <see langword="null"/> when there is no
    /// generator, the store holds no sparse vectors, or generation failed.
    /// </summary>
    private async Task<List<SparseVector>?> GenerateSparseAsync(
        List<EmbeddedChunk> chunks, CancellationToken cancellationToken)
    {
        if (sparseGenerator is null || vectorStore is not ISparseSearchable)
        {
            return null;
        }

        try
        {
            var vectors = new List<SparseVector>(chunks.Count);
            foreach (var chunk in chunks)
            {
                vectors.Add(await sparseGenerator.GenerateAsync(chunk.Chunk.Text, cancellationToken).ConfigureAwait(false));
            }

            return vectors;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CallRefusedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogSparseGenerationFailed(logger, ex);
            return null;
        }
    }

    /// <summary>Writes the summaries' sparse vectors; a failure is logged and the dense tree stands.</summary>
    private async Task StoreSparseAsync(
        IReadOnlyList<EmbeddedChunk> chunks, List<SparseVector> sparseVectors, CancellationToken cancellationToken)
    {
        try
        {
            var items = new List<(EmbeddedChunk Chunk, SparseVector Sparse)>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
            {
                items.Add((chunks[i], sparseVectors[i]));
            }

            await ((ISparseSearchable)vectorStore).StoreSparseAsync(items, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogSparseStorageFailed(logger, ex);
        }
    }

    [LoggerMessage(
        EventName = "raptor_rebuild_superseded",
        Level = LogLevel.Information,
        Message = "A newer RAPTOR corpus tree was stored while the rebuild ran; the rebuild's older tree is not written")]
    private static partial void LogRebuildSuperseded(ILogger logger);

    [LoggerMessage(
        EventName = "raptor_rebuild_sparse_generation_failed",
        Level = LogLevel.Warning,
        Message = "Generating the rebuilt RAPTOR tree's sparse vectors failed; the tree is stored dense-only")]
    private static partial void LogSparseGenerationFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventName = "raptor_rebuild_sparse_storage_failed",
        Level = LogLevel.Warning,
        Message = "Storing the rebuilt RAPTOR tree's sparse vectors failed; the tree stays searchable dense-only")]
    private static partial void LogSparseStorageFailed(ILogger logger, Exception exception);
}
