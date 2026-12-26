using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;

namespace Rag.NET.GraphRag.LocalSearch;

/// <summary>
/// Microsoft's local search: select entities by embedding similarity, collect everything the graph
/// attaches to them, assemble a context window under a token budget, answer from it.
/// </summary>
/// <remarks>
/// <para>
/// The five collection steps below are step 3 of the 2026-03-30 design, which never shipped. See
/// <c>docs/plans/2026-08-18-graphrag-local-search-microsoft-spec.md</c> for the reading of upstream
/// this follows and for the deviations it cannot avoid.
/// </para>
/// <para>
/// Every store read is a batch over the whole selection rather than a loop over it. Per-entity
/// reads would be twenty round trips per query against a graph the size of MultiHop-RAG's, which is
/// the shape of cost #300 removed from ingestion and should not reappear at query time.
/// </para>
/// </remarks>
public sealed partial class GraphRagSearch : IGraphRagSearch
{
    private readonly IGraphStore _graphStore;
    private readonly GraphChunkStore _chunkStore;
    private readonly IVectorStore _documentStore;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly EmbeddingPurposeOptions? _embeddingPurpose;
    private readonly IChatClient _chatClient;
    private readonly LocalSearchContextOptions _options;
    private readonly LocalSearchContextBuilder _builder;
    private readonly GraphContextGuard _guard;
    private readonly ILogger _logger;

    /// <summary>Creates the search, running no retrieval guards over graph context.</summary>
    /// <remarks>
    /// Kept for callers that construct the search by hand. <c>UseGraphRag</c> uses the overload
    /// that takes the registered guards; an instance built with this one shows every graph item
    /// to every caller, whatever guards the container holds.
    /// </remarks>
    /// <param name="graphStore">Where entities, relationships and communities live.</param>
    /// <param name="chunkStore">The graph's own vector store, holding entity chunks (#247).</param>
    /// <param name="documentStore">The document store, read by key for source chunks.</param>
    /// <param name="embedder">Embeds the query for entity selection.</param>
    /// <param name="chatClient">Generates the answer.</param>
    /// <param name="options">Budget and ranking settings.</param>
    /// <param name="logger">Optional; absent means no diagnostics, not a failure.</param>
    public GraphRagSearch(
        IGraphStore graphStore,
        GraphChunkStore chunkStore,
        IVectorStore documentStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IChatClient chatClient,
        LocalSearchContextOptions options,
        ILogger<GraphRagSearch>? logger = null)
        : this(graphStore, chunkStore, documentStore, embedder, chatClient, options, Array.Empty<IRetrievalGuard>(), logger)
    {
    }

    /// <summary>Creates the search, checking graph context against the given retrieval guards.</summary>
    /// <remarks>
    /// With at least one guard, an entity, relationship or community reaches the context only if
    /// every document chunk it was extracted from survives the guards, and its text is what the
    /// guards left of it (#1111). An item whose sources cannot be read is left out. With none,
    /// nothing is checked and no extra reads happen.
    /// </remarks>
    /// <param name="graphStore">Where entities, relationships and communities live.</param>
    /// <param name="chunkStore">The graph's own vector store, holding entity chunks (#247).</param>
    /// <param name="documentStore">The document store, read by key for source chunks.</param>
    /// <param name="embedder">Embeds the query for entity selection.</param>
    /// <param name="chatClient">Generates the answer.</param>
    /// <param name="options">Budget and ranking settings.</param>
    /// <param name="guards">The retrieval guards graph context has to pass, in the order they run.</param>
    /// <param name="logger">
    /// <see langword="null"/> means no diagnostics, not a failure. Required rather than defaulted, so
    /// a positional <see langword="null"/> logger passed to the overload without guards still binds to it.
    /// </param>
    public GraphRagSearch(
        IGraphStore graphStore,
        GraphChunkStore chunkStore,
        IVectorStore documentStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IChatClient chatClient,
        LocalSearchContextOptions options,
        IEnumerable<IRetrievalGuard> guards,
        ILogger<GraphRagSearch>? logger)
        : this(graphStore, chunkStore, documentStore, embedder, embeddingPurpose: null, chatClient, options, guards, logger)
    {
    }

