using System.Diagnostics;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Telemetry;

/// <summary>Per-call call-budget overrides: validation, and the span tags an entry point sets (#1106).</summary>
internal static class CallBudgetTelemetry
{
    /// <summary>Tags <paramref name="activity"/> with the current scope's spend and the caps it was held to.</summary>
    /// <param name="activity">The entry point's span; nothing happens when it is <see langword="null"/>.</param>
    public static void Tag(Activity? activity)
    {
        if (activity is null || LlmCallScope.Current is not { } scope)
            return;

        activity.SetRagNetTag("ragnet.llm.calls", scope.CallsSpent);
        activity.SetRagNetTag("ragnet.llm.tokens", scope.TokensSpent);
        if (scope.CallLimit is { } calls)
            activity.SetRagNetTag("ragnet.llm.calls.limit", calls);
        if (scope.TokenLimit is { } tokens)
            activity.SetRagNetTag("ragnet.llm.tokens.limit", tokens);
    }

    /// <summary>
    /// Opens, or joins, the query scope for a retrieval with its per-call caps. A negative cap is
    /// left out here rather than thrown: <c>PipelineRetriever</c> validates the same options and
    /// rejects the call with <see cref="RagError.ValidationFailed"/> before any model is called.
    /// </summary>
    /// <param name="options">The retrieval's options, if any.</param>
    /// <returns>The scope handle.</returns>
    public static IDisposable BeginQuery(RetrievalOptions? options) =>
        LlmCallScope.BeginQuery(
            options?.MaxLlmCalls is >= 0 ? options.MaxLlmCalls : null,
            options?.MaxLlmTokens is >= 0 ? options.MaxLlmTokens : null);

    /// <summary>
    /// Checks a per-call override: a negative cap is invalid, and a cap without
    /// <c>UseCallBudgets</c> would not be enforced.
    /// </summary>
    /// <param name="maxCalls">The call override.</param>
    /// <param name="maxTokens">The token override.</param>
    /// <param name="budgets">The registered budget options, or <see langword="null"/> when <c>UseCallBudgets</c> was not called.</param>
    /// <returns>The failures; empty when the override is valid.</returns>
    public static List<ValidationFailure> Validate(int? maxCalls, int? maxTokens, CallBudgetOptions? budgets)
    {
        var failures = new List<ValidationFailure>();
        if (maxCalls is < 0)
            failures.Add(new ValidationFailure("MaxLlmCalls", "MaxLlmCalls must not be negative."));
        if (maxTokens is < 0)
            failures.Add(new ValidationFailure("MaxLlmTokens", "MaxLlmTokens must not be negative."));
        if (budgets is null && (maxCalls is not null || maxTokens is not null))
        {
            failures.Add(new ValidationFailure(
                maxCalls is not null ? "MaxLlmCalls" : "MaxLlmTokens",
                "A per-call LLM budget needs UseCallBudgets: without it nothing enforces the cap."));
        }

        return failures;
    }
}
