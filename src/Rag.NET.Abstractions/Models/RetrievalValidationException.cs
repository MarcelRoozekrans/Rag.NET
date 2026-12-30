namespace Rag.NET.Models;

/// <summary>
/// Carries the failures of a <see cref="RagError.ValidationFailed"/> through <c>AskAsync</c> and
/// <c>AskStreamingAsync</c>, which return no <c>Result</c>. It is the inner exception of the
/// <see cref="InvalidOperationException"/> they throw, so a server can answer that the request was wrong
/// and name the options.
/// </summary>
/// <param name="failures">What the retrieval rejected.</param>
internal sealed class RetrievalValidationException(IReadOnlyList<ValidationFailure> failures)
    : Exception(string.Join("; ", failures.Select(f => $"{f.PropertyName}: {f.ErrorMessage}")))
{
    /// <summary>What the retrieval rejected.</summary>
    internal IReadOnlyList<ValidationFailure> Failures { get; } = failures;
}
