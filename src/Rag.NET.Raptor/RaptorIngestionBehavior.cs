using System.Runtime.InteropServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Raptor.Math;
using Rag.NET.Raptor.Store;
using Rag.NET.Telemetry;

namespace Rag.NET.Raptor;

/// <summary>
/// Ingestion behavior that builds a RAPTOR tree of recursive summaries.
/// Position: after EmbeddingBehavior, before StorageBehavior.
/// </summary>
public sealed partial class RaptorIngestionBehavior(
    IChatClient chatClient,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    RaptorOptions options,
    IRaptorLeafStore? leafStore = null) : IIngestionBehavior
{
    /// <summary>
    /// The largest <c>k</c> BIC selection is allowed to search. Was an inline literal in
    /// <see cref="SelectClusterCount"/>; named because the floor below is now compared against it.
    /// </summary>
    /// <remarks>
    /// It cannot simply be raised: <c>GaussianMixtureModel.SelectK</c> fits every <c>k</c> from 1 to
    /// this value, so the sweep's cost is linear in it and each fit is EM over the whole level. At
    /// corpus scale a value large enough to bound cluster size would be orders of magnitude more
    /// work than the single fit the derived path uses instead (#345).
    /// </remarks>
    private const int BicMaxK = 10;

    private readonly Lock _buildGate = new();

    /// <summary>The leaf count of the last tree that was stored; -1 before any.</summary>
    private int _leavesAtLastBuild = -1;

    /// <summary>
    /// Builds claimed and not yet stored or handed back, by claim id, each with the leaf count it
    /// claimed at. The threshold reads the highest of these and the stored baseline, so a concurrent
    /// ingest does not start a second build, while a claim handed back only leaves this set and
    /// never rewrites the stored baseline.
    /// </summary>
    private readonly Dictionary<long, int> _pendingClaims = [];
    private long _lastClaimId;

    /// <summary>
    /// The stamp of the build behind <see cref="_leavesAtLastBuild"/>. Claims and rebuilds take
    /// stamps from <see cref="_lastClaimId"/> and read the leaves under <see cref="_snapshotGate"/>,
    /// so a higher stamp read a later snapshot, and a stored tree with a lower stamp than this one,
    /// finishing late, does not lower the baseline.
    /// </summary>
    private long _committedStamp;

    /// <summary>
    /// The stamp of the last build that stored a tree. A build that stored nothing, under two
    /// leaves or with no summaries, moves the baseline but not this, so it never supersedes a tree
    /// (#1243).
    /// </summary>
    private long _storedTreeStamp;

    /// <summary>
    /// Held while a build takes its stamp and reads the leaves, so stamps follow the order of the
    /// leaf snapshots: a higher stamp always read the leaves later (#1243).
    /// </summary>
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
    private readonly EmbeddingPurposeOptions? _embeddingPurpose;
    private readonly IChunkSanitiser[] _sanitisers = [];
    private readonly ILogger _logger = NullLogger.Instance;

    /// <summary>
    /// The model named on each leaf (#1104). <c>UseRaptor</c> sets it; a behaviour made with a
    /// constructor stores leaves without a model.
    /// </summary>
    internal ActiveEmbeddingModel? StampModel { get; init; }

    /// <summary>
    /// Creates the behaviour with the embedding purpose hook (#888). Cluster summaries are stored
    /// and searched, so they embed as <see cref="EmbeddingPurpose.Document"/>, also through
    /// <see cref="RaptorOptions.SummaryEmbedder"/> when one is set: its vectors share the store with
    /// the main embedder's and are searched by its query vectors.
    /// </summary>
    /// <param name="chatClient">Writes the cluster summaries.</param>
    /// <param name="embedder">Embeds the summaries unless <see cref="RaptorOptions.SummaryEmbedder"/> is set.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="options">The RAPTOR settings.</param>
    /// <param name="leafStore">Holds the leaves of a corpus-scope tree, if any.</param>
    public RaptorIngestionBehavior(
        IChatClient chatClient,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        RaptorOptions options,
        IRaptorLeafStore? leafStore)
        : this(chatClient, embedder, options, leafStore)
    {
        _embeddingPurpose = embeddingPurpose;
    }

    /// <summary>
    /// Creates the behaviour with the sanitisers its summaries pass through and a logger for
    /// skipped trees (#1103). Summaries are model-written text added after
    /// <c>ChunkSanitiserBehavior</c> has run, so nothing else sanitises them.
    /// </summary>
    /// <param name="chatClient">Writes the cluster summaries.</param>
    /// <param name="embedder">Embeds the summaries unless <see cref="RaptorOptions.SummaryEmbedder"/> is set.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="options">The RAPTOR settings.</param>
    /// <param name="leafStore">Holds the leaves of a corpus-scope tree, if any.</param>
    /// <param name="sanitisers">Run over each summary, in order, before it is embedded.</param>
    /// <param name="logger">Receives the warning for a tree skipped under <see cref="ModelFailureHandling.Skip"/>.</param>
    public RaptorIngestionBehavior(
        IChatClient chatClient,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        RaptorOptions options,
        IRaptorLeafStore? leafStore,
        IEnumerable<IChunkSanitiser> sanitisers,
        ILogger<RaptorIngestionBehavior>? logger)
        : this(chatClient, embedder, embeddingPurpose, options, leafStore)
    {
        ArgumentNullException.ThrowIfNull(sanitisers);
        _sanitisers = [.. sanitisers];
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        if (!options.Enabled)
            return await next(ctx, ct).ConfigureAwait(false);

        if (options.TreeScope == RaptorTreeScope.Corpus)
            return await HandleCorpusScopeAsync(ctx, ct, next).ConfigureAwait(false);

        if (ctx.EmbeddedChunks.Count < options.MinChunksForRaptor)
            return await next(ctx, ct).ConfigureAwait(false);

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.raptor.build");
        activity?.SetRagNetTag("ragnet.document.id", ctx.Metadata.DocumentId.Value);

        var summaryCount = await BuildTreeOrSkipAsync(
            ctx,
            new List<EmbeddedChunk>(ctx.EmbeddedChunks),
            ctx.Metadata.DocumentId,
            firstChunkIndex: NextChunkIndexAfter(ctx.EmbeddedChunks),
            activity,
            ct).ConfigureAwait(false);

        if (summaryCount is not null)
            activity?.SetRagNetTag("ragnet.raptor.summary.count", summaryCount);

        // A skipped tree, or one that ended without a summary because one cluster took every leaf,
        // leaves the leaves as the document's only chunks, so they are stored whatever
        // StoreLeafChunks says: dropping them too would store nothing at all.
        if (summaryCount > 0 && !options.StoreLeafChunks)
        {
            var summaries = ctx.EmbeddedChunks
                .Where(c => c.Chunk.Metadata.ContainsKey("raptor_level"))
                .ToList();
            ctx.EmbeddedChunks.Clear();
            ctx.EmbeddedChunks.AddRange(summaries);
        }

        return await next(ctx, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Decides whether the corpus has grown enough since the last build to justify another.
    /// </summary>
    /// <remarks>
    /// Mirrors <c>CommunityDetectionBehavior.ShouldDetect</c> deliberately — including the lock and
    /// the -1 sentinel for "no build has run yet" — so that a reader of one recognises the other.
    /// Always true for the first build and whenever the threshold is zero or lower, so a rebuild on
    /// every ingest is available by configuration rather than only by forking.
    /// </remarks>
    /// <para>
    /// A true result claims the build: the claim counts toward the threshold at once, so a
    /// concurrent ingest does not start a second build of the same corpus. A build that then fails
    /// or is skipped hands the claim back with <see cref="ReleaseBuildClaim"/>, so the next ingest
    /// measures from the last stored tree instead of waiting for the corpus to grow past the
    /// threshold (#1103). An ingest that stores its tree keeps the claim with
    /// <see cref="KeepBuildClaim"/>.
    /// </para>
    /// <param name="leafCount">Leaves currently in the leaf store.</param>
    /// <param name="claim">The claim, for <see cref="ReleaseBuildClaim"/>.</param>
    /// <returns>Whether to build the corpus tree for this ingest.</returns>
    private bool TryClaimBuild(int leafCount, out BuildClaim claim)
    {
        lock (_buildGate)
        {
            claim = default;
            var baseline = _leavesAtLastBuild;
            foreach (var pending in _pendingClaims.Values)
                baseline = System.Math.Max(baseline, pending);

            if (baseline >= 0
                && options.CorpusGrowthThreshold > 0
                && leafCount < baseline * (1 + options.CorpusGrowthThreshold))
            {
                return false;
            }

            claim = new BuildClaim(++_lastClaimId, leafCount);
            _pendingClaims.Add(claim.Id, leafCount);
            return true;
        }
    }

    /// <summary>Hands back a claim from <see cref="TryClaimBuild"/> whose build did not complete.</summary>
    /// <remarks>
    /// The claim only leaves the pending set; the stored baseline stays. So claims handed back in
    /// any order leave the baseline of the last stored tree, and a rebuild that stored a tree
    /// meanwhile keeps its baseline.
    /// </remarks>
    /// <param name="claim">The claim to hand back.</param>
    private void ReleaseBuildClaim(in BuildClaim claim)
    {
        lock (_buildGate)
        {
            _pendingClaims.Remove(claim.Id);
        }
    }

    /// <summary>Keeps a claim whose tree was stored: its leaf count becomes the stored baseline.</summary>
    /// <remarks>
    /// Only when no newer build stored its tree first: one that claimed or started after this claim
    /// clustered at least as many leaves, so its baseline stands.
    /// </remarks>
    /// <param name="claim">The claim whose ingest completed.</param>
    private void KeepBuildClaim(in BuildClaim claim)
    {
        lock (_buildGate)
        {
            if (_pendingClaims.Remove(claim.Id))
                Commit(claim.LeafCount, claim.Id, claim.StoresTree);
        }
    }

    /// <summary>Moves the stored baseline, unless a newer build already moved it. Under the lock.</summary>
    /// <param name="leafCount">The leaves the stored tree was built over.</param>
    /// <param name="stamp">The build's stamp.</param>
    /// <param name="storedTree">Whether the build stored a tree, rather than only moving the baseline.</param>
    private void Commit(int leafCount, long stamp, bool storedTree)
    {
        if (stamp > _committedStamp)
        {
            _leavesAtLastBuild = leafCount;
            _committedStamp = stamp;
        }

        if (storedTree && stamp > _storedTreeStamp)
            _storedTreeStamp = stamp;
    }

    /// <summary>
    /// Clusters every stored leaf and appends the resulting summaries to <paramref name="ctx"/>,
    /// regardless of the growth threshold.
    /// </summary>
    /// <remarks>
    /// The entry point <c>RaptorTreeRebuilder</c> uses. Deliberately the same code path as
    /// ingestion: a rebuild that clustered its own way would be a second implementation of the
    /// thing under measurement, free to drift from the one that runs during ingest. The growth
    /// baseline is not moved here: the caller moves it with <see cref="CommitCorpusTreeBuild"/>
    /// once the tree is stored, so a rebuild that stores nothing leaves ingestion debouncing from
    /// the last tree that was actually stored.
    /// </remarks>
    /// <param name="ctx">Receives the summary chunks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// How many summaries the build produced, zero when the store holds fewer than two leaves, and
    /// how many leaves it clustered.
    /// </returns>
    internal async Task<CorpusTreeBuild> BuildCorpusTreeNowAsync(IngestionContext ctx, CancellationToken ct)
    {
        if (leafStore is null)
            throw new InvalidOperationException("Corpus tree building requires an IRaptorLeafStore.");

        long stamp;
        IReadOnlyList<RaptorLeaf> leaves;
        await _snapshotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_buildGate)
            {
                stamp = ++_lastClaimId;
            }

            leaves = await leafStore.GetAllLeavesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ = _snapshotGate.Release();
        }

        if (leaves.Count < 2)
            return new CorpusTreeBuild(0, leaves.Count, stamp);

        // Always propagates, whatever OnModelFailure says: the caller asked for this tree.
        var count = await BuildTreeAsync(
            ctx,
            ToEmbeddedChunks(leaves),
            new DocumentId(RaptorCorpusDocumentId.Value),
            firstChunkIndex: 0,
            activity: null,
            ct).ConfigureAwait(false);

        return new CorpusTreeBuild(count, leaves.Count, stamp);
    }

    /// <summary>
    /// Resets the growth baseline to a stored tree's leaf count, unless a newer build stored its
    /// tree first.
    /// </summary>
    /// <param name="build">What <see cref="BuildCorpusTreeNowAsync"/> built.</param>
    internal void CommitCorpusTreeBuild(in CorpusTreeBuild build)
    {
        lock (_buildGate)
        {
            Commit(build.LeafCount, build.Stamp, storedTree: build.Count > 0);
        }
    }

    /// <summary>
    /// Runs <see cref="BuildTreeAsync"/>, and under <see cref="ModelFailureHandling.Skip"/> turns a
    /// <see cref="ModelCallException"/> into a logged, skipped tree.
    /// </summary>
    /// <remarks>
    /// Nothing needs undoing on a skip: <see cref="BuildTreeAsync"/> appends its summaries to
    /// <paramref name="ctx"/> only after the whole tree is built, so a failure part-way through
    /// leaves the context as it was.
    /// </remarks>
    /// <returns>How many summaries were appended, or <see langword="null"/> when the tree was skipped.</returns>
    private async Task<int?> BuildTreeOrSkipAsync(
        IngestionContext ctx, List<EmbeddedChunk> seed, DocumentId summaryDocumentId,
        int firstChunkIndex, System.Diagnostics.Activity? activity, CancellationToken ct)
    {
        try
        {
            return await BuildTreeAsync(ctx, seed, summaryDocumentId, firstChunkIndex, activity, ct).ConfigureAwait(false);
        }
        // A spent per-operation call budget skips the tree as a model failure does (#1106): the
        // refusal allows degradation. Any other refusal still propagates.
        catch (Exception ex) when (options.OnModelFailure == ModelFailureHandling.Skip
            && ex is ModelCallException or CallRefusedException { AllowsDegradation: true })
        {
            activity?.SetRagNetTag("ragnet.raptor.skipped", true);
            LogTreeSkipped(_logger, summaryDocumentId.Value, ctx.Metadata.DocumentId.Value, ex);
            return null;
        }
    }

    /// <summary>The first chunk index above every chunk in <paramref name="chunks"/>.</summary>
    /// <remarks>
    /// Not <c>chunks.Count</c>: that assumed the leaves are numbered exactly 0..n-1, and a chunker
    /// whose indices start higher or have gaps gave a summary a leaf's
    /// <c>(DocumentId, ChunkIndex)</c>, so a store keyed that way overwrote the leaf (#1103).
    /// </remarks>
    /// <param name="chunks">The document's leaf chunks.</param>
    /// <returns>One past the highest chunk index, or 0 when there are no chunks.</returns>
    private static int NextChunkIndexAfter(List<EmbeddedChunk> chunks)
    {
        var next = 0;
        foreach (ref readonly var chunk in CollectionsMarshal.AsSpan(chunks))
            next = System.Math.Max(next, chunk.Chunk.ChunkIndex + 1);
        return next;
    }

    /// <summary>
    /// Runs the level loop over <paramref name="seed"/> and appends every summary produced to
    /// <paramref name="ctx"/>. Shared by the per-document and corpus paths so the two cannot drift.
    /// </summary>
    /// <param name="ctx">Receives the summaries.</param>
    /// <param name="seed">The level-0 chunks to cluster.</param>
    /// <param name="summaryDocumentId">
    /// The document id every summary is filed under. The per-document path passes the ingesting
    /// document's id; the corpus path passes <see cref="RaptorCorpusDocumentId.Value"/>. Explicit
    /// rather than read from <paramref name="ctx"/>, because a corpus summary filed under whichever
    /// document happened to trigger the build is a corpus-level summary attributed to one arbitrary
    /// article — the defect <c>GraphProjectionRebuilder</c>'s remarks describe.
    /// </param>
    /// <param name="firstChunkIndex">The index the first summary takes; it counts up from there across every level (#332).</param>
    /// <param name="activity">
    /// The caller's <c>ragnet.raptor.build</c> span, tagged with the depth reached once the loop
    /// ends. The per-document path and the ingest-triggered corpus build both open one; only
    /// <see cref="BuildCorpusTreeNowAsync"/> — <see cref="RaptorTreeRebuilder"/>'s on-demand path —
    /// still passes null, so <c>raptor.tree.depth</c> is not tagged for an explicit rebuild.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many summaries were appended.</returns>
    private async Task<int> BuildTreeAsync(
        IngestionContext ctx, List<EmbeddedChunk> seed, DocumentId summaryDocumentId,
        int firstChunkIndex, System.Diagnostics.Activity? activity, CancellationToken ct)
    {
        var currentLevel = seed;
        var allSummaries = new List<EmbeddedChunk>();
        var level = 0;
        // Tracked separately from level: level counts the attempt about to run (it labels
        // BuildLevelAsync's telemetry and each summary's raptor_level), but an attempt that
        // returns null produced no summaries at that level number, so it must not count toward
        // the depth the tree actually reached.
        var depthReached = 0;
        // Summary indices continue past the seed and keep counting across levels. They must not
        // restart per level: ctx.EmbeddedChunks is not appended to until after this loop, so a
        // per-level index made level 2's first summary collide with level 1's (#332).
        var nextChunkIndex = firstChunkIndex;

        while (currentLevel.Count > 1 && (options.MaxTreeDepth is null || level < options.MaxTreeDepth))
        {
            ct.ThrowIfCancellationRequested();

            level++;
            var summaryChunks = await BuildLevelAsync(currentLevel, summaryDocumentId, level, nextChunkIndex, ct).ConfigureAwait(false);
            if (summaryChunks is null)
                break;

            depthReached = level;
            nextChunkIndex += summaryChunks.Count;
            allSummaries.AddRange(summaryChunks);
            currentLevel = summaryChunks;
        }

        activity?.SetRagNetTag("ragnet.raptor.tree.depth", depthReached);
        ctx.EmbeddedChunks.AddRange(allSummaries);
        return allSummaries.Count;
    }

    /// <summary>
    /// The corpus-scope path: persist this document's leaves, and rebuild the whole tree when the
    /// corpus has grown enough to be worth it.
    /// </summary>
    /// <remarks>
    /// Extracted from <c>HandleAsync</c> rather than inlined, so the two scopes read as the two
    /// separate paths they are.
    /// </remarks>
    /// <returns>
    /// The build claim when a build completed, for <see cref="HandleCorpusScopeAsync"/> to hand
    /// back if storage then fails; <see langword="null"/> when no claim is held.
    /// </returns>
    private async Task<BuildClaim?> BuildCorpusScopeAsync(IngestionContext ctx, CancellationToken ct)
    {

            await PersistLeavesAsync(ctx, ct).ConfigureAwait(false);

            var leafCount = await leafStore!.CountAsync(ct).ConfigureAwait(false);
            var (claimed, claim, leaves) = await ClaimAndReadLeavesAsync(leafCount, ct).ConfigureAwait(false);
            if (!claimed)
                return null;

            var built = false;
            try
            {
                if (leaves.Count > 1)
                {
                    using var corpusActivity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.raptor.build");
                    corpusActivity?.SetRagNetTag("ragnet.document.id", RaptorCorpusDocumentId.Value);

                    var corpusSummaryCount = await BuildTreeOrSkipAsync(
                        ctx,
                        ToEmbeddedChunks(leaves),
                        new DocumentId(RaptorCorpusDocumentId.Value),
                        firstChunkIndex: 0,
                        corpusActivity,
                        ct).ConfigureAwait(false);

                    // Skipped: the document is stored without a tree, the standing tree stays, and
                    // the finally below hands the claim back so the next ingest retries.
                    if (corpusSummaryCount is null)
                        return null;

                    // The tree just appended to ctx.EmbeddedChunks belongs to the corpus id, not to
                    // the article being ingested, so StorageBehavior would never purge the PREVIOUS
                    // tree's BM25 postings and each rebuild would append another full copy (#336).
                    // Registered only when a tree was actually produced: asking for a purge of
                    // chunks this ingest does not then re-add would delete the standing tree's
                    // postings and put nothing back.
                    if (corpusSummaryCount > 0)
                    {
                        ctx.AdditionalAppendOnlyPurgeIds.Add(RaptorCorpusDocumentId.Value);
                        claim = claim with { StoresTree = true };
                    }

                    corpusActivity?.SetRagNetTag("ragnet.raptor.summary.count", corpusSummaryCount);
                }

                built = true;
                return claim;
            }
            finally
            {
                if (!built)
                    ReleaseBuildClaim(claim);
            }
    }

    /// <summary>
    /// Claims a build and reads the leaves it clusters, both under the snapshot gate, so the claim's
    /// stamp orders this snapshot among the others.
    /// </summary>
    /// <param name="leafCount">Leaves currently in the leaf store.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether a build was claimed, the claim, and the leaves; no leaves when not claimed.</returns>
    private async Task<(bool Claimed, BuildClaim Claim, IReadOnlyList<RaptorLeaf> Leaves)> ClaimAndReadLeavesAsync(
        int leafCount, CancellationToken ct)
    {
        await _snapshotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!TryClaimBuild(leafCount, out var claim))
                return (false, claim, []);

            try
            {
                return (true, claim, await leafStore!.GetAllLeavesAsync(ct).ConfigureAwait(false));
            }
            catch
            {
                ReleaseBuildClaim(claim);
                throw;
            }
        }
        finally
        {
            _ = _snapshotGate.Release();
        }
    }

    /// <summary>
    /// The corpus-scope path, with the build claim handed back when the rest of the pipeline fails.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tree is not stored until <c>StorageBehavior</c> runs, and storage replaces the standing
    /// tree. A failure there loses the tree although the build succeeded, so the claim is kept only
    /// once the pipeline has completed; otherwise the next ingest builds it again (#1103).
    /// </para>
    /// <para>
    /// <b>Under the corpus tree's lock (#1243).</b> An ingest that built a tree stores it holding
    /// the <c>DocumentLocks.Shared</c> entry for <see cref="RaptorCorpusDocumentId.Value"/>, which
    /// <see cref="RaptorTreeRebuilder"/> holds across its writes, so the two never interleave. The
    /// build ran before the lock, so a rebuild or another ingest that read the leaves later may have
    /// stored a newer tree meanwhile; then this tree is dropped and only the document is stored.
    /// Stamps follow the leaf reads, and only a build that stored a tree supersedes one. The lock
    /// is taken after the ingested document's own lock, and nothing takes them the other way round,
    /// so a document under the corpus tree's own id is refused. Ordering stops at the process.
    /// </para>
    /// </remarks>
    private async ValueTask<IngestionResult> HandleCorpusScopeAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        // The corpus tree's own id: the pipeline already holds its lock for this document, so taking
        // it again below would wait forever, and storing would replace the corpus tree.
        if (string.Equals(ctx.Metadata.DocumentId.Value, RaptorCorpusDocumentId.Value, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The document id '{RaptorCorpusDocumentId.Value}' is reserved for the RAPTOR corpus tree. "
                + "Ingest the document under another id.",
                nameof(ctx));
        }

        var claim = await BuildCorpusScopeAsync(ctx, ct).ConfigureAwait(false);
        if (claim is null)
            return await next(ctx, ct).ConfigureAwait(false);

        var stored = false;
        try
        {
            using var corpusHeld = await DocumentLocks.Shared
                .AcquireAsync(RaptorCorpusDocumentId.Value, ct).ConfigureAwait(false);
            if (IsSuperseded(claim.Value.Id))
            {
                DropCorpusTree(ctx);
                ReleaseBuildClaim(claim.Value);
                claim = null;
                LogIngestTreeSuperseded(_logger, ctx.Metadata.DocumentId.Value);
            }

            var result = await next(ctx, ct).ConfigureAwait(false);
            stored = true;
            if (claim is { } kept)
                KeepBuildClaim(kept);

            return result;
        }
        finally
        {
            if (!stored && claim is { } held)
                ReleaseBuildClaim(held);
        }
    }

    /// <summary>Whether a tree with a higher stamp than <paramref name="stamp"/> is already stored.</summary>
    /// <param name="stamp">A claim's or a rebuild's stamp.</param>
    private bool IsSuperseded(long stamp)
    {
        lock (_buildGate)
        {
            return stamp < _storedTreeStamp;
        }
    }

    /// <summary>
    /// Whether a newer tree was stored while <paramref name="build"/> ran, so storing it would put
    /// older summaries back. Read under the corpus tree's lock.
    /// </summary>
    /// <param name="build">What <see cref="BuildCorpusTreeNowAsync"/> built.</param>
    internal bool IsCorpusTreeBuildSuperseded(in CorpusTreeBuild build) => IsSuperseded(build.Stamp);

    /// <summary>Removes the corpus tree this ingest built from what it is about to store.</summary>
    /// <param name="ctx">The ingest, whose own document's chunks stay.</param>
    private static void DropCorpusTree(IngestionContext ctx)
    {
        _ = ctx.EmbeddedChunks.RemoveAll(static c =>
            string.Equals(c.Chunk.DocumentId.Value, RaptorCorpusDocumentId.Value, StringComparison.Ordinal));
        _ = ctx.AdditionalAppendOnlyPurgeIds.Remove(RaptorCorpusDocumentId.Value);
    }

    /// <summary>Maps stored leaves back to the embedded-chunk shape clustering runs on.</summary>
    /// <remarks>
    /// Keeps each leaf's own document id and chunk index — clustering only reads the vectors, and a
    /// leaf's identity should not be rewritten just because it is being read back from the store.
    /// </remarks>
    /// <param name="leaves">The leaves to convert.</param>
    /// <returns>One <see cref="EmbeddedChunk"/> per leaf.</returns>
    private static List<EmbeddedChunk> ToEmbeddedChunks(IReadOnlyList<RaptorLeaf> leaves)
    {
        var result = new List<EmbeddedChunk>(leaves.Count);
        foreach (var leaf in leaves)
        {
            result.Add(new EmbeddedChunk
            {
                Chunk = new TextChunk
                {
                    Text = leaf.Text,
                    DocumentId = new DocumentId(leaf.DocumentId),
                    ChunkIndex = leaf.ChunkIndex,
                },
                Embedding = leaf.Embedding,
            });
        }

        return result;
    }

    /// <summary>
    /// Copies this document's leaf chunks into the leaf store, so a later corpus-wide rebuild can
    /// read them back. <c>MinChunksForRaptor</c> is deliberately not applied: it decides whether one
    /// document is worth a tree of its own, and under corpus scope a short document still
    /// contributes its chunks to the corpus.
    /// </summary>
    private async Task PersistLeavesAsync(IngestionContext ctx, CancellationToken ct)
    {
        if (leafStore is null)
        {
            throw new InvalidOperationException(
                "RaptorOptions.TreeScope is Corpus but no IRaptorLeafStore is registered. " +
                "Register one with UseRaptor(..., leafStorePath: \"...\"), or set TreeScope to PerDocument.");
        }

        // Replaces the document's previous leaves, also when this version has none: a shorter
        // version would otherwise leave its predecessor's tail to be clustered into the next tree
        // under no document id (#338). Done here, by the writer, because StorageBehavior runs
        // after this and used to clear the leaf store there, deleting what was just written (#1103).
        await leafStore.RemoveDocumentAsync(ctx.Metadata.DocumentId.Value, ct).ConfigureAwait(false);

        if (ctx.EmbeddedChunks.Count == 0)
            return;

        var leaves = BuildLeaves(ctx.EmbeddedChunks, StampModel?.Id);
        await leafStore.AddLeavesAsync(leaves, ct).ConfigureAwait(false);
    }

    // Split out of PersistLeavesAsync (rather than iterating ctx.EmbeddedChunks with
    // CollectionsMarshal.AsSpan inline) because that method is async: a Span<T> local is not
    // allowed to be live across an await point, and the analyzer flags one even when the actual
    // await happens after the span goes out of scope. Kept synchronous, so the span is safe here.
    private static List<RaptorLeaf> BuildLeaves(List<EmbeddedChunk> chunks, string? modelId)
    {
        var span = CollectionsMarshal.AsSpan(chunks);
        var leaves = new List<RaptorLeaf>(span.Length);
        foreach (ref readonly var chunk in span)
        {
            leaves.Add(new RaptorLeaf(
                chunk.Chunk.DocumentId.Value,
                chunk.Chunk.ChunkIndex,
                chunk.Chunk.Text,
                chunk.Embedding.ToArray())
            {
                EmbeddingModel = modelId,
            });
        }

        return leaves;
    }

    private async Task<List<EmbeddedChunk>?> BuildLevelAsync(
        List<EmbeddedChunk> currentLevel, DocumentId summaryDocumentId, int level, int baseChunkIndex, CancellationToken ct)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.raptor.summarize");
        activity?.SetRagNetTag("ragnet.raptor.tree.level", level);
        activity?.SetRagNetTag("ragnet.raptor.chunk.count", currentLevel.Count);

        var embeddings = ExtractEmbeddings(currentLevel);

        var targetDims = System.Math.Min(options.ReducedDimensionality, embeddings[0].Length);
        var reduced = embeddings[0].Length > targetDims
            ? Umap.Fit(embeddings, targetDims)
            : embeddings;

        var k = SelectClusterCount(reduced, currentLevel.Count, activity);
        if (k is null)
            return null;

        var gmm = GaussianMixtureModel.Fit(reduced, k.Value);
        var clusters = GroupByClusters(currentLevel, gmm.Assignments);
        activity?.SetRagNetTag("ragnet.raptor.cluster.count", clusters.Count);
        // The floor (RaptorOptions.TargetClusterSize) bounds the average cluster size, not any
        // individual cluster's — see its remarks. This is how that gap is observed in practice:
        // raptor.cluster.count alone cannot distinguish an even split from one lopsided cluster
        // absorbing most of the level.
        activity?.SetRagNetTag("ragnet.raptor.cluster.max.size", clusters.Max(c => c.Chunks.Count));

        var client = options.SummaryChatClient ?? chatClient;
        var emb = options.SummaryEmbedder ?? embedder;
        var summaryChunks = new List<EmbeddedChunk>();

        for (var i = 0; i < clusters.Count; i++)
        {
            var cluster = clusters[i];
            var summaryChunk = await SummarizeClusterAsync(
                cluster.Chunks, cluster.ClusterId, summaryDocumentId, level, baseChunkIndex + summaryChunks.Count, client, emb, ct)
                .ConfigureAwait(false);
            summaryChunks.Add(summaryChunk);
        }

        return summaryChunks;
    }

    /// <summary>
    /// Picks the cluster count for a level, or reports that the level should not be built at all.
    /// </summary>
    /// <remarks>
    /// Split out of <see cref="BuildLevelAsync"/> (MA0051) rather than only for its own sake: the
    /// two rejection cases below both belong together — one level, one decision — regardless of
    /// which arm of the <c>k</c> assignment produced the candidate.
    /// </remarks>
    /// <param name="reduced">The level's (possibly UMAP-reduced) embeddings, for auto-selected k.</param>
    /// <param name="count">The level's chunk count.</param>
    /// <param name="activity">The level's summarize span, tagged with why a rejection happened.</param>
    /// <returns>The cluster count to fit with, or null when the level should not be built.</returns>
    private int? SelectClusterCount(float[][] reduced, int count, System.Diagnostics.Activity? activity)
    {
        var k = System.Math.Min(ComputeRawClusterCount(reduced, count, activity), count - 1);

        if (k <= 1)
        {
            activity?.SetRagNetTag("ragnet.raptor.cluster.count", 0);
            return null;
        }

        // A level that would produce as many summaries as it consumed cannot terminate the tree
        // loop: the next level clusters the same count into the same count, forever, at one LLM
        // call per cluster per level. Detected here, before any summarisation, so a degenerate
        // level costs nothing. #333 is this exact case — GaussianMixtureModel.SelectK returns
        // k = n for distinct points because a singleton cluster's variance floors to 1e-6 and its
        // log-density then dwarfs the BIC penalty. This guard is deliberately written against the
        // symptom rather than that cause, so a future clustering regression of the same shape is
        // bounded too. It is unreachable twice over today: the Min(k, count - 1) clamp just above
        // keeps every branch's k strictly below count regardless of which one produced it — not
        // only the MaxClusters branch in ComputeRawClusterCount below, which was already clamped
        // to count - 1 on its own — and even without that clamp, GaussianMixtureModel.SelectK's
        // own IsDegenerateFit rejects a k = n fit before returning, so auto-selected k could not
        // reach here either as of #333's fix. Kept anyway, deliberately, as insurance against a
        // future regression in either of those rather than as a check expected to fire.
        if (k >= count)
        {
            activity?.SetRagNetTag("ragnet.raptor.cluster.degenerate", true);
            activity?.SetRagNetTag("ragnet.raptor.cluster.count", 0);
            return null;
        }

        return k;
    }

    /// <summary>
    /// The four-branch decision behind <see cref="SelectClusterCount"/>'s candidate <c>k</c>,
    /// before either rejection check runs. Split out purely for MA0051 — the branching belongs
    /// with the doc comment above, but combined with the two checks the method ran over the
    /// 60-line limit.
    /// </summary>
    /// <param name="reduced">The level's (possibly UMAP-reduced) embeddings, for auto-selected k.</param>
    /// <param name="count">The level's chunk count.</param>
    /// <param name="activity">The level's summarize span, tagged when the floor overrides <see cref="RaptorOptions.MaxClusters"/>.</param>
    /// <returns>The candidate cluster count, not yet clamped to <c>count - 1</c>.</returns>
    private int ComputeRawClusterCount(float[][] reduced, int count, System.Diagnostics.Activity? activity)
    {
        // The smallest k that keeps the level's average cluster size at or under the target —
        // not a per-cluster bound; GMM assignment can still put more than the target into one
        // cluster and less into another (see RaptorOptions.TargetClusterSize's remarks). This is
        // a FLOOR, not a cap: below the target it is 1 and changes nothing, so BIC keeps choosing
        // exactly as it did before this existed.
        var sizeFloor = (int)System.Math.Ceiling(count / (double)options.TargetClusterSize);

        if (options.MaxClusters.HasValue && options.MaxClusters.Value >= sizeFloor)
        {
            // Min(MaxClusters, count) alone caps every level at exactly MaxClusters once the tree
            // has shrunk to that size, and a level whose k equals its own count is what the second
            // check below rejects — so a fixed MaxClusters would build depth 1 and never recurse
            // again, forever, regardless of #333. Min(..., count - 1) forces a strict decrease every
            // level instead, which is what actually guarantees the loop can still terminate (count
            // shrinks by at least one per level) without ever tripping the degenerate check.
            return System.Math.Min(options.MaxClusters.Value, count - 1);
        }

        if (options.MaxClusters.HasValue)
        {
            // The cap cannot be honoured without producing a cluster above the target — an
            // unsendable prompt. The floor is a correctness bound and the cap is a preference,
            // so the floor wins and the span records that it did.
            activity?.SetRagNetTag("ragnet.raptor.cluster.maxclusters.overridden", true);
            return sizeFloor;
        }

        if (sizeFloor < BicMaxK)
        {
            // BIC still chooses; the floor can only raise its answer. Strict: at sizeFloor ==
            // BicMaxK exactly, the 10-fit sweep's result is always discarded by
            // Max(bic, sizeFloor) anyway — sizeFloor == 10 implies count > 900, so
            // SelectK(maxK: Min(count, 10)) <= 10 == sizeFloor, and Max(anything <= 10, 10) is
            // always 10. Deriving k directly there is provably identical and skips the wasted
            // 10-fit sweep.
            return System.Math.Max(
                GaussianMixtureModel.SelectK(reduced, maxK: System.Math.Min(count, BicMaxK)),
                sizeFloor);
        }

        // BIC is unaffordable at this scale — it would fit every k up to sizeFloor. Derive k and
        // fit once.
        return sizeFloor;
    }

    private static float[][] ExtractEmbeddings(List<EmbeddedChunk> chunks)
    {
        var result = new float[chunks.Count][];
        var span = CollectionsMarshal.AsSpan(chunks);
        for (var i = 0; i < span.Length; i++)
            result[i] = span[i].Embedding.ToArray();
        return result;
    }

    private static List<ClusterGroup> GroupByClusters(List<EmbeddedChunk> chunks, int[] assignments)
    {
        var dict = new Dictionary<int, List<EmbeddedChunk>>();
        for (var i = 0; i < assignments.Length; i++)
        {
            var key = assignments[i];
            if (!dict.TryGetValue(key, out var list))
            {
                list = [];
                dict[key] = list;
            }
            list.Add(chunks[i]);
        }

        var result = new List<ClusterGroup>(dict.Count);
        foreach (var (key, value) in dict)
            result.Add(new ClusterGroup(key, value));
        return result;
    }

    /// <summary>Asks the model for a cluster summary, classifying a failure as a model failure.</summary>
    /// <remarks>
    /// Both this and <see cref="EmbedSummaryAsync"/> classify in the order
    /// <see cref="ModelCallException"/> documents (#930). A <see cref="CallRefusedException"/> passes
    /// through: under the benchmark harness the client is a cache opened refuse-on-miss, and #504 had
    /// to revert this wrap because, without the marker, that refusal was relabelled as a failed
    /// model call when no model was called. Only the caller's own cancellation passes through; an
    /// <c>HttpClient</c> timeout is the provider failing.
    /// </remarks>
    private static async Task<string> SummarizeAsync(
        IChatClient client, string prompt, int clusterId, int level, CancellationToken ct)
    {
        try
        {
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, prompt)], cancellationToken: ct).ConfigureAwait(false);
            return response.Text ?? string.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (CallRefusedException) { throw; }
        catch (ModelCallException) { throw; }
        catch (Exception ex)
        {
            throw new ModelCallException(
                $"The model could not summarise RAPTOR cluster {clusterId} at level {level}.", ex);
        }
    }

    /// <summary>Embeds a cluster summary, classifying a failure as a model failure.</summary>
    /// <remarks>
    /// The count check sits inside the wrap on purpose: a generator that answers with no vector
    /// answered wrongly, and indexing the result would otherwise surface as an index error.
    /// </remarks>
    private async Task<GeneratedEmbeddings<Embedding<float>>> EmbedSummaryAsync(
        IEmbeddingGenerator<string, Embedding<float>> emb, string summaryText, int clusterId, int level,
        CancellationToken ct)
    {
        try
        {
            var embeddings = await emb.EmbedAsync([summaryText], EmbeddingPurpose.Document, _embeddingPurpose, ct)
                .ConfigureAwait(false);
            if (embeddings.Count != 1)
            {
                throw new InvalidOperationException(
                    $"Embedding generator returned {embeddings.Count} embeddings for 1 input " +
                    $"(summary of RAPTOR cluster {clusterId} at level {level}).");
            }

            return embeddings;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (CallRefusedException) { throw; }
        catch (ModelCallException) { throw; }
        catch (Exception ex)
        {
            throw new ModelCallException(
                $"The embedding model failed for the summary of RAPTOR cluster {clusterId} at level {level}.", ex);
        }
    }

    private async Task<EmbeddedChunk> SummarizeClusterAsync(
        List<EmbeddedChunk> childChunks, int clusterId, DocumentId summaryDocumentId,
        int level, int chunkIndex, IChatClient client,
        IEmbeddingGenerator<string, Embedding<float>> emb, CancellationToken ct)
    {
        var concatenated = ConcatenateChunkTexts(childChunks);
        var prompt = options.SummaryPrompt.Replace("{chunks}", concatenated, StringComparison.Ordinal);

        var metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
        {
            ["raptor_level"] = level.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["raptor_cluster_id"] = clusterId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["raptor_child_ids"] = BuildChildIds(childChunks),
        };

        var summaryText = await SummarizeAsync(client, prompt, clusterId, level, ct).ConfigureAwait(false);
        summaryText = Sanitise(summaryText, metadata);
        var summaryEmbeddings = await EmbedSummaryAsync(emb, summaryText, clusterId, level, ct).ConfigureAwait(false);

        // A corpus summary belongs to no document whose stamp records the width (#1104).
        if (string.Equals(summaryDocumentId.Value, RaptorCorpusDocumentId.Value, StringComparison.Ordinal))
            metadata[RaptorTreeDimension.Key] = RaptorTreeDimension.Format(summaryEmbeddings[0].Vector.Length);

        return new EmbeddedChunk
        {
            Chunk = new TextChunk
            {
                Text = summaryText,
                DocumentId = summaryDocumentId,
                ChunkIndex = chunkIndex,
                Metadata = metadata,
            },
            Embedding = summaryEmbeddings[0].Vector,
        };
    }

    /// <summary>
    /// Runs a summary through every sanitiser, with the metadata its chunk will carry, before it
    /// is embedded so the vector matches the stored text.
    /// </summary>
    /// <remarks>
    /// The same shape as <c>CommunityDetectionBehavior.SanitiseReport</c>. A sanitiser rewrites; it
    /// has no way to reject a chunk, so a summary is never dropped here (#1103).
    /// </remarks>
    private string Sanitise(string summary, IReadOnlyDictionary<string, MetadataValue> metadata)
    {
        foreach (var sanitiser in _sanitisers)
            summary = sanitiser.Sanitise(summary, metadata);
        return summary;
    }

    [LoggerMessage(
        EventName = "raptor_corpus_tree_superseded",
        Level = LogLevel.Information,
        Message = "A newer RAPTOR corpus tree was stored while the ingest of '{DocumentId}' built one; " +
                  "the older tree is dropped and the document is stored without it")]
    private static partial void LogIngestTreeSuperseded(ILogger logger, string documentId);

    [LoggerMessage(
        EventName = "raptor_tree_skipped",
        Level = LogLevel.Warning,
        Message = "A model call failed while building the RAPTOR tree '{SummaryDocumentId}' during the ingest of " +
                  "'{DocumentId}'; OnModelFailure is Skip, so the tree is skipped and the document is stored without it")]
    private static partial void LogTreeSkipped(ILogger logger, string summaryDocumentId, string documentId, Exception exception);

    private static string ConcatenateChunkTexts(List<EmbeddedChunk> chunks)
    {
        var span = CollectionsMarshal.AsSpan(chunks);
        var parts = new string[span.Length];
        for (var i = 0; i < span.Length; i++)
            parts[i] = span[i].Chunk.Text;
        return string.Join("\n\n---\n\n", parts);
    }

    private static string BuildChildIds(List<EmbeddedChunk> chunks)
    {
        var span = CollectionsMarshal.AsSpan(chunks);
        var ids = new string[span.Length];
        for (var i = 0; i < span.Length; i++)
            ids[i] = span[i].Chunk.ChunkIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return string.Join(",", ids);
    }

    private readonly record struct ClusterGroup(int ClusterId, List<EmbeddedChunk> Chunks);

    /// <summary>A build claim from <see cref="TryClaimBuild"/>.</summary>
    /// <param name="Id">Identifies the claim among the pending ones.</param>
    /// <param name="LeafCount">The leaf count the claim was made at.</param>
    [StructLayout(LayoutKind.Auto)]
    /// <param name="StoresTree">Whether the build produced a tree for the ingest to store.</param>
    private readonly record struct BuildClaim(long Id, int LeafCount, bool StoresTree = false);

    /// <summary>What <see cref="BuildCorpusTreeNowAsync"/> built.</summary>
    /// <param name="Count">How many summaries it appended.</param>
    /// <param name="LeafCount">How many leaves it clustered.</param>
    /// <param name="Stamp">Orders it among builds, for <see cref="CommitCorpusTreeBuild"/>.</param>
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct CorpusTreeBuild(int Count, int LeafCount, long Stamp);
}
