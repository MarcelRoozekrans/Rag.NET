using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Pipeline;
using Rag.NET.Retrieval;
using Rag.NET.Retrieval.Behaviors;
using Rag.NET.SelfQuery;

namespace Rag.NET.DependencyInjection;

public sealed class RetrievalPipelineBuilder
{
    private readonly BehaviorChain _chain = new(
        "retrieval pipeline",
        [
            typeof(SelfQueryBehavior),
            typeof(ResultCacheBehavior),
            typeof(LostInTheMiddleBehavior),
            // Inside LostInTheMiddle and outside everything that ranks, so the budget drops
            // from a settled ranking and the reorder then applies to the survivors. The other
            // way round drops whichever chunk ended up last, which after lost-in-the-middle is
            // a mid-ranked one.
            typeof(ContextBudgetBehavior),
            typeof(MmrBehavior),
            typeof(RedundancyFilterBehavior),
            typeof(ParentDocumentRetrievalBehavior),
            typeof(RerankingBehavior),
            typeof(RetrievalGuardBehavior),
            typeof(AdaptiveRetrievalBehavior),
            typeof(CorrectiveRagBehavior),
            typeof(MultiQueryBehavior),
            typeof(HydeBehavior),
            typeof(EmbeddingCacheBehavior),
            typeof(FilterBehavior),
            typeof(EnsembleBehavior),   // hybrid RRF; must run before VectorStoreBehavior
            typeof(VectorStoreBehavior),
        ]);

    /// <summary>
    /// Inserts <typeparamref name="T"/> into the chain, after or before an anchor type.
    /// </summary>
    /// <typeparam name="T">The behaviour to insert.</typeparam>
    /// <param name="after">Insert directly after this type.</param>
    /// <param name="before">Insert directly before this type. Ignored when <paramref name="after"/> is set.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>
    /// Idempotent, and for the same reason <see cref="AddFirst{T}"/> is: a behaviour reached from
    /// two directions would be inserted twice, and <see cref="Build"/> resolves the same singleton
    /// for both slots, so it would run twice per query with nothing about the container looking
    /// wrong. Two directions is now the normal case — a <c>Use*</c> method places its own
    /// behaviour, and the caller may also name it in <c>AddRagNet</c>'s <c>retrieval:</c>
    /// delegate, as <c>docs/guide/raptor.md</c> and <c>docs/guide/graphrag.md</c> teach.
    /// <b>The first insertion wins the position</b>, and those delegates run before
    /// <c>configure</c> does, so an explicit placement beats the <c>Use*</c> default rather than
    /// being silently overridden by it. To change a position a <c>Use*</c> call already chose, use
    /// <see cref="Move{T}"/>.
    /// <para>
    /// A missing anchor places the behaviour innermost, and both anchors together use only
    /// <paramref name="after"/>. Each is logged as a warning on the first build; from 4.0 both
    /// throw. Use <see cref="TryAdd{T}"/> for an anchor that may be absent.
    /// </para>
    /// </remarks>
    public RetrievalPipelineBuilder Add<T>(Type? after = null, Type? before = null)
        where T : IRetrievalBehavior
    {
        _chain.Add(typeof(T), after, before, nameof(Add));
        return this;
    }

    /// <summary>
    /// Inserts <typeparamref name="T"/> after or before an anchor that may be absent, and does
    /// nothing when it is.
    /// </summary>
    /// <typeparam name="T">The behaviour to insert.</typeparam>
    /// <param name="after">Insert directly after this type, when it is in the chain.</param>
    /// <param name="before">Insert directly before this type, when it is in the chain.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>
    /// For an anchor the caller knows may be missing, such as a behaviour another <c>Use*</c> call
    /// adds. A missing anchor is not logged: <see cref="Add{T}"/> logs it, and throws from 4.0.
    /// Without an anchor, and for a behaviour already in the chain, this is <see cref="Add{T}"/>.
    /// </remarks>
    public RetrievalPipelineBuilder TryAdd<T>(Type? after = null, Type? before = null)
        where T : IRetrievalBehavior
    {
        _chain.TryAdd(typeof(T), after, before);
        return this;
    }

