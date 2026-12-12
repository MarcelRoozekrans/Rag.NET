namespace Rag.NET.Models.Options;

/// <summary>
/// Options for <c>UseCallBudgets</c>: caps on chat calls and tokens per query and per document
/// (#1106). Every cap is optional; <see langword="null"/> means no cap, and 0 refuses every call of
/// that kind. A per-call override on <see cref="RetrievalOptions"/> or
/// <see cref="IngestionOptions"/>, or a cap passed to <see cref="LlmCallScope"/>, replaces the
/// default here for one operation.
/// </summary>
/// <remarks>
/// A spent cap refuses the next chat call with <see cref="CallBudgetExhaustedException"/>, and the
/// step that made it falls back where it has a fallback. Embedding calls are not counted. Answer
/// generation in <c>AskAsync</c> does not count against the query's budget.
/// </remarks>
public sealed class CallBudgetOptions
{
    /// <summary>Chat calls one retrieval may make: HyDE, multi-query, self-query and the rest together.</summary>
    public int? MaxCallsPerQuery { get; set; }

    /// <summary>Input and output tokens one retrieval may spend, checked before each call.</summary>
    public int? MaxTokensPerQuery { get; set; }

    /// <summary>Chat calls one document's ingestion may make: RAPTOR, GraphRAG, metadata extraction and the rest together.</summary>
    public int? MaxCallsPerDocument { get; set; }

    /// <summary>Input and output tokens one document's ingestion may spend, checked before each call.</summary>
    public int? MaxTokensPerDocument { get; set; }

    /// <summary>
    /// When <see langword="true"/>, a chat call outside any <see cref="LlmCallScope"/> is refused with
    /// <see cref="UnbudgetedCallException"/>, which makes model use outside Rag.NET operations visible.
    /// Defaults to <see langword="false"/>, which lets such a call through uncounted.
    /// </summary>
    public bool Strict { get; set; }
}
