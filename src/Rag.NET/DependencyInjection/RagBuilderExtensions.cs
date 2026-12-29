using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.QueryTechniques.ContextualCompression;
using Rag.NET.Resilience;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.Storage;

namespace Rag.NET.DependencyInjection;

public static class RagBuilderExtensions
{
    /// <summary>
    /// Registers a <see cref="FederatedVectorStore"/> as the <see cref="IVectorStore"/>:
    /// searches fan out to every store added via
    /// <see cref="FederatedStoreBuilder.AddStore"/> and are merged with Reciprocal Rank
    /// Fusion; writes and deletes go to the primary store only
    /// (<see cref="FederatedStoreBuilder.WithPrimary"/>, default the first store).
    /// The rest of the pipeline (MMR, reranking, caching, …) composes unchanged.
    /// </summary>
    /// <remarks>
    /// This registration supersedes any prior <see cref="IVectorStore"/> registration
    /// (standard last-wins container semantics): do not combine with
    /// <c>UsePgVector</c>/<c>UseQdrant</c>-style calls — add those stores through the
    /// builder instead, e.g. <c>f.AddStore(_ =&gt; new PgVectorStore(...), "pg")</c>.
    /// Federation is dense-only: capability interfaces of the underlying stores
    /// (<c>IHybridSearchable</c>, <c>ICollectionManageable</c>, sparse search) are not
    /// federated and keep pointing at whatever registered them.
    /// <para>
    /// Persistent conversation memory: merged results carry RRF scores (roughly
    /// <c>0.033</c> at best for two stores), not similarity scores, so
    /// <see cref="FederatedVectorStore"/> declares
    /// <see cref="IScoreScaleAware"/> with <see cref="ScoreScale.OpaqueRanking"/>.
    /// <c>UsePersistentMemory</c> probes that and skips
    /// <c>PersistentMemoryOptions.MinScore</c> (default 0.7) rather than filtering every
    /// recall away: it injects the top <c>TopK</c> matches in rank order and warns once
    /// per memory instance. Recall works, but a minimum relevance cannot be enforced
    /// against a federated store — lower <c>TopK</c>, or point persistent memory at a
    /// dedicated similarity-scaled store when a real threshold matters.
    /// </para>
    /// </remarks>
    /// <param name="builder">The RAG builder.</param>
    /// <param name="configure">Configures the federated stores; at least 2 are required.</param>
    public static TBuilder UseFederatedSearch<TBuilder>(this TBuilder builder, Action<FederatedStoreBuilder> configure)
        where TBuilder : IRagBuilder
    {
        ArgumentNullException.ThrowIfNull(configure);

        var federationBuilder = new FederatedStoreBuilder();
        configure(federationBuilder);
        federationBuilder.Validate();

        builder.Services.AddSingleton<IVectorStore>(federationBuilder.Build);
        return builder;
    }

    /// <summary>
    /// Tells the embedding generator whether each call embeds a search query or a document (#888).
    /// Every Rag.NET call to the dense embedder names its <see cref="EmbeddingPurpose"/>, and
    /// <paramref name="hook"/> turns it into the <see cref="EmbeddingGenerationOptions"/> passed with
    /// the call: an <c>input_type</c> in <see cref="EmbeddingGenerationOptions.AdditionalProperties"/>,
    /// a <see cref="EmbeddingGenerationOptions.RawRepresentationFactory"/>, or whatever the
    /// provider's adapter reads. Without this call Rag.NET passes no options.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <paramref name="profile"/> is appended to the embedding model identity as
    /// <c>#purpose=&lt;profile&gt;</c>, so with embedding versioning on, <c>ReindexStaleAsync</c>
    /// re-embeds documents stored before the hook, or under another profile. Change the profile
    /// whenever documents would embed differently: a different hook, different options from it, or
    /// different prefixes on a <c>PrefixEmbeddingGenerator</c>, whose preset hook returns the same
    /// options whatever the prefixes are.
    /// </para>
    /// <para>
    /// The evaluators in Rag.NET.Evaluation and Rag.NET.Evaluation.Ragas compare like with like
    /// and call the embedder without a purpose, so their scores stay comparable with past runs.
    /// </para>
    /// <para>A second call replaces the first.</para>
    /// </remarks>
    /// <param name="builder">The RAG builder.</param>
    /// <param name="profile">A non-empty name for the mapping, without <c>#</c>.</param>
    /// <param name="hook">
    /// Returns the options for a purpose, or <see langword="null"/> for none. Rag.NET never changes
    /// the returned instance, so the hook may return one cached instance per purpose.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="profile"/> is empty, blank or contains <c>#</c>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="hook"/> is <see langword="null"/>.</exception>
    public static TBuilder UseEmbeddingPurpose<TBuilder>(
        this TBuilder builder,
        string profile,
        Func<EmbeddingPurpose, EmbeddingGenerationOptions?> hook)
        where TBuilder : IRagBuilder
    {
        var options = new EmbeddingPurposeOptions(profile, hook);
        builder.Services.Replace(ServiceDescriptor.Singleton(options));
        return builder;
    }

