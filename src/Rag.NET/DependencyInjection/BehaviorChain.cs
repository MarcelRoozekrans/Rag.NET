using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rag.NET.Logging;

namespace Rag.NET.DependencyInjection;

/// <summary>
/// The ordered behaviour list both pipeline builders keep, with the placement rules they share.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every miss is recorded, and logged on the first build (#1102).</b> An anchor that is not in
/// the chain used to put the behaviour innermost, a replace of a type that is not there did
/// nothing, and <c>after:</c> silently beat <c>before:</c>. A host could not tell, and a
/// <c>Replace</c> of an anchor a <c>Use*</c> call relies on left that feature's behaviour behind
/// <c>StorageBehavior</c>, where its chunks are never stored. 3.x keeps the old placement and
/// warns; 4.0 throws. See <c>docs/plans/2026-12-03-next-major-design.md</c>.
/// </para>
/// <para>
/// The warnings are logged in <see cref="LogWarnings"/>, not when they happen, because the builder
/// is mutated during registration, before any logger exists.
/// </para>
/// <para>
/// One lock guards the list and the warnings. It is never held while user code or the container
/// runs: logging happens after the warnings are copied out, and <c>Build</c> resolves behaviours
/// from a <see cref="Snapshot"/>.
/// </para>
/// </remarks>
internal sealed class BehaviorChain(string pipelineName, IEnumerable<Type> defaults)
{
    private readonly List<Type> _types = [.. defaults];
    private readonly List<string> _warnings = [];
    private readonly Lock _lock = new();
    private readonly HashSet<Type> _placedByDelegate = [];
    private bool _inDelegatePhase;
    private int _hookDepth;

    /// <summary>A copy of the chain, outermost first; later changes do not alter it.</summary>
    public IReadOnlyList<Type> Types => Snapshot();

    /// <summary>
    /// Inserts <paramref name="behavior"/> outermost unless it is already in the chain, in one lock
    /// acquisition so two concurrent calls cannot both insert it.
    /// </summary>
    /// <param name="behavior">The behaviour to insert.</param>
    public void AddFirst(Type behavior)
    {
        lock (_lock)
        {
            if (_types.Contains(behavior))
            {
                WarnOnExisting(behavior, "AddFirst");
                return;
            }

            Insert(0, behavior);
        }
    }

    /// <summary>
    /// Marks the behaviours placed from here to <see cref="EndDelegatePhase"/> as placed by
    /// <c>AddRagNet</c>'s <c>ingestion:</c> or <c>retrieval:</c> delegate.
    /// </summary>
    /// <remarks>
    /// The guides taught that a delegate's <c>Add</c> overrides a <c>Use*</c> default because the
    /// delegate runs first and <c>Add</c> keeps the first position. From 4.0 the delegate runs last
    /// and such an <c>Add</c> throws, so <see cref="Add"/> warns when a later call meets a
    /// behaviour a delegate placed.
    /// </remarks>
    public void BeginDelegatePhase(string pipelineMethod)
    {
        lock (_lock)
        {
            _inDelegatePhase = true;
            _delegatePipelineMethod = pipelineMethod;
        }
    }

    /// <summary>Marks the calls from here to <see cref="EndHookPhase"/> as made by a hook.</summary>
    /// <remarks>
    /// A hook is host code, as <c>AddRagNet</c>'s delegates are. From 4.0, host code that adds a
    /// behaviour already in the chain throws: <c>Add</c> places new behaviours, <c>Move</c> places
    /// existing ones. A <c>Use*</c> call that adds one again stays idempotent, because layered
    /// composition roots reach the same <c>Use*</c> call twice.
    /// </remarks>
    public void BeginHookPhase()
    {
        lock (_lock)
        {
            _hookDepth++;
        }
    }

    /// <summary>Ends the phase <see cref="BeginHookPhase"/> started.</summary>
    public void EndHookPhase()
    {
        lock (_lock)
        {
            _hookDepth--;
        }
    }

    /// <summary>Ends the phase <see cref="BeginDelegatePhase"/> started.</summary>
    public void EndDelegatePhase()
    {
        lock (_lock)
        {
            _inDelegatePhase = false;
        }
    }

    private string _delegatePipelineMethod = string.Empty;

    public void Add(Type behavior, Type? after, Type? before, string addMethod)
    {
        lock (_lock)
        {
            WarnOnBothAnchors(behavior, after, before, addMethod);
            if (_types.Contains(behavior))
            {
                WarnOnExisting(behavior, addMethod);
                return;
            }

            Insert(InsertionIndex(behavior, after, before, addMethod, warn: true), behavior);
        }
    }

    public void TryAdd(Type behavior, Type? after, Type? before)
    {
        lock (_lock)
        {
            WarnOnBothAnchors(behavior, after, before, "TryAdd");
            if (_types.Contains(behavior) || IsMissing(after ?? before))
            {
                return;
            }

            Insert(InsertionIndex(behavior, after, before, "TryAdd", warn: false), behavior);
        }
    }