    /// <summary>
    /// Creates the search with the registered guards and the embedding purpose hook (#888): the
    /// query embeds as <see cref="EmbeddingPurpose.Query"/> for entity selection.
    /// </summary>
    /// <param name="graphStore">Where entities, relationships and communities live.</param>
    /// <param name="chunkStore">The graph's own vector store, holding entity chunks.</param>
    /// <param name="documentStore">The document store, read by key for source chunks.</param>
    /// <param name="embedder">Embeds the query for entity selection.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="chatClient">Generates the answer.</param>
    /// <param name="options">Budget and ranking settings.</param>
    /// <param name="guards">The retrieval guards run over graph context.</param>
    /// <param name="logger">Optional; absent means no diagnostics, not a failure.</param>
    public GraphRagSearch(
        IGraphStore graphStore,
        GraphChunkStore chunkStore,
        IVectorStore documentStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        IChatClient chatClient,
        LocalSearchContextOptions options,
        IEnumerable<IRetrievalGuard> guards,
        ILogger<GraphRagSearch>? logger)
    {
        _graphStore = graphStore ?? throw new ArgumentNullException(nameof(graphStore));
        _chunkStore = chunkStore ?? throw new ArgumentNullException(nameof(chunkStore));
        _documentStore = documentStore ?? throw new ArgumentNullException(nameof(documentStore));
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        _embeddingPurpose = embeddingPurpose;
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(guards);
        _builder = new LocalSearchContextBuilder(options);
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _guard = new GraphContextGuard(guards, documentStore, _logger);
    }

    /// <summary>The retrieval guards graph context is checked against; empty when none.</summary>
    internal IReadOnlyList<IRetrievalGuard> Guards => _guard.Guards;

    /// <inheritdoc/>
    public Task<LocalSearchContext> BuildLocalContextAsync(
        string query, CancellationToken cancellationToken = default) =>
        BuildLocalContextAsync(query, [], cancellationToken);

    /// <inheritdoc/>
    public async Task<LocalSearchContext> BuildLocalContextAsync(
        string query, IReadOnlyList<ConversationTurn> history, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(history);

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.graphrag.search");
        activity?.SetRagNetTag("ragnet.graphrag.search.mode", "local");

        var foldedQuery = FoldHistoryIntoQuery(query, history);
        var entities = await SelectEntitiesAsync(foldedQuery, cancellationToken).ConfigureAwait(false);
        activity?.SetRagNetTag("ragnet.graphrag.entity.count", entities.Count);

        if (entities.Count == 0)
        {
            LogNoEntitiesMatched(_logger, query);
            return _builder.Build(new LocalSearchInputs
            {
                SelectedEntities = [],
                ConversationHistory = history,
            });
        }

        var inputs = await CollectAsync(entities, cancellationToken).ConfigureAwait(false);
        var context = _builder.Build(inputs with { ConversationHistory = history });

        activity?.SetRagNetTag("ragnet.graphrag.context.tokens", context.TokenCount);
        activity?.SetRagNetTag("ragnet.graphrag.context.relationships", context.Relationships.Rendered);
        activity?.SetRagNetTag("ragnet.graphrag.context.sources", context.Sources.Rendered);
        return context;
    }

    /// <inheritdoc/>
    public Task<LocalSearchAnswer> LocalSearchAsync(
        string query, CancellationToken cancellationToken = default) =>
        LocalSearchAsync(query, [], cancellationToken);

