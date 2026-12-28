using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Graph.Algorithms;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;

namespace Rag.NET.GraphRag;

/// <summary>
/// Ingestion behavior that runs Leiden community detection, computes PageRank,
/// generates LLM community reports, and embeds them as chunks.
/// </summary>
public sealed class CommunityDetectionBehavior(
    IChatClient chatClient,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IGraphStore graphStore,
    GraphRagOptions options) : IIngestionBehavior
{
    private readonly IChunkSanitiser[] _sanitisers = [];

    /// <summary>Creates the behaviour, sanitising every community report it writes.</summary>
    /// <remarks>
    /// A report is model output written from member descriptions, and it is fed back into global
    /// and local answer prompts, so it goes through the sanitisers before it is stored or embedded
    /// (#1111). The constructor without sanitisers is kept for callers that construct the behaviour
    /// by hand; <c>UseGraphRag</c> uses this one.
    /// </remarks>
    /// <param name="chatClient">Writes the community reports.</param>
    /// <param name="embedder">Embeds the reports.</param>
    /// <param name="graphStore">The graph communities are detected over and written to.</param>
    /// <param name="options">Detection and report settings.</param>
    /// <param name="sanitisers">The chunk sanitisers, in the order they run.</param>
    public CommunityDetectionBehavior(
        IChatClient chatClient,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IGraphStore graphStore,
        GraphRagOptions options,
        IEnumerable<IChunkSanitiser> sanitisers)
        : this(chatClient, embedder, graphStore, options)
    {
        ArgumentNullException.ThrowIfNull(sanitisers);
        _sanitisers = [.. sanitisers];
    }

    /// <summary>
    /// Creates the behaviour, publishing each run's report set to <paramref name="reportStore"/> itself.
    /// </summary>
    /// <remarks>
    /// The overload <c>UseGraphRag</c> uses (#1112). A run commits its communities and replaces the
    /// report set under one gate per graph store, after checking that no removal has changed the
    /// text its reports were written from, and an older run never replaces a newer run's set.
    /// The other overloads add the report chunks to the ingest instead, for
    /// <see cref="GraphChunkRoutingBehavior"/> to store, where that ordering does not reach.
    /// </remarks>
    /// <param name="chatClient">Writes the community reports.</param>
    /// <param name="embedder">Embeds them.</param>
    /// <param name="graphStore">The graph.</param>
    /// <param name="options">Detection settings.</param>
    /// <param name="sanitisers">Run over each report before it is stored or embedded.</param>
    /// <param name="reportStore">Where the report set is published.</param>
    public CommunityDetectionBehavior(
        IChatClient chatClient,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IGraphStore graphStore,
        GraphRagOptions options,
        IEnumerable<IChunkSanitiser> sanitisers,
        GraphChunkStore reportStore)
        : this(chatClient, embedder, graphStore, options, sanitisers)
    {
        ArgumentNullException.ThrowIfNull(reportStore);
        _reportStore = reportStore;
    }

    /// <summary>Where runs publish their report set; <see langword="null"/> means through the ingest.</summary>
    private readonly GraphChunkStore? _reportStore;

    private readonly EmbeddingPurposeOptions? _embeddingPurpose;

    /// <summary>
    /// Creates the behaviour as the constructor with a report store does, with the embedding
    /// purpose hook (#888): reports are stored and searched, so they embed as
    /// <see cref="EmbeddingPurpose.Document"/>.
    /// </summary>
    /// <param name="chatClient">Writes the community reports.</param>
    /// <param name="embedder">Embeds the reports.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="graphStore">The graph communities are detected over and written to.</param>
    /// <param name="options">Detection and report settings.</param>
    /// <param name="sanitisers">The chunk sanitisers, in the order they run.</param>
    /// <param name="reportStore">The graph's own vector store, which receives the embedded reports.</param>
    public CommunityDetectionBehavior(
        IChatClient chatClient,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        IGraphStore graphStore,
        GraphRagOptions options,
        IEnumerable<IChunkSanitiser> sanitisers,
        GraphChunkStore reportStore)
        : this(chatClient, embedder, graphStore, options, sanitisers, reportStore)
    {
        _embeddingPurpose = embeddingPurpose;
    }

    /// <summary>The sanitisers community reports go through; empty when none.</summary>
    internal IReadOnlyList<IChunkSanitiser> Sanitisers => _sanitisers;

    /// <summary>
    /// The versioning options, if registered, so the model identity stamped on report chunks is
    /// the one <c>ReindexStaleAsync</c> compares with (#1189). <c>UseGraphRag</c> sets it.
    /// </summary>
    internal EmbeddingVersioningOptions? VersioningOptions { get; init; }

    /// <summary>
    /// The model stamped on the report chunks this behaviour stores itself, for a rebuild (#1104).
    /// Chunks handed to the ingest are stamped by whichever behaviour stores them. <c>UseGraphRag</c>
    /// sets it.
    /// </summary>
    internal ActiveEmbeddingModel? StampModel { get; init; }

    /// <summary>
    /// Characters held back from the content budget for the truncation notices, so the finished
    /// prompt stays inside <see cref="GraphRagOptions.MaxCommunityReportPromptLength"/> rather than
    /// overshooting it by whatever the notices happen to cost.
    /// </summary>
    private const int NoteReserve = 320;

    /// <summary>Entity count at the last detection, or -1 when none has run.</summary>
    /// <remarks>
    /// Instance state on a type registered as a singleton, so it survives across the documents of an
    /// ingest — which is the whole point. Guarded by <see cref="_detectionGate"/> because concurrent
    /// <c>IngestAsync</c> calls share the instance, and two ingests racing here would otherwise both
    /// read the stale count and both detect.
    /// </remarks>
    private long _entitiesAtLastDetection = -1;

    private readonly Lock _detectionGate = new();

    /// <summary>How many detections are running, so a missing report or a due publication starts one only when none runs (#1112, #1129).</summary>
    /// <remarks>
    /// A count, not a flag: growth can start runs that overlap, and the first to end must not
    /// make it look as though none is running. Guarded by <see cref="_detectionGate"/>.
    /// </remarks>
    private int _detecting;

    /// <summary>Whether the report set still has to be published, whatever the growth (#1112).</summary>
    /// <remarks>
    /// Set when a run's publication failed or was discarded as stale, and cleared only when a run
    /// publishes. Kept apart from <see cref="_entitiesAtLastDetection"/>, which a starting run
    /// overwrites: a retry that failed in turn would otherwise use up the signal, and the graph
    /// would keep reports global search cannot find until it grew again. Guarded by
    /// <see cref="_detectionGate"/>.
    /// </remarks>
    private bool _publicationDue;

    /// <summary>
    /// Decides whether the graph has grown enough since the last detection to justify another.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Always true for the first detection and whenever the threshold is zero, so the pre-#300
    /// behaviour is available by configuration rather than only by forking.
    /// </para>
    /// <para>
    /// <b>Claims the slot before returning true.</b> The count is recorded here rather than after the
    /// work completes, so a second document arriving while the first is still detecting does not also
    /// detect. The cost of that choice is that a failed detection does not retry until the graph grows
    /// again — acceptable, because detection is idempotent and the next growth increment repeats it,
    /// and because <see cref="GraphProjectionRebuilder"/> exists for when it must be current now.
    /// </para>
    /// <para>
    /// <b>Also true when a community has no report, or the report set is due.</b> Removing a
    /// document drops the reports of the communities it touched (#1112), and a publication can fail
    /// or be discarded; either is put right here, on the next ingest, whatever the growth since the
    /// last detection. Not while another detection runs: two ingests loading the same snapshot would
    /// otherwise both regenerate every report. A snapshot loaded just before that run finishes can
    /// still start one more.
    /// </para>
    /// <para>
    /// Marks a detection as running when it returns true; <see cref="EndDetection"/> clears it.
    /// </para>
    /// </remarks>
    /// <param name="entityCount">Entities currently in the graph.</param>
    /// <param name="reportMissing">Whether a community in the graph has no report.</param>
    /// <param name="storeDue">Whether the graph store records a publication as due (#1129).</param>
    /// <returns>Whether to run detection for this document.</returns>
    private bool ShouldDetect(int entityCount, bool reportMissing, bool storeDue)
    {
        lock (_detectionGate)
        {
            var grown = _entitiesAtLastDetection < 0
                || options.CommunityDetectionGrowthThreshold <= 0
                || entityCount >= _entitiesAtLastDetection * (1 + options.CommunityDetectionGrowthThreshold);
            if (!grown && !((reportMissing || storeDue || _publicationDue) && _detecting == 0))
            {
                return false;
            }

            _entitiesAtLastDetection = entityCount;
            _detecting++;
            return true;
        }
    }

    /// <summary>Marks the running detection as finished, whether it succeeded or not.</summary>
    /// <remarks>
    /// A failed run leaves its reports missing or its publication due, so the next ingest starts
    /// detection again.
    /// </remarks>
    private void EndDetection()
    {
        lock (_detectionGate)
        {
            _detecting--;
        }
    }

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx,
        CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        if (!options.Enabled)
        {
            return await next(ctx, ct).ConfigureAwait(false);
        }

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.graphrag.communities");
        activity?.SetRagNetTag("ragnet.document.id", ctx.Metadata.DocumentId.Value);

        // Taken before the snapshot, so a run that started earlier never publishes over this one.
        // Used only by a store that keeps no graph version; one that does orders runs by the
        // version each snapshot was read at (#1129).
        var ticket = GraphStoreGate.For(graphStore).Issue();
        var snapshot = await LoadSnapshotAsync(ct).ConfigureAwait(false);

        // #300: detection is a whole-graph operation on a per-document behaviour, so this ran once
        // per ingested document against a graph growing throughout. Nothing was gained by the
        // repetition — detection is a pure function of the graph and each run overwrites the last,
        // so only the final run's output survives.
        //
        // The load above still happens, because the entity count IS the growth signal and there is
        // no cheaper count on IGraphStore. What the threshold saves is Leiden, PageRank, the score
        // write-back and the report generation — the expensive part. A count method on the store
        // would let the load be skipped too; that is a wider interface change than this needs.
        if (snapshot.Entities.Count == 0)
        {
            activity?.SetRagNetTag("ragnet.graphrag.community.count", 0);
            return await next(ctx, ct).ConfigureAwait(false);
        }

        var storeDue = snapshot.Version is not null
            && (await graphStore.GetReportPublicationAsync(ct).ConfigureAwait(false))?.Due == true;
        if (!ShouldDetect(snapshot.Entities.Count, HasMissingReport(snapshot), storeDue))
        {
            activity?.SetRagNetTag("ragnet.graphrag.community.skipped", true);
            activity?.SetRagNetTag("ragnet.graphrag.community.entity.count", snapshot.Entities.Count);
            return await next(ctx, ct).ConfigureAwait(false);
        }

        try
        {
            await DetectAsync(ctx, snapshot, ticket, _reportStore, activity, ct).ConfigureAwait(false);
        }
        finally
        {
            EndDetection();
        }

        return await next(ctx, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the graph, with its version only when the store keeps one.</summary>
    /// <remarks>
    /// A decorator over a versioned store can forward the snapshot read and not the version members.
    /// Its snapshot is then treated as unversioned, so a run never calls members the decorator
    /// answers with their defaults.
    /// </remarks>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The snapshot.</returns>
    private async Task<GraphSnapshot> LoadSnapshotAsync(CancellationToken ct)
    {
        var snapshot = await graphStore.GetFullGraphAsync(ct).ConfigureAwait(false);
        return snapshot.Version is not null && await graphStore.GetGraphVersionAsync(ct).ConfigureAwait(false) is null
            ? snapshot with { Version = null }
            : snapshot;
    }

    /// <summary>Reports whether a community in the graph has no report.</summary>
    /// <param name="snapshot">The graph.</param>
    /// <returns><see langword="true"/> when one has none.</returns>
    private static bool HasMissingReport(GraphSnapshot snapshot)
    {
        for (var i = 0; i < snapshot.Communities.Count; i++)
        {
            if (snapshot.Communities[i].ReportSummary is null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs detection unconditionally and appends the report chunks to <paramref name="ctx"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The entry point <see cref="GraphProjectionRebuilder"/> uses. It bypasses the growth threshold
    /// — a rebuild is the caller saying "make this current now", which is the whole reason the
    /// threshold is safe to have — and it resets the threshold's baseline, so an ingest continuing
    /// afterwards debounces from the state the rebuild left rather than from a stale count.
    /// </para>
    /// <para>
    /// <b>Deliberately the same code path as ingestion.</b> A rebuild that recomputed communities its
    /// own way would be a second implementation of the thing under measurement, free to drift from
    /// the one that runs during ingest.
    /// </para>
    /// </remarks>
    /// <param name="ctx">Receives the community-report chunks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of communities detected; zero when the graph is empty.</returns>
    internal async Task<int> DetectNowAsync(IngestionContext ctx, GraphChunkStore? publishTo, CancellationToken ct)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.graphrag.communities.rebuild");

        var gate = GraphStoreGate.For(graphStore);
        var ticket = gate.Issue();
        var snapshot = await LoadSnapshotAsync(ct).ConfigureAwait(false);
        if (snapshot.Entities.Count == 0)
        {
            activity?.SetRagNetTag("ragnet.graphrag.community.count", 0);

            // An empty graph has no reports, so the published set goes too. A store with a version
            // commits an empty set, refused when a run built from a newer snapshot has published.
            if (publishTo is not null && snapshot.Version is not null)
            {
                _ = await CommitVersionedAsync(snapshot, [], [], publishTo, ct).ConfigureAwait(false);
                return 0;
            }

            // Without a version, checked again under the gate: the ticket orders this run's start,
            // not its read, so a run with an older ticket can have read the graph since ingestion
            // filled it and published its set.
            if (publishTo is not null)
            {
                _ = await gate.CommitAsync(ticket, async () =>
                {
                    if ((await graphStore.GetFullGraphAsync(ct).ConfigureAwait(false)).Entities.Count > 0)
                    {
                        return false;
                    }

                    // The lock GraphChunkReembedder holds while it re-embeds the shared-id set (#1189).
                    using var held = await DocumentLocks.Shared.AcquireAsync(ReportDocumentId.Value, ct).ConfigureAwait(false);
                    await publishTo.Store.DeleteByDocumentIdAsync(ReportDocumentId.Value, ct).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
            }

            return 0;
        }

        lock (_detectionGate)
        {
            _entitiesAtLastDetection = snapshot.Entities.Count;
            _detecting++;
        }

        try
        {
            return await DetectAsync(ctx, snapshot, ticket, publishTo, activity, ct).ConfigureAwait(false);
        }
        finally
        {
            EndDetection();
        }
    }

    /// <summary>Leiden, PageRank, reports, and the chunks that carry them — the work itself.</summary>
    /// <param name="ctx">Receives the community-report chunks.</param>
    /// <param name="snapshot">The graph to detect over.</param>
    /// <param name="activity">The span to tag, when one is recording.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of communities detected.</returns>
    private async Task<int> DetectAsync(
        IngestionContext ctx,
        GraphSnapshot snapshot,
        long ticket,
        GraphChunkStore? publishTo,
        System.Diagnostics.Activity? activity,
        CancellationToken ct)
    {
        // Run Leiden community detection, with the caller's settings rather than the defaults.
        var communities = Leiden.Detect(snapshot, options.Leiden);

        // Compute PageRank and persist the scores -- only the scores.
        var ranks = PageRank.Compute(snapshot);
        await graphStore.SetPageRankScoresAsync(ranks, ct).ConfigureAwait(false);

        // Generate community reports via LLM
        var client = options.SummarizationChatClient ?? chatClient;
        var generated = await GenerateCommunityReports(
            communities, snapshot, ranks, client, ct).ConfigureAwait(false);

        var updatedCommunities = generated.Communities;
        var reportChunks = await EmbedCommunityReports(updatedCommunities, ct).ConfigureAwait(false);

        activity?.SetRagNetTag("ragnet.graphrag.community.report.truncated", generated.TruncatedReports);
        activity?.SetRagNetTag("ragnet.graphrag.community.report.concurrency", options.CommunityReportConcurrency);
        if (snapshot.Version is not null)
        {
            var stamped = await CommitVersionedAsync(snapshot, updatedCommunities, reportChunks, publishTo, ct).ConfigureAwait(false);
            return Finish(ctx, stamped, updatedCommunities.Count, publishTo, activity);
        }

        var published = await GraphStoreGate.For(graphStore).CommitAsync(ticket, async () =>
        {
            if (!await GraphSnapshotCheck.IsCurrentAsync(graphStore, snapshot, updatedCommunities, ct).ConfigureAwait(false))
            {
                // A removal changed text these reports quote: written again on the next ingest.
                MarkDue();
                return false;
            }

            await graphStore.SetCommunitiesAsync(updatedCommunities, ct).ConfigureAwait(false);
            if (publishTo is not null)
            {
                await PublishAsync(publishTo, reportChunks, ct).ConfigureAwait(false);
            }

            // Under the gate, so a failure marked by a later commit is never cleared by this one.
            ClearDue();
            return true;
        }, ct).ConfigureAwait(false);

        // Stale, or a newer run has published already, which needs nothing.
        return Finish(ctx, published ? reportChunks : null, updatedCommunities.Count, publishTo, activity);
    }

    /// <summary>Hands a committed run's chunks to the ingest when no report store took them.</summary>
    /// <param name="ctx">The ingest.</param>
    /// <param name="chunks">The run's report chunks; <see langword="null"/> when it was discarded.</param>
    /// <param name="count">How many communities the run detected.</param>
    /// <param name="publishTo">The report store, if any.</param>
    /// <param name="activity">The span to tag, when one is recording.</param>
    /// <returns>The number of communities published; zero when discarded.</returns>
    private static int Finish(
        IngestionContext ctx, List<EmbeddedChunk>? chunks, int count, GraphChunkStore? publishTo, System.Diagnostics.Activity? activity)
    {
        if (chunks is null)
        {
            activity?.SetRagNetTag("ragnet.graphrag.community.discarded", true);
            return 0;
        }

        activity?.SetRagNetTag("ragnet.graphrag.community.count", count);
        if (publishTo is null)
        {
            ctx.EmbeddedChunks.AddRange(chunks);
        }

        return count;
    }

    /// <summary>How often a commit re-checks the snapshot when graph writes keep landing in between.</summary>
    private const int CommitAttempts = 3;

    /// <summary>Commits a run's communities through the graph store's version, and publishes their reports.</summary>
    /// <remarks>
    /// <para>
    /// The content check of #1112 runs against the graph at a version read just before it, and the
    /// store commits only if the graph is still at that version and no set built from a newer
    /// snapshot is in place (#1129). Check and commit are thereby one step across store instances
    /// and processes, without a lock held while the check reads. A write landing in between makes
    /// the store refuse, and the check runs again, up to <see cref="CommitAttempts"/> times.
    /// </para>
    /// <para>
    /// A run refused because the graph changed under it leaves a retry mark in the store, so the
    /// next ingest detects again even when the change left every report in place. A run refused
    /// because a newer set is in place needs nothing.
    /// </para>
    /// <para>
    /// Without a report store, the chunks go to the ingest. <see cref="GraphChunkRoutingBehavior"/>,
    /// given the graph store, stores them and only then marks the generation published, so a
    /// failed store leaves the publication due.
    /// </para>
    /// </remarks>
    /// <param name="snapshot">What the run read, with its version.</param>
    /// <param name="communities">The run's communities.</param>
    /// <param name="reportChunks">Their report chunks, not yet stamped with a generation.</param>
    /// <param name="publishTo">The report store, or <see langword="null"/> to hand the chunks to the ingest.</param>
    /// <param name="ct">Cancels the reads and writes.</param>
    /// <returns>The stamped chunks, or <see langword="null"/> when the run was refused.</returns>
    private async Task<List<EmbeddedChunk>?> CommitVersionedAsync(
        GraphSnapshot snapshot,
        IReadOnlyList<Community> communities,
        List<EmbeddedChunk> reportChunks,
        GraphChunkStore? publishTo,
        CancellationToken ct)
    {
        long checkedAt = 0;
        for (var attempt = 0; attempt < CommitAttempts; attempt++)
        {
            checkedAt = (await graphStore.GetGraphVersionAsync(ct).ConfigureAwait(false))!.Value;

            // A run that read an empty graph commits an empty set only while the graph is still
            // empty; a writer that filled it since moves the version, so the commit refuses.
            if (snapshot.Entities.Count == 0
                && (await graphStore.GetFullGraphAsync(ct).ConfigureAwait(false)).Entities.Count > 0)
            {
                return null;
            }

            if (!await GraphSnapshotCheck.IsCurrentAsync(graphStore, snapshot, communities, ct).ConfigureAwait(false))
            {
                // A removal changed text these reports quote: written again on the next ingest.
                // The version is read again, since the removal can have landed during the check,
                // after the version above, and the mark has to be past it.
                checkedAt = (await graphStore.GetGraphVersionAsync(ct).ConfigureAwait(false))!.Value;
                break;
            }

            var commit = await graphStore
                .CommitCommunitiesAsync(communities, snapshot.Version!.Value, checkedAt, ct)
                .ConfigureAwait(false);
            if (commit.Outcome == CommunityCommitOutcome.Superseded)
            {
                return null;
            }

            if (commit.Outcome == CommunityCommitOutcome.Committed)
            {
                var stamped = ReportPublication.Stamp(reportChunks, commit.Generation);
                if (publishTo is not null)
                {
                    // Refused when a newer run committed meanwhile; its set is the one left stored.
                    return await ReportPublication
                        .PublishAsync(
                            graphStore, publishTo.Store, commit.Generation, EmbeddingModelStamp.Apply(stamped, StampModel?.Id), ct)
                        .ConfigureAwait(false)
                        ? stamped
                        : null;
                }
                return stamped;
            }
        }

        await graphStore.MarkReportsDueAsync(checkedAt, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Replaces the published report set, making detection due again if that fails.</summary>
    /// <remarks>
    /// Delete, then store: <see cref="IVectorStore"/> deletes by document id only, and a smaller set
    /// must not leave the surplus behind. If the store fails after the delete, the graph already
    /// holds reports global search can no longer find, so the publication stays due until a run
    /// publishes: the next ingest detects and publishes again whatever the growth threshold says.
    /// </remarks>
    /// <param name="publishTo">The chunk store.</param>
    /// <param name="reportChunks">The run's report chunks.</param>
    /// <param name="ct">Cancels the writes.</param>
    private async Task PublishAsync(GraphChunkStore publishTo, List<EmbeddedChunk> reportChunks, CancellationToken ct)
    {
        try
        {
            // The lock GraphChunkReembedder holds while it re-embeds the shared-id set, so a
            // re-embed read before this delete cannot store the old set back over this one (#1189).
            using var held = await DocumentLocks.Shared.AcquireAsync(ReportDocumentId.Value, ct).ConfigureAwait(false);
            await publishTo.Store.DeleteByDocumentIdAsync(ReportDocumentId.Value, ct).ConfigureAwait(false);
            if (reportChunks.Count > 0)
            {
                await publishTo.Store.StoreAsync(EmbeddingModelStamp.Apply(reportChunks, StampModel?.Id), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            MarkDue();
            throw;
        }
    }

    /// <summary>Makes ingests run detection, whatever the growth, until a run publishes.</summary>
    private void MarkDue()
    {
        lock (_detectionGate)
        {
            _publicationDue = true;
        }
    }

    /// <summary>Records that a run has published, so growth alone decides again.</summary>
    private void ClearDue()
    {
        lock (_detectionGate)
        {
            _publicationDue = false;
        }
    }

    /// <summary>What one pass of report generation produced, and how much of it did not fit.</summary>
    /// <param name="Communities">The communities, each carrying the report written for it.</param>
    /// <param name="TruncatedReports">How many reports lost members or relationships to the bound.</param>
    private sealed record ReportGeneration(
        IReadOnlyList<Community> Communities, int TruncatedReports);

    /// <summary>
    /// Writes one report per community: every prompt first, in order, then the model calls with
    /// at most <see cref="GraphRagOptions.CommunityReportConcurrency"/> in flight, each answer
    /// written back by index to the community whose prompt produced it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This loop awaited one community at a time until #226, and the shape of the fix is what
    /// keeps it deterministic.</b> The prompts are built sequentially and up front, so their
    /// content and their order are exactly what the sequential loop produced — the community order
    /// Leiden returned, PageRank order inside each, the ordinal tie-break in
    /// <see cref="OrderByCentrality"/> — and that ordering is what the report cache is keyed on.
    /// Only the calls run in parallel, and each result lands in <c>reports[i]</c> for the
    /// <c>prompts[i]</c> that produced it, so which call finished first decides nothing about
    /// which community carries which report or about the order the list is returned in.
    /// </para>
    /// <para>
    /// <see cref="Parallel.ForEachAsync{TSource}(IEnumerable{TSource}, ParallelOptions, Func{TSource, CancellationToken, ValueTask})"/>
    /// over the indices rather than a semaphore around <see cref="Task.WhenAll(Task[])"/>, because
    /// a corpus can hold thousands of communities and it schedules the bound's worth of workers
    /// rather than one task per community waiting on a gate.
    /// </para>
    /// </remarks>
    private async Task<ReportGeneration> GenerateCommunityReports(
        IReadOnlyList<Community> communities,
        GraphSnapshot snapshot,
        IReadOnlyDictionary<string, double> ranks,
        IChatClient client,
        CancellationToken ct)
    {
        var entityLookup = BuildEntityLookup(snapshot);
        var prompts = new string[communities.Count];
        var truncated = 0;

        for (int i = 0; i < communities.Count; i++)
        {
            prompts[i] = BuildReportPrompt(
                communities[i], snapshot, entityLookup, ranks, out var wasTruncated);
            truncated += wasTruncated ? 1 : 0;
        }

        var reports = new string[communities.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, communities.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.CommunityReportConcurrency,
                CancellationToken = ct,
            },
            async (i, token) =>
            {
                // Classified in the order ModelCallException documents (#930). A
                // CallRefusedException passes through: the GraphRAG benchmark replays reports from
                // a cache opened refuse-on-miss, and #504 had to revert this wrap because, without
                // the marker, that refusal was relabelled as a failed model call.
                ChatResponse response;
                try
                {
                    response = await client.GetResponseAsync(
                        [new ChatMessage(ChatRole.User, prompts[i])],
                        cancellationToken: token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (CallRefusedException) { throw; }
                catch (ModelCallException) { throw; }
                catch (Exception ex)
                {
                    throw new ModelCallException(
                        $"The model could not write the report for community {communities[i].Id}.", ex);
                }

                reports[i] = SanitiseReport(response.Text ?? string.Empty, communities[i]);
            }).ConfigureAwait(false);

        var updated = new List<Community>(communities.Count);
        for (int i = 0; i < communities.Count; i++)
        {
            var community = communities[i];
            updated.Add(new Community(community.Id, community.Level, community.MemberEntities, reports[i]));
        }

        return new ReportGeneration(updated, truncated);
    }

    /// <summary>Runs one report through every sanitiser, with the metadata its chunk will carry.</summary>
    private string SanitiseReport(string report, Community community)
    {
        if (_sanitisers.Length == 0)
        {
            return report;
        }

        var metadata = ReportMetadata(community);
        foreach (var sanitiser in _sanitisers)
        {
            report = sanitiser.Sanitise(report, metadata);
        }

        return report;
    }

    /// <summary>The document id every community report chunk is stored under.</summary>
    private static readonly DocumentId ReportDocumentId = new(GraphProjectionRebuilder.ReportDocumentId);

    /// <summary>The metadata a community-report chunk is stored with.</summary>
    /// <remarks>
    /// Also what the report is presented with to the retrieval guards at query time (#1111), so a
    /// guard keyed on <c>graph_type</c> treats it as it treats the stored chunk.
    /// </remarks>
    internal static Dictionary<string, MetadataValue> ReportMetadata(Community community) =>
        new(StringComparer.Ordinal)
        {
            ["graph_type"] = "community_report",
            ["community_id"] = community.Id.ToString(CultureInfo.InvariantCulture),
            ["community_level"] = community.Level.ToString(CultureInfo.InvariantCulture),
        };

    /// <summary>Indexes the snapshot's entities by name, the way the store compares names.</summary>
    /// <remarks>
    /// <see cref="GraphNames.Comparer"/>, not <see cref="StringComparer.Ordinal"/>: the member set
    /// derived from this is matched against relationship endpoints, and an endpoint spelled with
    /// different casing from the entity it names is one the store still joins. Comparing ordinally
    /// dropped those relationships out of the report, the same way it dropped them out of the
    /// clustering.
    /// </remarks>
    private static Dictionary<string, GraphEntity> BuildEntityLookup(GraphSnapshot snapshot)
    {
        var entityLookup = new Dictionary<string, GraphEntity>(
            snapshot.Entities.Count, GraphNames.Comparer);

        for (int i = 0; i < snapshot.Entities.Count; i++)
        {
            entityLookup[snapshot.Entities[i].Name] = snapshot.Entities[i];
        }

        return entityLookup;
    }

    /// <summary>
    /// Renders one community into a report prompt, within
    /// <see cref="GraphRagOptions.MaxCommunityReportPromptLength"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The bound exists because this prompt used to have none at all.</b> Every member's whole
    /// merged description went into one message, so its size was a property of the corpus rather
    /// than of the code: over a sixty-article slice, while Leiden was over-merging, one prompt
    /// reached 1,806,352 characters — some 450,000 tokens against a 128,000-token context, with no
    /// model to send it to. Fixing the clustering brought that to 195,446, which fits; nothing
    /// about the code made it fit, and a larger corpus would regrow it.
    /// </para>
    /// <para>
    /// <b>It truncates rather than throwing, and spends the budget by centrality.</b> Throwing
    /// would fail an ingestion that used to work, on data rather than on configuration, which is a
    /// regression however principled it looks. Members are emitted in PageRank order so the bound
    /// costs the least-central entities first — the ranks are already computed, two calls up in
    /// <see cref="HandleAsync"/> — and the loss is stated in the prompt itself rather than left for
    /// the model to misread as a complete picture. Three quarters of the content budget goes to
    /// entities and whatever they leave goes to relationships, so a community can never spend the
    /// whole prompt describing its members and never mention how they connect.
    /// </para>
    /// </remarks>
    private string BuildReportPrompt(
        Community community,
        GraphSnapshot snapshot,
        Dictionary<string, GraphEntity> entityLookup,
        IReadOnlyDictionary<string, double> ranks,
        out bool truncated)
    {
        var template = options.CommunityReportPrompt;
        var contentBudget = Math.Max(
            0, options.MaxCommunityReportPromptLength - template.Length - NoteReserve);

        var members = OrderByCentrality(community.MemberEntities, ranks);
        var entities = SelectEntityLines(
            members, entityLookup, contentBudget - (contentBudget / 4), out var entitiesShown);
        var relationships = SelectRelationshipLines(
            community, snapshot, contentBudget - entities.Length,
            out var relationshipsShown, out var relationshipTotal);

        truncated = entitiesShown < members.Count || relationshipsShown < relationshipTotal;

        return template
            .Replace("{entities}", AnnounceEntities(entities, entitiesShown, members.Count))
            .Replace(
                "{relationships}",
                AnnounceRelationships(relationships, relationshipsShown, relationshipTotal));
    }

    /// <summary>Orders member names by PageRank, most central first, ties broken by name.</summary>
    /// <remarks>
    /// The tie-break is not decoration: entities with no edges all score the graph's flat baseline,
    /// so without it the order among them would depend on the store's row order and two runs over
    /// the same corpus could produce different reports.
    /// </remarks>
    private static List<string> OrderByCentrality(
        IReadOnlyList<string> members, IReadOnlyDictionary<string, double> ranks)
    {
        var ordered = new List<string>(members);
        ordered.Sort((left, right) =>
        {
            var byRank = ranks.GetValueOrDefault(right, 0.0).CompareTo(ranks.GetValueOrDefault(left, 0.0));

            return byRank != 0 ? byRank : string.CompareOrdinal(left, right);
        });

        return ordered;
    }

    /// <summary>Renders member descriptions, most central first, until the budget is spent.</summary>
    /// <remarks>
    /// The first line goes in whatever it costs. A budget small enough to exclude even the most
    /// central entity would otherwise produce a report prompt describing nothing at all, and an
    /// empty report is worse than an oversized one — it is indistinguishable from a community that
    /// genuinely holds nothing.
    /// </remarks>
    private static string SelectEntityLines(
        List<string> members,
        Dictionary<string, GraphEntity> entityLookup,
        int budget,
        out int shown)
    {
        var builder = new StringBuilder();
        shown = 0;

        for (int i = 0; i < members.Count; i++)
        {
            if (!entityLookup.TryGetValue(members[i], out var entity))
            {
                continue;
            }

            var line = $"- {entity.Name} ({entity.Type}): {entity.Description}";
            if (builder.Length > 0 && builder.Length + line.Length + 1 > budget)
            {
                break;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            shown++;
        }

        return builder.ToString();
    }

    /// <summary>Renders relationships between members, stopping at the remaining budget.</summary>
    /// <remarks>
    /// Counting continues past the stopping point so <paramref name="total"/> is the community's
    /// real relationship count rather than the count of what happened to fit — the prompt says how
    /// much was left out, and it can only say so honestly if the whole is known.
    /// </remarks>
    private static string SelectRelationshipLines(
        Community community,
        GraphSnapshot snapshot,
        int budget,
        out int shown,
        out int total)
    {
        var memberSet = new HashSet<string>(community.MemberEntities, GraphNames.Comparer);
        var builder = new StringBuilder();
        var full = false;
        shown = 0;
        total = 0;

        for (int i = 0; i < snapshot.Relationships.Count; i++)
        {
            var rel = snapshot.Relationships[i];
            if (!memberSet.Contains(rel.SourceEntity) || !memberSet.Contains(rel.TargetEntity))
            {
                continue;
            }

            total++;
            if (full)
            {
                continue;
            }

            var line = $"- {rel.SourceEntity} -> {rel.TargetEntity}: {rel.Description}";
            if (builder.Length + line.Length + 1 > budget)
            {
                full = true;
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            shown++;
        }

        return builder.ToString();
    }

    /// <summary>The tail every truncation notice ends with, so the numbers are all that vary.</summary>
    private const string OmissionNote =
        "the rest were omitted to keep this report prompt within its configured length.)";

    /// <summary>Appends the entity block's truncation notice, when there is one to make.</summary>
    private static string AnnounceEntities(string block, int shown, int total) =>
        shown >= total
            ? block
            : block + FormattableString.Invariant(
                $"\n({shown} of this community's {total} entities are shown, most central first; {OmissionNote}");

    /// <summary>Appends the relationship block's truncation notice, when there is one to make.</summary>
    private static string AnnounceRelationships(string block, int shown, int total) =>
        shown >= total
            ? block
            : block + FormattableString.Invariant(
                $"\n({shown} of this community's {total} relationships are shown; {OmissionNote}");

    private async Task<List<EmbeddedChunk>> EmbedCommunityReports(
        IReadOnlyList<Community> communities,
        CancellationToken ct)
    {
        var reportTexts = new List<string>(communities.Count);
        for (int i = 0; i < communities.Count; i++)
        {
            reportTexts.Add(communities[i].ReportSummary ?? string.Empty);
        }

        GeneratedEmbeddings<Embedding<float>> embeddings;
        try
        {
            embeddings = await embedder.EmbedAsync(reportTexts, EmbeddingPurpose.Document, _embeddingPurpose, ct)
                .ConfigureAwait(false);
            if (embeddings.Count != reportTexts.Count)
            {
                // Inside the wrap on purpose: the generator answered, wrongly, and indexing the
                // result below would otherwise surface as an index error.
                throw new InvalidOperationException(
                    $"Embedding generator returned {embeddings.Count} embeddings for {reportTexts.Count} inputs (community reports).");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (CallRefusedException) { throw; }
        catch (ModelCallException) { throw; }
        catch (Exception ex)
        {
            throw new ModelCallException(
                $"The embedding model failed for {communities.Count} community reports.", ex);
        }

        // Report sets belong to no document, so no document stamp describes them; each chunk
        // carries the model it was embedded with, which ReindexStaleAsync compares (#1189). An
        // unresolvable identity stamps nothing, as document versioning does.
        var modelId = EmbeddingModelIdentity.Resolve(embedder, VersioningOptions, _embeddingPurpose);

        var chunks = new List<EmbeddedChunk>(communities.Count);
        for (int i = 0; i < communities.Count; i++)
        {
            var community = communities[i];
            var metadata = ReportMetadata(community);
            chunks.Add(new EmbeddedChunk
            {
                Chunk = new TextChunk
                {
                    Text = community.ReportSummary ?? string.Empty,

                    // One set under one id, whichever document triggered detection, so the router
                    // and GraphProjectionRebuilder can replace it as a whole (#1112). It went under
                    // the triggering document before, and every run's reports piled up.
                    DocumentId = ReportDocumentId,
                    ChunkIndex = -(i + 1),
                    Metadata = modelId is null
                        ? metadata
                        : GraphEmbeddingStamp.With(metadata, modelId, embeddings[i].Vector.Length),
                },
                Embedding = embeddings[i].Vector,
            });
        }

        return chunks;
    }
}