    public void Move(Type behavior, Type? after, Type? before)
    {
        lock (_lock)
        {
            if (!_types.Contains(behavior))
            {
                // Add records the double-anchor warning itself, so it is not recorded here too.
                Add(behavior, after, before, "Move");
                return;
            }

            WarnOnBothAnchors(behavior, after, before, "Move");

            var anchor = after ?? before;
            if (anchor is null || anchor == behavior)
            {
                return;
            }

            if (IsMissing(anchor))
            {
                Warn($"Move<{behavior.Name}>: the anchor {anchor.Name} is not in the {pipelineName}, so " +
                     $"{behavior.Name} stays where it is. From 4.0 this throws.");
                return;
            }

            _ = _types.Remove(behavior);
            Insert(InsertionIndex(behavior, after, before, "Move", warn: false), behavior);
        }
    }

    public void Replace(Type old, Type replacement, bool warn)
    {
        lock (_lock)
        {
            var idx = _types.IndexOf(old);
            if (idx >= 0)
            {
                _types[idx] = replacement;
            }
            else if (warn)
            {
                Warn($"Replace<{old.Name}, {replacement.Name}>: {old.Name} is not in the {pipelineName}, so " +
                     $"nothing was replaced and {replacement.Name} does not run. From 4.0 this throws; use " +
                     "TryReplace when the type may be absent.");
            }
        }
    }

    public void Insert(int index, Type behavior)
    {
        lock (_lock)
        {
            _types.Insert(index, behavior);
            if (_inDelegatePhase)
            {
                _ = _placedByDelegate.Add(behavior);
            }
        }
    }

    public bool Contains(Type behavior)
    {
        lock (_lock)
        {
            return _types.Contains(behavior);
        }
    }

    /// <summary>A copy of the chain, taken under the lock, for <c>Build</c> to compose.</summary>
    /// <returns>The behaviour types, outermost first.</returns>
    public Type[] Snapshot()
    {
        lock (_lock)
        {
            return [.. _types];
        }
    }

    /// <summary>Logs every recorded warning once, through the container's logger factory.</summary>
    /// <param name="services">The provider the pipeline is being built from.</param>
    /// <param name="category">The builder type, used as the log category.</param>
    public void LogWarnings(IServiceProvider services, Type category)
    {
        string[] pending;
        lock (_lock)
        {
            pending = [.. _warnings];
            _warnings.Clear();
        }

        if (pending.Length == 0)
        {
            return;
        }

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(category);
        if (logger is null)
        {
            return;
        }

        foreach (var warning in pending)
        {
            RagPipelineLog.PipelinePlacementMissed(logger, warning);
        }
    }

    /// <summary>
    /// Records the warning for an add of a behaviour already in the chain, when 4.0 makes that add
    /// throw: from a hook or an <c>AddRagNet</c> delegate, or from a <c>Use*</c> call that meets a
    /// behaviour a delegate placed. A <c>Use*</c> call that meets one another <c>Use*</c> call
    /// placed stays silent.
    /// </summary>
    private void WarnOnExisting(Type behavior, string method)
    {
        if (_hookDepth > 0 || _inDelegatePhase)
        {
            var caller = _hookDepth > 0 ? "a hook" : "AddRagNet's delegate";
            Warn($"{method}<{behavior.Name}>: {behavior.Name} is already in the {pipelineName}, so this " +
                 $"call from {caller} changes nothing. From 4.0 an add of a behaviour already in the chain " +
                 "from host code throws; place it with Move instead.");
        }
        else if (!_inDelegatePhase && _placedByDelegate.Remove(behavior))
        {
            Warn($"{method}<{behavior.Name}>: {behavior.Name} was already placed by AddRagNet's " +
                 $"delegate for the {pipelineName}, which keeps that position over this call's. From " +
                 "4.0 that delegate runs last and an add of a behaviour already in the chain from host " +
                 $"code throws; place it with Move inside {_delegatePipelineMethod} instead.");
        }
    }

    private bool IsMissing(Type? anchor) => anchor is not null && !_types.Contains(anchor);

    private int InsertionIndex(Type behavior, Type? after, Type? before, string addMethod, bool warn)
    {
        var anchor = after ?? before;
        if (anchor is null)
        {
            return _types.Count;
        }

        var raw = _types.IndexOf(anchor);
        if (raw < 0)
        {
            if (warn)
            {
                Warn($"{addMethod}<{behavior.Name}>: the anchor {anchor.Name} is not in the {pipelineName}, " +
                     $"so {behavior.Name} was placed innermost. From 4.0 this throws; use TryAdd when the " +
                     "anchor may be absent.");
            }

            return _types.Count;
        }

        return after is not null ? raw + 1 : raw;
    }

    private void WarnOnBothAnchors(Type behavior, Type? after, Type? before, string method)
    {
        if (after is not null && before is not null)
        {
            Warn($"{method}<{behavior.Name}>: both after: {after.Name} and before: {before.Name} were " +
                 "given; only after: is used. From 4.0 this throws ArgumentException.");
        }
    }

    private void Warn(string warning)
    {
        lock (_lock)
        {
            _warnings.Add(warning);
        }
    }
}
