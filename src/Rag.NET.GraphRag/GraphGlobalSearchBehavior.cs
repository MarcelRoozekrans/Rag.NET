using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Telemetry;

namespace Rag.NET.GraphRag;

/// <summary>
/// Global search behavior that performs map-reduce over community reports using an LLM.
/// Position: before RerankingBehavior in the retrieval pipeline.
/// </summary>
public sealed class GraphGlobalSearchBehavior : IRetrievalBehavior
{
    private readonly IChatClient chatClient;
    private readonly GraphRagGlobalSearchOptions options;
    private readonly GraphChunkStore chunkStore;
    private readonly IEmbeddingGenerator<string, Embedding<float>> embedder;
    private readonly EmbeddingPurposeOptions? embeddingPurpose;
    private readonly IGraphStore graphStore;
    private readonly GraphContextGuard guard;

    /// <summary>Creates the behaviour, running no retrieval guards over community reports.</summary>
    /// <remarks>
    /// For callers that construct the behaviour by hand. <c>UseGraphRag</c> registers it through
    /// the overload that takes the registered guards; an instance built with this one sends every
    /// current report to the model, whatever guards the container holds. It still reads the graph
    /// store, to send each community's current report and leave out a community with none (#1112).
    /// </remarks>
    /// <param name="chatClient">Writes the map and reduce answers.</param>
    /// <param name="options">Batch size, candidate count and the optional chat client override.</param>
    /// <param name="chunkStore">The graph's own vector store, holding community reports (#247).</param>
    /// <param name="embedder">Embeds the query for the report fetch.</param>
    /// <param name="graphStore">Where communities and their current reports live.</param>
    public GraphGlobalSearchBehavior(
        IChatClient chatClient,
        GraphRagGlobalSearchOptions options,
        GraphChunkStore chunkStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IGraphStore graphStore)
    {
        ArgumentNullException.ThrowIfNull(graphStore);

        this.chatClient = chatClient;
        this.options = options;
        this.chunkStore = chunkStore;
        this.embedder = embedder;
        this.graphStore = graphStore;
        guard = new GraphContextGuard([], null, NullLogger.Instance);
    }

    /// <summary>Creates the behaviour, checking each community report against the given retrieval guards.</summary>
    /// <remarks>
    /// With at least one guard, a report reaches the map phase only if its community still holds
    /// that report and every document chunk its members were extracted from survives the guards
    /// (#1111). The report's text is what the guards left of it. A report that cannot be checked is
    /// left out, and a denied report is removed from the results as well.
    /// </remarks>
    /// <param name="chatClient">Writes the map and reduce answers.</param>
    /// <param name="options">Batch size, candidate count and the optional chat client override.</param>
    /// <param name="chunkStore">The graph's own vector store, holding community reports (#247).</param>
    /// <param name="embedder">Embeds the query for the report fetch.</param>
    /// <param name="graphStore">Where communities and their members live.</param>
    /// <param name="documentStore">The document store, read by key for the members' source chunks.</param>
    /// <param name="guards">The retrieval guards reports have to pass, in the order they run.</param>
    /// <param name="logger">Optional; absent means no diagnostics, not a failure.</param>
    public GraphGlobalSearchBehavior(
        IChatClient chatClient,
        GraphRagGlobalSearchOptions options,
        GraphChunkStore chunkStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IGraphStore graphStore,
        IVectorStore documentStore,
        IEnumerable<IRetrievalGuard> guards,
        ILogger<GraphGlobalSearchBehavior>? logger = null)
        : this(chatClient, options, chunkStore, embedder, embeddingPurpose: null, graphStore, documentStore, guards, logger)
    {
    }