    /// <summary>
    /// Places <typeparamref name="T"/> after or before an anchor, moving it when it is already in
    /// the chain.
    /// </summary>
    /// <typeparam name="T">The behaviour to place.</typeparam>
    /// <param name="after">Place directly after this type.</param>
    /// <param name="before">Place directly before this type. Ignored when <paramref name="after"/> is set.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>
    /// How a host overrides the position a <c>Use*</c> call chose, from
    /// <see cref="RagBuilder.ConfigureRetrievalPipeline"/>: <see cref="Add{T}"/> is idempotent and
    /// keeps the first position. A behaviour not yet in the chain is inserted as
    /// <see cref="Add{T}"/> would. When the anchor is missing, a behaviour already in the chain
    /// stays where it is and one that is not is placed innermost; either way a warning is logged on
    /// the first build, and from 4.0 it throws.
    /// </remarks>
    public RetrievalPipelineBuilder Move<T>(Type? after = null, Type? before = null)
        where T : IRetrievalBehavior
    {
        _chain.Move(typeof(T), after, before);
        return this;
    }

    /// <summary>
    /// Inserts <typeparamref name="T"/> at the start of the pipeline, making it the outermost
    /// (first-to-run) behavior. Use for cross-cutting concerns that should observe the final
    /// results returned to the caller after all inner behaviors have executed.
    /// </summary>
    /// <remarks>
    /// Idempotent: a second call for a behavior already in the pipeline leaves it where it is.
    /// The callers are registration extensions — <c>UseAuditLog</c>, <c>AddRagDiagnostics</c> —
    /// and layered composition roots reach those more than once. Inserting twice would run the
    /// observer twice per retrieval, so every query would be audited twice and traced twice,
    /// with nothing about the container looking wrong. Guarding here rather than at each call
    /// site covers callers outside this assembly, which cannot see the behavior list.
    /// </remarks>
    public RetrievalPipelineBuilder AddFirst<T>()
        where T : IRetrievalBehavior
    {
        if (!_chain.Contains(typeof(T)))
        {
            _chain.Insert(0, typeof(T));
        }

        return this;
    }

    /// <summary>Replaces <typeparamref name="TOld"/> with <typeparamref name="TNew"/> in place.</summary>
    /// <typeparam name="TOld">The behaviour to replace.</typeparam>
    /// <typeparam name="TNew">The behaviour that takes its position.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>
    /// When <typeparamref name="TOld"/> is not in the chain nothing changes and a warning is logged
    /// on the first build; from 4.0 that throws. Use <see cref="TryReplace{TOld, TNew}"/> when it may
    /// be absent.
    /// </remarks>
    public RetrievalPipelineBuilder Replace<TOld, TNew>()
        where TOld : IRetrievalBehavior
        where TNew : IRetrievalBehavior
    {
        _chain.Replace(typeof(TOld), typeof(TNew), warn: true);
        return this;
    }

    /// <summary>
    /// Replaces <typeparamref name="TOld"/> with <typeparamref name="TNew"/> when it is in the chain,
    /// and does nothing when it is not.
    /// </summary>
    /// <typeparam name="TOld">The behaviour to replace, which may be absent.</typeparam>
    /// <typeparam name="TNew">The behaviour that takes its position.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public RetrievalPipelineBuilder TryReplace<TOld, TNew>()
        where TOld : IRetrievalBehavior
        where TNew : IRetrievalBehavior
    {
        _chain.Replace(typeof(TOld), typeof(TNew), warn: false);
        return this;
    }

    private readonly Queue<Action<RetrievalPipelineBuilder>> _hooks = new();
    private readonly Lock _queueLock = new();
    private Lock _buildGate = new();

    /// <summary>
    /// Makes this builder serialise its builds on <paramref name="gate"/>, the gate the other
    /// pipeline of the same <c>AddRagNet</c> call uses.
    /// </summary>
    /// <param name="gate">The gate both builders share.</param>
    /// <remarks>
    /// A hook may build the other pipeline. With a gate per builder, two concurrent builds whose
    /// hooks build each other's pipeline each held one gate and waited for the other. One shared,
    /// re-entrant gate has no such cycle. It also serialises builds across the two pipelines,
    /// which costs nothing: each is built once per container.
    /// </remarks>
    internal void ShareBuildGate(Lock gate) => _buildGate = gate;
    private ExceptionDispatchInfo? _hookFailure;