    /// <inheritdoc/>
    public async Task<LocalSearchAnswer> LocalSearchAsync(
        string query, IReadOnlyList<ConversationTurn> history, CancellationToken cancellationToken = default)
    {
        // An uncapped call scope, or the caller's, so UseCallBudgets with Strict lets this through (#1106).
        using var budget = LlmCallScope.BeginUncapped();
        var context = await BuildLocalContextAsync(query, history, cancellationToken).ConfigureAwait(false);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, LocalSearchPrompt.Build(context.Text, _options.ResponseType)),
            new(ChatRole.User, query),
        };

        var response = await _chatClient
            .GetResponseAsync(messages, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return new LocalSearchAnswer(response.Text ?? string.Empty, context);
    }

    /// <summary>Folds recent user questions onto the query, as upstream does before entity selection.</summary>
    /// <remarks>
    /// <para>
    /// Spec §9.5. A follow-up question ("and who signed it?") embeds to almost nothing on its own; the
    /// preceding questions are what make it match an entity. Deliberately a different path from the
    /// rendered history section — these turns steer selection whether or not they are shown to the
    /// model, and they are user turns even when the section renders assistant turns too.
    /// </para>
    /// <para>
    /// <b>The most recent questions, newest first</b> — <c>get_user_turns</c> walks the history
    /// reversed and appends. Note that this disagrees with the rendered section, which keeps the
    /// <i>oldest</i> pairs because its caller passes <c>recency_bias=False</c>. Both are upstream's
    /// behaviour in the same call; they are not made consistent here.
    /// </para>
    /// </remarks>
    /// <param name="query">The user's question.</param>
    /// <param name="history">The conversation so far, oldest turn first.</param>
    /// <returns>
    /// <paramref name="query"/> with up to <see cref="LocalSearchContextOptions.ConversationHistoryMaxTurns"/>
    /// preceding user questions appended, most recent first.
    /// </returns>
    private string FoldHistoryIntoQuery(string query, IReadOnlyList<ConversationTurn> history)
    {
        if (history.Count == 0 || _options.ConversationHistoryMaxTurns == 0)
        {
            return query;
        }

        var questions = new List<string>();
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role != ConversationRole.User)
            {
                continue;
            }

            questions.Add(history[i].Content);
            if (questions.Count >= _options.ConversationHistoryMaxTurns)
            {
                break;
            }
        }

        return questions.Count == 0 ? query : query + "\n" + string.Join("\n", questions);
    }

    /// <summary>Selects the entities the query maps to, most similar first.</summary>
    /// <remarks>
    /// <para>
    /// Searches entity-description embeddings in the graph's own chunk store, asking for
    /// <see cref="LocalSearchContextOptions.TopKEntities"/> ×
    /// <see cref="LocalSearchContextOptions.EntityOversampleScaler"/> hits — and, like upstream,
    /// <b>does not truncate back</b>, so the default returns up to 20 entities for a top-k of 10.
    /// </para>
    /// <para>
    /// The hit is not the entity. Entity chunks are written per document, so one carries the
    /// description that document's extraction produced; the merged row — the union of source chunks
    /// and the description assembled across every document mentioning it — exists only in the graph
    /// store. So the hits give the names and the order, and the store gives the entities.
    /// </para>
    /// </remarks>
    /// <param name="query">The user's question.</param>
    /// <param name="ct">Cancels the embedding call and the searches.</param>
    /// <returns>The selected entities, in similarity order.</returns>
    private async Task<IReadOnlyList<GraphEntity>> SelectEntitiesAsync(string query, CancellationToken ct)
    {
        var topK = _options.TopKEntities * _options.EntityOversampleScaler;
        var embeddings = await _embedder.EmbedAsync([query], EmbeddingPurpose.Query, _embeddingPurpose, ct)
            .ConfigureAwait(false);

        var hits = await _chunkStore.Store.SearchAsync(
            embeddings[0].Vector,
            new SearchOptions
            {
                TopK = topK,
                MetadataFilter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
                {
                    [GraphChunkSearch.GraphTypeKey] = "entity",
                },
            },
            ct).ConfigureAwait(false);

        var names = NamesInHitOrder(hits);
        if (names.Count == 0)
        {
            return [];
        }

        var entities = await _graphStore.GetEntitiesAsync(names, ct).ConfigureAwait(false);
        return InSelectionOrder(names, entities);
    }

    /// <summary>Reads entity names off the hits, keeping search order and dropping repeats.</summary>
    /// <remarks>
    /// Repeats are expected, not exceptional: one entity mentioned in five documents has five entity
    /// chunks, all matching a query about it. Keeping the first is what makes the selection ten to
    /// twenty distinct entities rather than one entity five times.
    /// </remarks>
    /// <param name="hits">Search results over entity chunks.</param>
    /// <returns>Distinct entity names, most similar first.</returns>
    private static List<string> NamesInHitOrder(IReadOnlyList<SearchResult> hits)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(hits.Count);

        for (var i = 0; i < hits.Count; i++)
        {
            if (hits[i].Chunk.Metadata.TryGetValue("graph_entity_name", out var name) &&
                name.ToString() is { Length: > 0 } value &&
                seen.Add(value))
            {
                names.Add(value);
            }
        }

        return names;
    }

    /// <summary>Puts fetched entities back into the order the search returned their names in.</summary>
    /// <remarks>
    /// The store returns rows in whatever order its query produced, and selection order is
    /// load-bearing twice over downstream: it is the entity table's order, and it is the primary
    /// sort key for source chunks. A name with no row — deleted since the chunk was written — is
    /// skipped.
    /// </remarks>
    /// <param name="names">Names in selection order.</param>
    /// <param name="entities">Entities in store order.</param>
    /// <returns>The entities in selection order.</returns>
    private static List<GraphEntity> InSelectionOrder(
        List<string> names, IReadOnlyList<GraphEntity> entities)
    {
        var byName = new Dictionary<string, GraphEntity>(entities.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < entities.Count; i++)
        {
            byName[entities[i].Name] = entities[i];
        }

        var ordered = new List<GraphEntity>(names.Count);
        for (var i = 0; i < names.Count; i++)
        {
            if (byName.TryGetValue(names[i], out var entity))
            {
                ordered.Add(entity);
            }
        }

        return ordered;
    }

    /// <summary>Fetches everything the selected entities reach.</summary>
    /// <param name="entities">Selected entities, in selection order.</param>
    /// <param name="ct">Cancels the store reads.</param>
    /// <returns>The builder's inputs.</returns>
    private async Task<LocalSearchInputs> CollectAsync(
        IReadOnlyList<GraphEntity> entities, CancellationToken ct)
    {
        var names = new List<string>(entities.Count);
        for (var i = 0; i < entities.Count; i++)
        {
            names.Add(entities[i].Name);
        }

        var relationships = await _graphStore.GetRelationshipsAsync(names, ct).ConfigureAwait(false);
        var communities = await _graphStore
            .GetCommunitiesForEntitiesAsync(names, ct).ConfigureAwait(false);
        var degrees = await _graphStore
            .GetDegreesAsync(DegreeSubjects(names, relationships), ct).ConfigureAwait(false);
        var inputs = new LocalSearchInputs
        {
            SelectedEntities = entities,
            Relationships = relationships,
            Communities = communities,
            EntityDegrees = degrees,
        };

        if (_guard.IsActive)
        {
            return await GuardAsync(inputs, ct).ConfigureAwait(false);
        }

        var sourceChunks = await FetchSourceChunksAsync(entities, ct).ConfigureAwait(false);
        return inputs with { SourceChunks = sourceChunks };
    }

    /// <summary>Keeps only the graph context the caller's retrieval guards permit (#1111).</summary>
    /// <remarks>
    /// <para>
    /// An entity is shown only if every one of its source chunks survives the guards. A
    /// relationship is judged by its own source chunks, or, when it recorded none, by both
    /// endpoints: the chunk it came from mentions both, so it is among each endpoint's sources. A
    /// community is shown only if every member is. Each kept item's text then goes through the
    /// guards too, and the Sources section is built from the permitted, redacted chunks.
    /// </para>
    /// <para>
    /// One extra batch read of the entities the selection does not hold (out-of-network endpoints
    /// and community members), and one batch chunk lookup for every source of everything collected.
    /// </para>
    /// </remarks>
    /// <param name="inputs">Everything collected for the selected entities.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The inputs with every item the guards do not permit removed.</returns>
    private async Task<LocalSearchInputs> GuardAsync(LocalSearchInputs inputs, CancellationToken ct)
    {
        var provenance = await GraphProvenance.LoadAsync(
            _guard, _graphStore, inputs.SelectedEntities, inputs.Relationships, inputs.Communities, ct)
            .ConfigureAwait(false);

        var entities = _guard.Admit(
            inputs.SelectedEntities, provenance.JudgeEntity,
            e => e.Description, (e, text) => e with { Description = text }, out var hiddenEntities);
        var relationships = _guard.Admit(
            inputs.Relationships, provenance.JudgeRelationship,
            r => r.Description, (r, text) => r with { Description = text }, out var hiddenRelationships);
        var communities = _guard.Admit(
            inputs.Communities, provenance.JudgeCommunity,
            c => c.ReportSummary ?? string.Empty, (c, text) => c with { ReportSummary = text }, out var hiddenCommunities);

        _guard.ReportUncheckable("local", hiddenEntities + hiddenRelationships + hiddenCommunities);

        // The Sources section is the permitted entities' own chunks, as the guards left them.
        var chunks = new Dictionary<string, TextChunk>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            foreach (var id in entity.SourceChunkIds)
            {
                chunks[id] = provenance.Sources.Permitted[id];
            }
        }

        return inputs with
        {
            SelectedEntities = entities,
            Relationships = relationships,
            Communities = communities,
            SourceChunks = chunks,
        };
    }

    /// <summary>Names whose degree the relationship ranking needs.</summary>
    /// <remarks>
    /// Both endpoints of every candidate relationship, not just the selected entities — a
    /// relationship's rank is the sum of its two endpoints' degrees, and one of those endpoints is
    /// outside the selection for every out-of-network edge. Asking only about the selection would
    /// give every out-of-network relationship the same rank and flatten the ordering that decides
    /// which ones the model sees.
    /// </remarks>
    /// <param name="names">Selected entity names.</param>
    /// <param name="relationships">Candidate relationships.</param>
    /// <returns>Distinct names to ask degrees for.</returns>
    private static List<string> DegreeSubjects(
        List<string> names, IReadOnlyList<GraphRelationship> relationships)
    {
        var subjects = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < relationships.Count; i++)
        {
            _ = subjects.Add(relationships[i].SourceEntity);
            _ = subjects.Add(relationships[i].TargetEntity);
        }

        return [.. subjects];
    }

    /// <summary>Resolves the selected entities' provenance ids to the chunks they name.</summary>
    /// <remarks>
    /// Needs <see cref="IChunkLookup"/> on the document store, because these chunks are chosen by
    /// graph provenance and no query vector returns exactly them. A store without the capability
    /// leaves the Sources section empty — half the token budget — so it is logged once per query
    /// rather than left to be inferred from a short answer.
    /// </remarks>
    /// <param name="entities">Selected entities.</param>
    /// <param name="ct">Cancels the lookup.</param>
    /// <returns>Chunks by provenance id.</returns>
    private async Task<IReadOnlyDictionary<string, TextChunk>> FetchSourceChunksAsync(
        IReadOnlyList<GraphEntity> entities, CancellationToken ct)
    {
        var empty = new Dictionary<string, TextChunk>(StringComparer.Ordinal);

        if (_documentStore is not IChunkLookup { SupportsChunkLookup: true } lookup)
        {
            LogNoChunkLookup(_logger, _documentStore.GetType().Name);
            return empty;
        }

        var keys = new List<ChunkKey>();
        for (var i = 0; i < entities.Count; i++)
        {
            foreach (var id in entities[i].SourceChunkIds)
            {
                if (GraphChunkId.TryParse(id, out var key))
                {
                    keys.Add(key);
                }
            }
        }

        if (keys.Count == 0)
        {
            return empty;
        }

        var chunks = await lookup.GetChunksAsync(keys, ct).ConfigureAwait(false);
        for (var i = 0; i < chunks.Count; i++)
        {
            empty[GraphChunkId.Format(chunks[i])] = chunks[i];
        }

        return empty;
    }

    [LoggerMessage(
        EventId = 1236894401,
        EventName = "graphrag_local_search_no_entities",
        Level = LogLevel.Debug,
        Message = "Local search matched no entities for '{Query}', so its context is empty. The graph holds no entity chunks, or none passed the metadata filter")]
    private static partial void LogNoEntitiesMatched(ILogger logger, string query);

    [LoggerMessage(
        EventId = 1902337715,
        EventName = "graphrag_local_search_no_chunk_lookup",
        Level = LogLevel.Warning,
        Message = "The registered vector store {StoreType} cannot read chunks by key (IChunkLookup), so local search's Sources section is empty — half of its token budget goes unspent. See issue #318")]
    private static partial void LogNoChunkLookup(ILogger logger, string storeType);
}