    /// <summary>
    /// Creates the behaviour with the registered guards and the embedding purpose hook (#888): the
    /// query embeds as <see cref="EmbeddingPurpose.Query"/>, a HyDE override as
    /// <see cref="EmbeddingPurpose.Document"/>.
    /// </summary>
    /// <param name="chatClient">Writes the map and reduce answers.</param>
    /// <param name="options">Batch size, candidate count and the optional chat client override.</param>
    /// <param name="chunkStore">The graph's own vector store, holding community reports.</param>
    /// <param name="embedder">Embeds the query for the report fetch.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="graphStore">Where communities and their current reports live.</param>
    /// <param name="documentStore">The document store the guards read.</param>
    /// <param name="guards">The retrieval guards run over community reports.</param>
    /// <param name="logger">Optional; absent means no diagnostics, not a failure.</param>
    public GraphGlobalSearchBehavior(
        IChatClient chatClient,
        GraphRagGlobalSearchOptions options,
        GraphChunkStore chunkStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        IGraphStore graphStore,
        IVectorStore documentStore,
        IEnumerable<IRetrievalGuard> guards,
        ILogger<GraphGlobalSearchBehavior>? logger)
    {
        ArgumentNullException.ThrowIfNull(graphStore);
        ArgumentNullException.ThrowIfNull(documentStore);
        ArgumentNullException.ThrowIfNull(guards);

        this.chatClient = chatClient;
        this.options = options;
        this.chunkStore = chunkStore;
        this.embedder = embedder;
        this.embeddingPurpose = embeddingPurpose;
        this.graphStore = graphStore;
        guard = new GraphContextGuard(guards, documentStore, (ILogger?)logger ?? NullLogger.Instance);
    }

    /// <summary>The retrieval guards community reports are checked against; empty when none.</summary>
    internal IReadOnlyList<IRetrievalGuard> Guards => guard.Guards;

    private const int DefaultBatchSize = 5;

    /// <summary>Community reports fetched when the handed-down candidate set holds none.</summary>
    private const int DefaultReportCandidates = 50;

    /// <summary>The metadata key and value community reports are tagged with at ingestion.</summary>
    private const string GraphTypeKey = "graph_type";
    private const string CommunityReportKind = "community_report";

    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        var results = await next(ctx, ct).ConfigureAwait(false);
        var (handedDown, otherResults) = PartitionResults(results);

        var communityReports = handedDown.Count > 0
            ? await CheckReportsAsync(handedDown, ct).ConfigureAwait(false)
            : [];

        // Also when every handed-down report was left out: a legacy chunk of a community that is
        // gone must not stop global search while the chunk store holds current reports. Stale
        // chunks can rank above every current report and fill the bound, so while nothing fetched
        // survives the check and the store returned all that was asked for, ask for twice as many.
        var fetched = false;
        var limit = options.GlobalReportCandidates ?? DefaultReportCandidates;
        while (communityReports.Count == 0)
        {
            var stored = await FetchCommunityReports(ctx, next, limit, ct).ConfigureAwait(false);
            fetched = true;
            if (stored.Count == 0)
            {
                break;
            }

            communityReports = await CheckReportsAsync(stored, ct).ConfigureAwait(false);
            if (stored.Count < limit || limit == int.MaxValue)
            {
                break;
            }

            limit = limit > int.MaxValue / 2 ? int.MaxValue : limit * 2;
        }

        if (communityReports.Count == 0)
            return handedDown.Count == 0 ? results : otherResults.AsReadOnly();

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.graphrag.search");
        activity?.SetRagNetTag("ragnet.graphrag.search.mode", "global");
        activity?.SetRagNetTag("ragnet.graphrag.community.count", communityReports.Count);
        activity?.SetRagNetTag("ragnet.graphrag.community.refetched", fetched);

