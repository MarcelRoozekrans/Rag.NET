using System.Globalization;

namespace Rag.NET.Models;

#pragma warning disable RCS1194 // Implement exception constructors — the scope, cap and spend are
// the diagnostic values; a message-only instance would carry misleading defaults.

/// <summary>
/// Thrown by <c>UseCallBudgets</c> instead of calling the model, when the current
/// <see cref="LlmCallScope"/> has spent its call or token cap (#1106).
/// </summary>
/// <remarks>
/// Unlike <see cref="BudgetExceededException"/>, it allows degradation: a step with a fallback,
/// such as HyDE or metadata extraction, falls back as it would on a model failure, and the query or
/// document completes with fewer model calls. A step with no fallback fails the operation with
/// <see cref="RagError.CallRefused"/>. It is never reported as a model failure: no model was called.
/// </remarks>
/// <param name="scopeKind">The kind of scope whose budget is spent.</param>
/// <param name="limit">Which cap was reached.</param>
/// <param name="limitValue">The cap.</param>
/// <param name="spent">What the scope had spent when the call was refused.</param>
public sealed class CallBudgetExhaustedException(LlmCallScopeKind scopeKind, CallBudgetLimit limit, long limitValue, long spent)
    : CallRefusedException(BuildMessage(scopeKind, limit, limitValue, spent))
{
    /// <summary>The kind of scope whose budget is spent.</summary>
    public LlmCallScopeKind ScopeKind { get; } = scopeKind;

    /// <summary>Which cap was reached.</summary>
    public CallBudgetLimit Limit { get; } = limit;

    /// <summary>The cap.</summary>
    public long LimitValue { get; } = limitValue;

    /// <summary>What the scope had spent when the call was refused.</summary>
    public long Spent { get; } = spent;

    /// <inheritdoc/>
    /// <remarks>Always <see langword="true"/>: the budget asks the operation to make fewer calls, not to fail.</remarks>
    public override bool AllowsDegradation => true;

    private static string BuildMessage(LlmCallScopeKind scopeKind, CallBudgetLimit limit, long limitValue, long spent) =>
        string.Create(CultureInfo.InvariantCulture,
            $"The {scopeKind.ToString().ToLowerInvariant()} call budget is spent: {spent} {limit.ToString().ToLowerInvariant()} " +
            $"against a cap of {limitValue}. The call was refused before it reached the model.");
}

#pragma warning restore RCS1194
