namespace Rag.NET.Models;

/// <summary>
/// Thrown by <c>UseCallBudgets</c> with <c>Strict</c> on, instead of calling the model, when a chat
/// call is made outside any <see cref="LlmCallScope"/> (#1106). It does not allow degradation: an
/// unbudgeted call is a wiring defect to fix, not a cap to degrade past.
/// </summary>
public sealed class UnbudgetedCallException()
    : CallRefusedException(
        "A chat call was made outside any LlmCallScope, and UseCallBudgets is strict. Rag.NET opens a scope for " +
        "each query, document and rebuild; a call outside one did not come from a Rag.NET operation. Open a scope " +
        "around it with LlmCallScope.BeginQuery, BeginDocument or BeginUncapped, or turn Strict off.");