        var synthesized = await MapReduce(ctx, communityReports, ct).ConfigureAwait(false);
        return PrependSynthesized(synthesized, otherResults);
    }

    /// <summary>
    /// Re-enters the retrieval pipeline asking only for community reports.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what made the behavior reachable at all.</b> Global search is map-reduce over
    /// community reports, and it partitions them out of whatever the retrieval underneath happened
    /// to return — but a corpus produces a few hundred long, general, multi-entity reports against
    /// tens of thousands of short, specific entity and article chunks, and nothing reserved the
    /// reports a slot. Over a sixty-article slice not one appeared in a dense top-500: the map
    /// phase never ran, and the behavior returned its input untouched while looking as though it
    /// had worked. Expecting a general-purpose dense retriever to surface reports among all that is
    /// a category error — a search defined over community reports should ask for community reports.
    /// </para>
    /// <para>
    /// <b>It uses the seams that already exist rather than taking a vector store of its own.</b>
    /// <c>RetrievalOptions.MetadataFilter</c> is already carried through the pipeline and already
    /// applied by the store, so the fetch is the caller's own retrieval with one filter added —
    /// exactly what a caller had to write by hand to reach this behavior before. Any filter the
    /// caller set is preserved; only the graph-type key is imposed, because a global search that
    /// declined to look at community reports would have nothing to reduce.
    /// </para>
    /// <para>
    /// It costs a second pass through the downstream pipeline, which is why it is conditional: a
    /// candidate set that already contains a report never triggers it.
    /// </para>
    /// </remarks>
    private async Task<List<SearchResult>> FetchCommunityReports(
        RetrievalContext ctx,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next,
        int limit,
        CancellationToken ct)
    {
        // Asks the store that holds community reports, rather than re-entering the caller's pipeline
        // with a filter (#247). Since the graph's chunks moved to their own store, that second pass
        // could only ever come back empty — global search would have stopped working, silently,
        // exactly as it did before GlobalReportCandidates existed.
        //
        // It is also strictly cheaper: no second trip through the downstream behaviours, and no
        // reliance on the document store applying a MetadataFilter it no longer has anything to
        // apply it to.
        var reports = await GraphChunkSearch.SearchAsync(
            chunkStore,
            embedder,
            embeddingPurpose,
            ctx,
            CommunityReportKind,
            limit,
            ct).ConfigureAwait(false);

        _ = next;
        return [.. reports];
    }

    /// <summary>
    /// Keeps the reports whose community holds a current report, run through the guards when any
    /// are registered.
    /// </summary>
    /// <param name="reports">Candidate report chunks.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The reports to map, each carrying its community's current report.</returns>
    private Task<List<SearchResult>> CheckReportsAsync(List<SearchResult> reports, CancellationToken ct) =>
        guard.IsActive ? GuardReportsAsync(reports, ct) : CurrentReportsAsync(reports, ct);

    /// <summary>Keeps only the reports the caller's retrieval guards permit (#1111).</summary>
    /// <remarks>
    /// <para>
    /// A report chunk names its community by id. The community's members and the relationships
    /// between them lead back to the document chunks the report was written from, and the report
    /// is kept only if every one of them survives the guards: one denied source hides the whole
    /// report.
    /// </para>
    /// <para>
    /// <b>The text mapped is the community's current report</b>, taken once per community, not the
    /// chunk's text; see the comment in the body. A chunk naming no community the store holds is
    /// left out, because nothing can be checked for it.
    /// </para>
    /// <para>
    /// <b>The report and its sources must be read at one state.</b> The report is read first and
    /// its members' sources after. A removal landing between the two drops the report and the
    /// removed sources together, and the sources left could pass a report written from the removed
    /// ones. So the communities are read again after the sources, and a report is mapped only if
    /// it is still the community's report. A removal after that second read is judged with the
    /// sources as they were, which still include the removed ones (#1112).
    /// </para>
    /// </remarks>
    /// <param name="reports">Candidate report chunks.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The permitted reports, with their text as the guards left it.</returns>
    private async Task<List<SearchResult>> GuardReportsAsync(List<SearchResult> reports, CancellationToken ct)
    {
        var communities = await LoadCommunitiesAsync(reports, ct).ConfigureAwait(false);
        if (communities.Count == 0)
        {
            guard.ReportUncheckable("global", reports.Count);
            return [];
        }

        var candidates = SelectCurrentReports(reports, communities, out var unknown);
        var chosen = candidates.ConvertAll(c => c.Community);
        var provenance = await GraphProvenance.LoadAsync(guard, graphStore, [], [], chosen, ct).ConfigureAwait(false);

        var unchanged = await LoadCommunitiesAsync(reports, ct).ConfigureAwait(false);
        var changed = candidates.RemoveAll(c =>
            !unchanged.TryGetValue(c.Community.Id, out var now)
            || now.Generation != c.Community.Generation
            || !string.Equals(now.ReportSummary, c.Community.ReportSummary, StringComparison.Ordinal)
            || !now.MemberEntities.SequenceEqual(c.Community.MemberEntities, GraphNames.Comparer));

        var kept = guard.Admit(
            candidates,
            c => provenance.JudgeCommunity(c.Community),
            c => c.Community.ReportSummary!,
            (c, text) => (c.Report with { Chunk = c.Report.Chunk with { Text = text } }, c.Community),
            out var uncheckable);

        guard.ReportUncheckable("global", uncheckable + unknown + changed);
        return kept.ConvertAll(k => k.Report);
    }

    /// <summary>Replaces each report chunk's text with its community's current report.</summary>
    /// <remarks>
    /// <para>
    /// The unguarded counterpart of <see cref="GuardReportsAsync"/>, and the reason this behaviour
    /// reads the graph store with no guard registered (#1112). Removing a document drops the
    /// reports of the communities it touched, but their chunks stay in the chunk store until the
    /// next detection run replaces the set: the store deletes by document id only, and the set
    /// shares one. Without this check global search would keep quoting a report about a deleted
    /// document.
    /// </para>
    /// <para>
    /// A chunk whose community holds no report, or no longer exists, is left out. Chunks written
    /// before #1112 under other document ids are handled the same way.
    /// </para>
    /// </remarks>
    /// <param name="reports">Candidate report chunks.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>One chunk per community that holds a report, carrying that report.</returns>
    private async Task<List<SearchResult>> CurrentReportsAsync(List<SearchResult> reports, CancellationToken ct)
    {
        var communities = await LoadCommunitiesAsync(reports, ct).ConfigureAwait(false);
        var candidates = SelectCurrentReports(reports, communities, out _);
        return candidates.ConvertAll(
            c => c.Report with { Chunk = c.Report.Chunk with { Text = c.Community.ReportSummary! } });
    }

    /// <summary>Reads the communities the report chunks name, in one store call.</summary>
    /// <param name="reports">Candidate report chunks.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The communities the store holds, by id.</returns>
    private async Task<Dictionary<int, Community>> LoadCommunitiesAsync(
        List<SearchResult> reports, CancellationToken ct)
    {
        var ids = new HashSet<int>();
        foreach (var report in reports)
        {
            if (CommunityIdOf(report) is { } id)
            {
                _ = ids.Add(id);
            }
        }

        var communities = new Dictionary<int, Community>();
        if (ids.Count > 0)
        {
            foreach (var community in await graphStore.GetCommunitiesAsync(ids, ct).ConfigureAwait(false))
            {
                communities[community.Id] = community;
            }
        }

        return communities;
    }

    /// <summary>Pairs each report chunk with the community it names, once per community.</summary>
    /// <remarks>
    /// <para>
    /// A chunk pairs only with a community of its own generation (#1129). Detection renumbers
    /// communities on every run, so a chunk of an earlier run can name the id of an unrelated
    /// community now, and its vector would rank that community's report on the old text's score.
    /// A chunk written before generations pairs only with a community written before them.
    /// </para>
    /// <para>
    /// The report text comes from the community as it stands, not from the chunk. A chunk can be
    /// stale: detection renumbers communities on every run and old report chunks stay in the chunk
    /// store (#1112). It can also have been redacted already by a guard further down the pipeline.
    /// Taking the current report, once per community, means the text sent to the model is exactly
    /// the text the members and their relationships are judged for.
    /// </para>
    /// </remarks>
    /// <param name="reports">Candidate report chunks, in order.</param>
    /// <param name="communities">The communities the chunks name, by id.</param>
    /// <param name="unknown">How many chunks named no community holding a report.</param>
    /// <returns>Each named community once, with the first chunk that named it.</returns>
    private static List<(SearchResult Report, Community Community)> SelectCurrentReports(
        List<SearchResult> reports, Dictionary<int, Community> communities, out int unknown)
    {
        var candidates = new List<(SearchResult Report, Community Community)>();
        var taken = new HashSet<int>();
        unknown = 0;
        foreach (var report in reports)
        {
            if (CommunityIdOf(report) is { } id && communities.TryGetValue(id, out var community)
                && ReportPublication.GenerationOf(report.Chunk) == community.Generation
                && !string.IsNullOrEmpty(community.ReportSummary))
            {
                if (taken.Add(id))
                {
                    candidates.Add((report, community));
                }
            }
            else
            {
                unknown++;
            }
        }

        return candidates;
    }

    /// <summary>Reads the community id a report chunk was tagged with at ingestion.</summary>
    /// <param name="report">A report chunk.</param>
    /// <returns>The id, or <see langword="null"/> when the chunk carries none.</returns>
    private static int? CommunityIdOf(SearchResult report) =>
        report.Chunk.Metadata.TryGetValue("community_id", out var raw)
        && int.TryParse(raw.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;

    private static (List<SearchResult> Communities, List<SearchResult> Others) PartitionResults(
        IReadOnlyList<SearchResult> results)
    {
        var communities = new List<SearchResult>();
        var others = new List<SearchResult>();

        for (var i = 0; i < results.Count; i++)
        {
            if (results[i].Chunk.Metadata.TryGetValue(GraphTypeKey, out var gt)
                && gt == CommunityReportKind)
            {
                communities.Add(results[i]);
            }
            else
            {
                others.Add(results[i]);
            }
        }

        return (communities, others);
    }

    private async Task<string> MapReduce(
        RetrievalContext ctx, List<SearchResult> communityReports, CancellationToken ct)
    {
        var shuffled = ShuffleDeterministic(communityReports, ctx.Query);
        var batches = BatchReports(shuffled);
        var client = options.GlobalChatClient ?? chatClient;

        var partialAnswers = await MapPhase(ctx, batches, client, ct).ConfigureAwait(false);
        return await ReducePhase(ctx, partialAnswers, client, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Shuffles the reports in an order that depends on the query and on nothing else — the same
    /// query over the same reports gives the same order in every process, forever.
    /// </summary>
    /// <remarks>
    /// <b>It seeded from <c>string.GetHashCode</c> until #241, and that was random per process.</b>
    /// .NET randomises string hash codes at process start by design, so the "deterministic" shuffle
    /// produced a different report order — and therefore different map prompts and a different
    /// synthesised answer — on every run of the same query at temperature 0, and nothing keyed on
    /// those prompts could ever be replayed. The seed is now FNV-1a over the query's UTF-16 code
    /// units, which is a pure function of the text; <see cref="StableSeed"/> is internal so a test
    /// can pin one query's order across processes.
    /// </remarks>
    private static List<SearchResult> ShuffleDeterministic(List<SearchResult> reports, string query)
    {
        var rng = new Random(StableSeed(query));
        return [.. reports.OrderBy(_ => rng.Next())];
    }

    /// <summary>FNV-1a (32-bit) over the query's UTF-16 code units: the same value in every process.</summary>
    internal static int StableSeed(string query)
    {
        const uint OffsetBasis = 2166136261;
        const uint Prime = 16777619;

        var hash = OffsetBasis;
        foreach (var c in query)
        {
            hash ^= c;
            hash *= Prime;
        }

        return unchecked((int)hash);
    }

    private List<List<SearchResult>> BatchReports(List<SearchResult> shuffled)
    {
        var batchSize = options.GlobalBatchSize ?? DefaultBatchSize;
        var batches = new List<List<SearchResult>>();
        for (var i = 0; i < shuffled.Count; i += batchSize)
            batches.Add(shuffled.GetRange(i, Math.Min(batchSize, shuffled.Count - i)));
        return batches;
    }

    private static async Task<List<string>> MapPhase(
        RetrievalContext ctx, List<List<SearchResult>> batches, IChatClient client, CancellationToken ct)
    {
        var partialAnswers = new List<string>(batches.Count);

        for (var i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            var batchTexts = string.Join("\n\n", BuildBatchTexts(batch));
            var prompt = $"Given these community summaries, answer the question: {ctx.Query}\n\nCommunity summaries:\n{batchTexts}";

            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, prompt)],
                cancellationToken: ct).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(response.Text))
                partialAnswers.Add(response.Text);
        }

        return partialAnswers;
    }

    private static List<string> BuildBatchTexts(List<SearchResult> batch)
    {
        var texts = new List<string>(batch.Count);
        for (var j = 0; j < batch.Count; j++)
            texts.Add(batch[j].Chunk.Text);
        return texts;
    }

    private static async Task<string> ReducePhase(
        RetrievalContext ctx, List<string> partialAnswers, IChatClient client, CancellationToken ct)
    {
        var reducePrompt = $"Combine these partial answers into a comprehensive final answer:\n\nQuestion: {ctx.Query}\n\nPartial answers:\n{string.Join("\n\n", partialAnswers)}";
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, reducePrompt)],
            cancellationToken: ct).ConfigureAwait(false);

        return response.Text ?? string.Empty;
    }

    private static IReadOnlyList<SearchResult> PrependSynthesized(string synthesizedText, List<SearchResult> others)
    {
        var synthesizedResult = new SearchResult
        {
            Chunk = new TextChunk
            {
                Text = synthesizedText,
                DocumentId = new DocumentId("graph-global-search"),
                ChunkIndex = -1,
                Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
                {
                    ["graph_type"] = "global_answer",
                },
            },
            Score = 1.0,
        };

        var final = new List<SearchResult>(others.Count + 1) { synthesizedResult };
        final.AddRange(others);
        return final.AsReadOnly();
    }
}