    /// <summary>
    /// Opt-in: inserts <see cref="ContextualCompressionRetrievalBehavior"/> into the retrieval pipeline
    /// so plain <c>RetrieveAsync</c> callers receive compressed text (not just <c>AskAsync</c>).
    /// Requires <c>UseContextualCompression</c> (from <c>Rag.NET.QueryTechniques</c>) to have been called first.
    /// </summary>
    /// <remarks>
    /// Inserted directly outside <see cref="RetrievalGuardBehavior"/>, so it runs after the guards and before
    /// reranking: it compresses every candidate the reranker gets. Use <c>AddRagNet</c> first so the retrieval pipeline builder
    /// is available in DI.
    /// </remarks>
    /// <param name="builder">The RAG builder.</param>
    public static TBuilder UseContextualCompressionInRetrieval<TBuilder>(this TBuilder builder)
        where TBuilder : IRagBuilder
    {
        if (!builder.Services.Any(d => d.ServiceType == typeof(IContextualCompressor)))
        {
            throw new InvalidOperationException(
                "UseContextualCompressionInRetrieval requires UseContextualCompression to be called first.");
        }

        // Add is itself idempotent, so the call-site guard this used to carry is gone: a layered
        // composition root reaching here twice inserts once and keeps the first position.
        builder.Services
            .RagRetrievalPipeline(nameof(UseContextualCompressionInRetrieval))
            .Add<ContextualCompressionRetrievalBehavior>(before: typeof(RetrievalGuardBehavior));

        return builder;
    }

    /// <summary>Sentinel service key marking that <c>UseCostBudgeting</c> has been applied.</summary>
    internal const string CostBudgetingAppliedKey = "ragnet.costbudget.applied";

    /// <summary>
    /// Wraps the registered <see cref="IChatClient"/> and/or
    /// <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c> with cost-tracking
    /// decorators: every call is gated on the configured daily/monthly spend limits
    /// (throwing <see cref="BudgetExceededException"/> once a limit is reached) and its
    /// token usage and cost — priced with the user-supplied
    /// <see cref="CostBudgetOptions"/> rates — are recorded to an <see cref="ICostLedger"/>.
    /// </summary>
    /// <remarks>
    /// The ledger defaults to the in-memory <see cref="InMemoryCostLedger"/> and is registered
    /// with <c>TryAdd</c>: an <see cref="ICostLedger"/> registered BEFORE this call (e.g. the
    /// persistent <c>UseSqliteCostLedger()</c> from the <c>Rag.NET.Storage.Sqlite</c> package,
    /// or a custom store) wins. The in-memory default resets when the process restarts, so
    /// spend limits are only enforced within a single process lifetime — a warning naming
    /// <c>UseSqliteCostLedger()</c> is logged when the default is used. Each registered surface
    /// is decorated; at least one must be registered before this call (same ordering rule
    /// as <c>UseRateLimiting</c>). A surface registered <b>afterwards</b> is not tracked, and no
    /// longer silently: resolving the RAG pipeline then throws an <see cref="InvalidOperationException"/>
    /// naming this method and the surface it missed. Half a budget — chat capped, ingestion
    /// uncapped — used to look exactly like a whole one (issue #195).
    /// Idempotent: repeated calls are no-ops keyed on a sentinel registration, so
    /// decorators never stack and the first configuration wins (same first-wins
    /// convention as <c>UseRateLimiting</c>). The budget gate is pre-call: every call
    /// admitted before a limit is reached runs to completion, so the overshoot can be
    /// several in-flight calls' worth under concurrency — parallel ingestion routinely has
    /// N embedding batches in flight — and limits should be sized with headroom for your
    /// concurrency level.
    /// </remarks>
    /// <param name="builder">The RAG builder.</param>
    /// <param name="configure">
    /// Configures the <see cref="CostBudgetOptions"/>; at least one of
    /// <see cref="CostBudgetOptions.DailyLimit"/>/<see cref="CostBudgetOptions.MonthlyLimit"/>
    /// is required.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no limit is configured, or when neither surface has an underlying
    /// registration to decorate. The ledger path is not part of these options — configure it
    /// via <c>UseSqliteCostLedger(dbPath)</c> from <c>Rag.NET.Storage.Sqlite</c> instead.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when a price or limit is negative.</exception>
    public static TBuilder UseCostBudgeting<TBuilder>(this TBuilder builder, Action<CostBudgetOptions> configure)
        where TBuilder : IRagBuilder
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new CostBudgetOptions();
        configure(options);
        ValidateCostBudgetOptions(options, nameof(configure));

