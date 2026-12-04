using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Pipeline;

namespace Rag.NET.DependencyInjection;

public sealed class IngestionPipelineBuilder
{
    private readonly BehaviorChain _chain = new(
        "ingestion pipeline",
        [
            typeof(OverwriteBehavior),
            typeof(ParseBehavior),
            typeof(ChunkingBehavior),
            // After MetadataBehavior, so the host's tags and the framework's keys are already on the
            // chunk and the model's TryAdd cannot shadow them: the model reads untrusted text.
            typeof(MetadataBehavior),
            typeof(LlmMetadataExtractionBehavior),
            typeof(TagIngestionBehavior),
            typeof(ChunkSanitiserBehavior),
            typeof(ParentDocumentIngestionBehavior),
            typeof(EmbeddingBehavior),
            typeof(SparseEmbeddingBehavior),
            typeof(StorageBehavior),
        ]);

    /// <summary>
    /// Inserts <typeparamref name="T"/> into the chain, after or before an anchor type.
    /// </summary>
    /// <typeparam name="T">The behaviour to insert.</typeparam>
    /// <param name="after">Insert directly after this type.</param>
    /// <param name="before">Insert directly before this type. Ignored when <paramref name="after"/> is set.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>
    /// Idempotent, and for the same reason <see cref="RetrievalPipelineBuilder.AddFirst{T}"/> is:
    /// a behaviour reached from two directions would be inserted twice, and <see cref="Build"/>
    /// resolves the same singleton for both slots, so it would run twice per document with
    /// nothing about the container looking wrong. Two directions is now the normal case — a
    /// <c>Use*</c> method places its own behaviour, and the caller may also name it in
    /// <c>AddRagNet</c>'s <c>ingestion:</c> delegate, as <c>docs/guide/raptor.md</c> and
    /// <c>docs/guide/graphrag.md</c> teach. <b>The first insertion wins the position</b>, and
    /// those delegates run before <c>configure</c> does, so an explicit placement beats the
    /// <c>Use*</c> default rather than being silently overridden by it. To change a position a
    /// <c>Use*</c> call already chose, use <see cref="Move{T}"/>.
    /// <para>
    /// A missing anchor places the behaviour innermost, and both anchors together use only
    /// <paramref name="after"/>. Each is logged as a warning on the next build; from 4.0 both
    /// throw. Use <see cref="TryAdd{T}"/> for an anchor that may be absent.
    /// </para>
    /// </remarks>
    public IngestionPipelineBuilder Add<T>(Type? after = null, Type? before = null)
        where T : IIngestionBehavior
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
    /// Without an anchor this is <see cref="Add{T}"/>. A behaviour already in the chain stays where it
    /// is, and is not logged: <see cref="Add{T}"/> logs that from a hook, and throws from 4.0.
    /// </remarks>
    public IngestionPipelineBuilder TryAdd<T>(Type? after = null, Type? before = null)
        where T : IIngestionBehavior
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
    /// <see cref="RagBuilder.ConfigureIngestionPipeline"/>: <see cref="Add{T}"/> is idempotent and
    /// keeps the first position. A behaviour not yet in the chain is inserted as
    /// <see cref="Add{T}"/> would. When the anchor is missing, a behaviour already in the chain
    /// stays where it is and one that is not is placed innermost; either way a warning is logged on
    /// the next build, and from 4.0 it throws.
    /// </remarks>
    public IngestionPipelineBuilder Move<T>(Type? after = null, Type? before = null)
        where T : IIngestionBehavior
    {
        _chain.Move(typeof(T), after, before);
        return this;
    }

    /// <summary>Replaces <typeparamref name="TOld"/> with <typeparamref name="TNew"/> in place.</summary>
    /// <typeparam name="TOld">The behaviour to replace.</typeparam>
    /// <typeparam name="TNew">The behaviour that takes its position.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>
    /// When <typeparamref name="TOld"/> is not in the chain nothing changes and a warning is logged
    /// on the next build; from 4.0 that throws. Use <see cref="TryReplace{TOld, TNew}"/> when it may
    /// be absent.
    /// </remarks>
    public IngestionPipelineBuilder Replace<TOld, TNew>()
        where TOld : IIngestionBehavior
        where TNew : IIngestionBehavior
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
    public IngestionPipelineBuilder TryReplace<TOld, TNew>()
        where TOld : IIngestionBehavior
        where TNew : IIngestionBehavior
    {
        _chain.Replace(typeof(TOld), typeof(TNew), warn: false);
        return this;
    }

