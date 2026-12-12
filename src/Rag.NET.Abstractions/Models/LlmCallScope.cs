using System.Runtime.CompilerServices;

namespace Rag.NET.Models;

/// <summary>
/// The operation the current chat calls belong to, held in an <see cref="AsyncLocal{T}"/> so it
/// flows into every call the operation makes. <c>UseCallBudgets</c> counts calls and tokens
/// against it and refuses a call once the scope's cap is spent (#1106).
/// </summary>
/// <remarks>
/// <para>
/// Rag.NET opens a query scope for each retrieval and a document scope for each document it
/// ingests. A host can open its own, for example one per research step around several retrievals.
/// </para>
/// <para>
/// <b>Nesting.</b> <see cref="BeginQuery"/> inside an open query scope joins it, so every retrieval
/// of one research question spends one budget, and the outer caps win. <see cref="BeginDocument"/>
/// and <see cref="BeginAnswer"/> always open a fresh scope, and a query inside a document, or the
/// other way round, opens a fresh scope too: an ingest that runs a retrieval does not share the
/// retrieval's budget. <see cref="BeginUncapped"/> joins any open scope, so it never lifts a cap.
/// </para>
/// <para>
/// <b>Caps.</b> A cap passed here overrides the default <c>UseCallBudgets</c> registered for the
/// scope's kind; <see langword="null"/> uses that default. Without <c>UseCallBudgets</c> nothing
/// counts against a scope.
/// </para>
/// </remarks>
public sealed class LlmCallScope
{
    private static readonly AsyncLocal<LlmCallScope?> s_current = new();

    private int _calls;
    private long _tokens;
    private int _callLimit = -1;
    private int _tokenLimit = -1;