        // Idempotence: repeated UseCostBudgeting must not stack decorators (first-wins,
        // mirroring UseRateLimiting). A sentinel key is used instead of probing for the
        // ICostLedger registration because a user-registered custom ledger would otherwise
        // read as "already applied" and silently skip decoration.
        if (ContainsServiceKey(builder.Services, CostBudgetingAppliedKey))
        {
            return builder;
        }

        bool trackChat = ServiceDecorationHelper.IsRegistered<IChatClient>(builder.Services);
        bool trackEmbedding = ServiceDecorationHelper.IsRegistered<IEmbeddingGenerator<string, Embedding<float>>>(builder.Services);
        if (!trackChat && !trackEmbedding)
        {
            throw new InvalidOperationException(
                "UseCostBudgeting found no IChatClient or IEmbeddingGenerator registration to decorate. " +
                "Register the underlying client/generator (provider registration, UseFallbackChain, …) " +
                "before calling UseCostBudgeting — decoration wraps whatever is registered at that point.");
        }

        builder.Services.AddKeyedSingleton<object>(CostBudgetingAppliedKey, (_, _) => new object());
        // TryAdd: an ICostLedger registered earlier (UseSqliteCostLedger from
        // Rag.NET.Storage.Sqlite, or a custom store) wins over the in-memory default. The
        // factory only runs when the default actually won, so the restart-reset warning
        // fires exactly when the in-memory ledger is the one gating the budget.
        builder.Services.TryAddSingleton<ICostLedger>(static sp =>
        {
            sp.GetService<ILogger<InMemoryCostLedger>>()?.LogWarning(
                "UseCostBudgeting is using the default in-memory cost ledger: recorded spend " +
                "resets when the process restarts, so daily/monthly limits are only enforced " +
                "within a single process lifetime. For a ledger that survives restarts, call " +
                "UseSqliteCostLedger() from the Rag.NET.Storage.Sqlite package before " +
                "UseCostBudgeting().");
            return new InMemoryCostLedger(sp.GetService<TimeProvider>());
        });

        TrackSurfaces(builder.Services, options, trackChat, trackEmbedding);

