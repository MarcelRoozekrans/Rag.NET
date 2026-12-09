namespace Rag.NET.Models;

/// <summary>
/// What an ingest-time model step does when its model call fails with a
/// <see cref="ModelCallException"/>. Each options class that offers the choice exposes it as an
/// <c>OnModelFailure</c> property and documents what its step skips.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only a <see cref="ModelCallException"/> is handled.</b> The caller's cancellation and a
/// <see cref="CallRefusedException"/> always propagate: a refusal is a decision, such as a spent
/// cost budget, and degrading past it would ingest the document in a form the decision was meant
/// to prevent. Any other exception is a defect in the step itself and propagates too.
/// </para>
/// <para>
/// <b>The default is <see cref="Throw"/> everywhere.</b> A skipped step leaves the document stored
/// without what the step would have added, which a caller should opt in to knowingly.
/// </para>
/// </remarks>
public enum ModelFailureHandling
{
    /// <summary>The failure propagates and the document's ingestion fails. The default.</summary>
    Throw = 0,

    /// <summary>
    /// The failure is logged as a warning, whatever the step produced so far is discarded, and the
    /// document continues through the pipeline without the step's output.
    /// </summary>
    Skip = 1,
}