    /// <summary>Queues a hook from <see cref="RagBuilder.ConfigureRetrievalPipeline"/>.</summary>
    /// <param name="hook">The hook to run once the chain is final.</param>
    internal void AddHook(Action<RetrievalPipelineBuilder> hook)
    {
        lock (_queueLock)
        {
            _hooks.Enqueue(hook);
        }
    }

    /// <summary>
    /// Runs every queued hook once, in the order they were queued.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>AddRagNet</c> calls this after <c>configure</c> and its <c>Wire*</c> steps, so the hooks
    /// see the chain every <c>Use*</c> call placed. <see cref="Build"/> calls it again for a hook
    /// registered after <c>AddRagNet</c> returned, so none is lost.
    /// </para>
    /// <para>
    /// Two locks. The build gate is held across the whole drain, and <see cref="Build"/> holds it
    /// across composition too, so no build composes the chain while another caller's hook is still
    /// changing it; it is re-entrant, so a hook may build or register on its own builder. The queue
    /// lock guards only the queue and is never held while a hook runs, so a hook that registers on
    /// the other builder cannot deadlock against a concurrent build of that builder. A hook that throws leaves the chain half
    /// changed; its exception is kept and thrown by every later call, so no later build returns that
    /// chain.
    /// </para>
    /// </remarks>
    internal void RunHooks()
    {
        lock (_buildGate)
        {
            _hookFailure?.Throw();
            while (TryDequeueHook(out var hook))
            {
                try
                {
                    hook(this);
                }
                catch (Exception ex)
                {
                    _hookFailure = ExceptionDispatchInfo.Capture(ex);
                    throw;
                }
            }

            // A hook may build this pipeline itself and catch a later hook's failure there; the
            // drain then ends normally, so the stored failure is checked once more.
            _hookFailure?.Throw();
        }
    }

    private bool TryDequeueHook(out Action<RetrievalPipelineBuilder> hook)
    {
        lock (_queueLock)
        {
            return _hooks.TryDequeue(out hook!);
        }
    }

    /// <summary>
    /// Brackets <c>AddRagNet</c>'s delegate, so a later <c>Add</c> of a behaviour it placed is
    /// reported: from 4.0 the delegate runs last and that <c>Add</c> throws.
    /// </summary>
    /// <param name="configure">The delegate passed to <c>AddRagNet</c>, or <see langword="null"/>.</param>
    internal void RunAddRagNetDelegate(Action<RetrievalPipelineBuilder>? configure)
    {
        if (configure is null)
        {
            return;
        }

        _chain.BeginDelegatePhase(nameof(RagBuilder.ConfigureRetrievalPipeline));
        try
        {
            configure(this);
        }
        finally
        {
            _chain.EndDelegatePhase();
        }
    }

    /// <summary>
    /// The behaviour types composing the pipeline, outermost first — the exact list
    /// <see cref="Build"/> resolves and chains.
    /// </summary>
    /// <returns>The ordered chain, as a read-only view over the live list.</returns>
    /// <remarks>
    /// Public because a <c>Use*</c> extension in another package has to be able to see the chain
    /// it is inserting into, and a test has to be able to assert that the insertion happened.
    /// While this was <see langword="internal"/>, only <c>Rag.NET</c> itself could check either,
    /// and the satellites that could not — <c>UseRaptor</c>, <c>UseGraphRag</c>,
    /// <c>UseMindMapExtraction</c> — all registered behaviours that reached no pipeline (issue
    /// #191). The list is a snapshot view, not a handle: mutate the pipeline through
    /// <see cref="Add{T}"/>, <see cref="AddFirst{T}"/> and <see cref="Replace{TOld, TNew}"/>.
    /// </remarks>
    public IReadOnlyList<Type> GetBehaviorTypes() => _chain.Types;

    public Pipeline<RetrievalContext, IReadOnlyList<SearchResult>> Build(IServiceProvider sp)
    {
        lock (_buildGate)
        {
            RunHooks();
            _chain.LogWarnings(sp, typeof(RetrievalPipelineBuilder));
            var types = _chain.Types;
            Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> chain =
                static (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>([]);

            for (var i = types.Count - 1; i >= 0; i--)
            {
                var behavior = (IRetrievalBehavior)sp.GetRequiredService(types[i]);
                var next = chain;
                chain = (ctx, ct) => behavior.HandleAsync(ctx, ct, next);
            }

            return new Pipeline<RetrievalContext, IReadOnlyList<SearchResult>>(chain);
        }
    }
}