        return builder;
    }

    /// <summary>Decorates the registered surfaces, and claims both so the missing one is not silent.</summary>
    /// <param name="services">The collection being registered into.</param>
    /// <param name="options">The prices and limits the decorators enforce.</param>
    /// <param name="trackChat">Whether an <see cref="IChatClient"/> is there to decorate.</param>
    /// <param name="trackEmbedding">Whether an embedding generator is there to decorate.</param>
    /// <remarks>
    /// Both surfaces are claimed whether or not they are registered yet: a surface registered
    /// afterwards is not tracked, and an unmarked probe is how that is caught when the pipeline is
    /// resolved (issue #195).
    /// </remarks>
    private static void TrackSurfaces(
        IServiceCollection services,
        CostBudgetOptions options,
        bool trackChat,
        bool trackEmbedding)
    {
        var chatProbe = CompositionClaims.Claim<IChatClient>(services, nameof(UseCostBudgeting));
        var embeddingProbe = CompositionClaims.Claim<IEmbeddingGenerator<string, Embedding<float>>>(
            services, nameof(UseCostBudgeting));

        if (trackChat)
        {
            ServiceDecorationHelper.Decorate<IChatClient>(services, (inner, sp) =>
            {
                chatProbe.MarkApplied(sp);
                return new CostTrackingChatClient(inner, sp.GetRequiredService<ICostLedger>(), options,
                    sp.GetService<ILogger<CostTrackingChatClient>>());
            });
        }

        if (trackEmbedding)
        {
            ServiceDecorationHelper.Decorate<IEmbeddingGenerator<string, Embedding<float>>>(services, (inner, sp) =>
            {
                embeddingProbe.MarkApplied(sp);
                return new CostTrackingEmbeddingGenerator(inner, sp.GetRequiredService<ICostLedger>(), options,
                    sp.GetService<ILogger<CostTrackingEmbeddingGenerator>>());
            });
        }
    }

    private static void ValidateCostBudgetOptions(CostBudgetOptions options, string paramName)
    {
        if (options.DailyLimit is null && options.MonthlyLimit is null)
        {
            throw new InvalidOperationException(
                "UseCostBudgeting requires at least one limit: set CostBudgetOptions.DailyLimit " +
                "and/or CostBudgetOptions.MonthlyLimit.");
        }

        ThrowIfNegative(options.InputPricePerMTokens, nameof(CostBudgetOptions.InputPricePerMTokens), paramName);
        ThrowIfNegative(options.OutputPricePerMTokens, nameof(CostBudgetOptions.OutputPricePerMTokens), paramName);
        ThrowIfNegative(options.EmbeddingPricePerMTokens, nameof(CostBudgetOptions.EmbeddingPricePerMTokens), paramName);
        // A zero limit is allowed on purpose: it is an explicit kill switch (block all calls).
        ThrowIfNegative(options.DailyLimit ?? 0m, nameof(CostBudgetOptions.DailyLimit), paramName);
        ThrowIfNegative(options.MonthlyLimit ?? 0m, nameof(CostBudgetOptions.MonthlyLimit), paramName);
    }

    private static void ThrowIfNegative(decimal value, string propertyName, string paramName)
    {
        if (value < 0m)
        {
            throw new ArgumentOutOfRangeException(paramName, value,
                $"CostBudgetOptions.{propertyName} must not be negative.");
        }
    }

    /// <summary>Sentinel service key marking that <c>UseCallBudgets</c> has been applied.</summary>
    internal const string CallBudgetsAppliedKey = "ragnet.callbudget.applied";

    /// <summary>
    /// Wraps the registered <see cref="IChatClient"/> with <see cref="CallBudgetChatClient"/>, which
    /// caps chat calls and tokens per query and per document (#1106).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rag.NET opens an <see cref="LlmCallScope"/> for each retrieval and each document it ingests,
    /// and the decorator counts every chat call against the current one. Once a cap is spent the
    /// next call is refused with <see cref="CallBudgetExhaustedException"/>, and a step with a
    /// fallback falls back: HyDE uses the raw query, metadata extraction skips, RAPTOR with
    /// <c>OnModelFailure = Skip</c> keeps the leaves. A step with no fallback fails the operation
    /// with <see cref="RagError.CallRefused"/>. Answer generation in <c>AskAsync</c> does not count.
    /// </para>
    /// <para>
    /// It works with or without <c>UseCostBudgeting</c>, so it caps a local model too. Each call
    /// through the decorator counts once: retries and fallbacks registered before this call sit
    /// inside it and spend one call between them, and a retry registered after it spends a call per
    /// attempt. Same ordering rule as <c>UseCostBudgeting</c>: register the chat client first;
    /// one registered afterwards makes resolving the pipeline throw. Idempotent, first wins.
    /// </para>
    /// </remarks>
    /// <param name="builder">The RAG builder.</param>
    /// <param name="configure">Sets the default caps and strict mode.</param>
    /// <typeparam name="TBuilder">The builder type.</typeparam>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="IChatClient"/> is registered yet.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A cap is negative.</exception>
    public static TBuilder UseCallBudgets<TBuilder>(this TBuilder builder, Action<CallBudgetOptions> configure)
        where TBuilder : IRagBuilder
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new CallBudgetOptions();
        configure(options);
        ThrowIfNegativeCap(options.MaxCallsPerQuery, nameof(CallBudgetOptions.MaxCallsPerQuery), nameof(configure));
        ThrowIfNegativeCap(options.MaxTokensPerQuery, nameof(CallBudgetOptions.MaxTokensPerQuery), nameof(configure));
        ThrowIfNegativeCap(options.MaxCallsPerDocument, nameof(CallBudgetOptions.MaxCallsPerDocument), nameof(configure));
        ThrowIfNegativeCap(options.MaxTokensPerDocument, nameof(CallBudgetOptions.MaxTokensPerDocument), nameof(configure));

        if (ContainsServiceKey(builder.Services, CallBudgetsAppliedKey))
        {
            return builder;
        }

        if (!ServiceDecorationHelper.IsRegistered<IChatClient>(builder.Services))
        {
            throw new InvalidOperationException(
                "UseCallBudgets found no IChatClient registration to decorate. Register the chat client " +
                "before calling UseCallBudgets: decoration wraps whatever is registered at that point.");
        }

        builder.Services.AddKeyedSingleton<object>(CallBudgetsAppliedKey, (_, _) => new object());
        builder.Services.AddSingleton(options);

        var probe = CompositionClaims.Claim<IChatClient>(builder.Services, nameof(UseCallBudgets));
        ServiceDecorationHelper.Decorate<IChatClient>(builder.Services, (inner, sp) =>
        {
            probe.MarkApplied(sp);
            return new CallBudgetChatClient(inner, options, sp.GetService<ILogger<CallBudgetChatClient>>());
        });

        return builder;
    }

    private static void ThrowIfNegativeCap(int? value, string propertyName, string paramName)
    {
        if (value is < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value,
                $"CallBudgetOptions.{propertyName} must not be negative; 0 refuses every call.");
        }
    }

    private static bool ContainsServiceKey(IServiceCollection services, string serviceKey)
    {
        for (int i = 0; i < services.Count; i++)
        {
            if (services[i].IsKeyedService && Equals(services[i].ServiceKey, serviceKey))
            {
                return true;
            }
        }

        return false;
    }
}