    private readonly Queue<Action<IngestionPipelineBuilder>> _hooks = new();
    private readonly Lock _hooksLock = new();
    private bool _hooksReleased;

    /// <summary>Queues a hook from <see cref="RagBuilder.ConfigureIngestionPipeline"/>, or runs it.</summary>
    /// <param name="hook">The hook.</param>
    /// <remarks>
    /// Until <c>AddRagNet</c> has run the queue, the hook waits there, so it sees what every
    /// <c>Use*</c> call in <c>configure</c> placed. After that it runs at once, on the caller's
    /// thread: whatever it can see is already placed. Either way a hook runs during registration,
    /// never inside <see cref="Build"/>, so no lock is held while it runs and a hook that throws
    /// throws to the code that registered it.
    /// </remarks>
    internal void AddHook(Action<IngestionPipelineBuilder> hook)
    {
        lock (_hooksLock)
        {
            if (!_hooksReleased)
            {
                _hooks.Enqueue(hook);
                return;
            }
        }

        RunHook(hook);
    }

    /// <summary>
    /// Runs every queued hook once, in the order they were queued, and runs later hooks at once.
    /// </summary>
    /// <remarks>
    /// <c>AddRagNet</c> calls this after <c>configure</c> and its <c>Wire*</c> steps. A hook that
    /// registers another hook queues it behind itself. The lock guards only the queue: hooks run
    /// outside it, because a hook is user code and may resolve services or build pipelines, and
    /// holding a lock across that is how lock-order deadlocks start.
    /// </remarks>
    internal void RunHooks()
    {
        while (true)
        {
            Action<IngestionPipelineBuilder> hook;
            lock (_hooksLock)
            {
                if (!_hooks.TryDequeue(out hook!))
                {
                    _hooksReleased = true;
                    return;
                }
            }

            RunHook(hook);
        }
    }

    private void RunHook(Action<IngestionPipelineBuilder> hook)
    {
        _chain.BeginHookPhase();
        try
        {
            hook(this);
        }
        finally
        {
            _chain.EndHookPhase();
        }
    }

    /// <summary>
    /// Brackets <c>AddRagNet</c>'s delegate, so a later <c>Add</c> of a behaviour it placed is
    /// reported: from 4.0 the delegate runs last and that <c>Add</c> throws.
    /// </summary>
    /// <param name="configure">The delegate passed to <c>AddRagNet</c>, or <see langword="null"/>.</param>
    internal void RunAddRagNetDelegate(Action<IngestionPipelineBuilder>? configure)
    {
        if (configure is null)
        {
            return;
        }

        _chain.BeginDelegatePhase(nameof(RagBuilder.ConfigureIngestionPipeline));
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
    /// <returns>A copy of the ordered chain, taken when called; later changes do not alter it.</returns>
    /// <remarks>
    /// Public because a <c>Use*</c> extension in another package has to be able to see the chain
    /// it is inserting into, and a test has to be able to assert that the insertion happened.
    /// While this was <see langword="internal"/>, only <c>Rag.NET</c> itself could check either,
    /// and the satellites that could not — <c>UseRaptor</c>, <c>UseGraphRag</c>,
    /// <c>UseMindMapExtraction</c> — all registered behaviours that reached no pipeline (issue
    /// #191). The list is a snapshot, not a handle: mutate the pipeline through
    /// <see cref="Add{T}"/> and <see cref="Replace{TOld, TNew}"/>.
    /// </remarks>
    public IReadOnlyList<Type> GetBehaviorTypes() => _chain.Types;

    public Pipeline<IngestionContext, IngestionResult> Build(IServiceProvider sp)
    {
        _chain.LogWarnings(sp, typeof(IngestionPipelineBuilder));
        var types = _chain.Snapshot();
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> chain =
            static (ctx, _) => ValueTask.FromResult(
                new IngestionResult { DocumentId = ctx.Metadata.DocumentId, ChunksStored = 0 });

        for (var i = types.Length - 1; i >= 0; i--)
        {
            var behavior = (IIngestionBehavior)sp.GetRequiredService(types[i]);
            var next = chain;
            chain = (ctx, ct) => behavior.HandleAsync(ctx, ct, next);
        }

        return new Pipeline<IngestionContext, IngestionResult>(chain);
    }
}