    private LlmCallScope(LlmCallScopeKind kind, int? maxCalls, int? maxTokens)
    {
        if (maxCalls is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxCalls), maxCalls, "A call cap must not be negative.");
        if (maxTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxTokens), maxTokens, "A token cap must not be negative.");

        Kind = kind;
        MaxCalls = maxCalls;
        MaxTokens = maxTokens;
    }

    /// <summary>The innermost open scope on this async flow, or <see langword="null"/>.</summary>
    public static LlmCallScope? Current => s_current.Value;

    /// <summary>The kind of operation this scope covers.</summary>
    public LlmCallScopeKind Kind { get; }

    /// <summary>The call cap passed when the scope was opened, or <see langword="null"/> for the registered default.</summary>
    public int? MaxCalls { get; }

    /// <summary>The token cap passed when the scope was opened, or <see langword="null"/> for the registered default.</summary>
    public int? MaxTokens { get; }

    /// <summary>Chat calls admitted in this scope so far, including calls that then failed.</summary>
    public int CallsSpent => Volatile.Read(ref _calls);

    /// <summary>Tokens recorded for this scope's completed calls, input and output together.</summary>
    public long TokensSpent => Interlocked.Read(ref _tokens);

    /// <summary>The call cap the budget enforced, once a call was checked against it; <see langword="null"/> when none.</summary>
    public int? CallLimit => Volatile.Read(ref _callLimit) is var l and >= 0 ? l : null;

    /// <summary>The token cap the budget enforced, once a call was checked against it; <see langword="null"/> when none.</summary>
    public int? TokenLimit => Volatile.Read(ref _tokenLimit) is var l and >= 0 ? l : null;

    /// <summary>Opens a query scope, or joins the open one.</summary>
    /// <param name="maxCalls">Overrides the registered call cap; ignored when joining.</param>
    /// <param name="maxTokens">Overrides the registered token cap; ignored when joining.</param>
    /// <returns>A handle that closes the scope; a joined handle closes nothing.</returns>
    public static IDisposable BeginQuery(int? maxCalls = null, int? maxTokens = null)
    {
        var scope = new LlmCallScope(LlmCallScopeKind.Query, maxCalls, maxTokens);
        return Current is { Kind: LlmCallScopeKind.Query } ? Joined.Instance : Enter(scope);
    }

    /// <summary>Opens a fresh document scope.</summary>
    /// <param name="maxCalls">Overrides the registered call cap.</param>
    /// <param name="maxTokens">Overrides the registered token cap.</param>
    /// <returns>A handle that closes the scope.</returns>
    public static IDisposable BeginDocument(int? maxCalls = null, int? maxTokens = null) =>
        Enter(new LlmCallScope(LlmCallScopeKind.Document, maxCalls, maxTokens));

    /// <summary>Opens a fresh, uncapped scope for answer generation.</summary>
    /// <returns>A handle that closes the scope.</returns>
    public static IDisposable BeginAnswer() =>
        Enter(new LlmCallScope(LlmCallScopeKind.Answer, null, null));

    /// <summary>Opens an uncapped scope, or joins any open scope so that its caps still hold.</summary>
    /// <returns>A handle that closes the scope; a joined handle closes nothing.</returns>
    public static IDisposable BeginUncapped() =>
        Current is null ? Enter(new LlmCallScope(LlmCallScopeKind.Uncapped, null, null)) : Joined.Instance;

    /// <summary>
    /// Makes <paramref name="scope"/> current until the handle is disposed, then restores the scope
    /// that was current before. For code that resumes an operation on another async flow, such as
    /// an async iterator, whose ambient state does not survive a <c>yield</c>.
    /// </summary>
    /// <param name="scope">The scope to reinstate.</param>
    /// <returns>A handle that restores the previous scope.</returns>
    public static IDisposable Enter(LlmCallScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var previous = s_current.Value;
        s_current.Value = scope;
        return new Restore(previous);
    }

    /// <summary>
    /// Admits one call if fewer than <paramref name="limit"/> were admitted, atomically, so
    /// concurrent calls never exceed the cap.
    /// </summary>
    /// <param name="limit">The call cap; <see langword="null"/> admits every call.</param>
    /// <returns>Whether the call was admitted.</returns>
    internal bool TryReserveCall(int? limit)
    {
        Volatile.Write(ref _callLimit, limit ?? -1);
        if (limit is not { } max)
        {
            Interlocked.Increment(ref _calls);
            return true;
        }

        while (true)
        {
            var spent = Volatile.Read(ref _calls);
            if (spent >= max)
                return false;
            if (Interlocked.CompareExchange(ref _calls, spent + 1, spent) == spent)
                return true;
        }
    }

    /// <summary>Notes the token cap a call was checked against.</summary>
    /// <param name="limit">The token cap; <see langword="null"/> when none.</param>
    internal void NoteTokenLimit(int? limit) => Volatile.Write(ref _tokenLimit, limit ?? -1);

    /// <summary>Adds a completed call's tokens.</summary>
    /// <param name="tokens">Input and output tokens together.</param>
    internal void RecordTokens(long tokens) => Interlocked.Add(ref _tokens, tokens);

    /// <summary>
    /// Runs a stream inside a scope. An async iterator's ambient state does not survive a
    /// <c>yield</c>, so the scope <paramref name="begin"/> opens, or joins, is entered again around
    /// every step of the stream rather than once.
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="begin">Opens or joins the scope, such as <see cref="BeginUncapped"/>.</param>
    /// <param name="start">Starts the stream, given the enumeration's cancellation token.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The stream's elements.</returns>
    internal static async IAsyncEnumerable<T> StreamWithin<T>(
        Func<IDisposable> begin,
        Func<CancellationToken, IAsyncEnumerable<T>> start,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LlmCallScope scope;
        IAsyncEnumerator<T> items;
        using (begin())
        {
            scope = Current!;
            items = start(cancellationToken).GetAsyncEnumerator(cancellationToken);
        }

        await using (items.ConfigureAwait(false))
        {
            while (true)
            {
                using (Enter(scope))
                {
                    if (!await items.MoveNextAsync().ConfigureAwait(false))
                        yield break;
                }

                yield return items.Current;
            }
        }
    }

    private sealed class Restore(LlmCallScope? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                s_current.Value = previous;
        }
    }

    private sealed class Joined : IDisposable
    {
        public static readonly Joined Instance = new();

        public void Dispose()
        {
        }
    }
}
