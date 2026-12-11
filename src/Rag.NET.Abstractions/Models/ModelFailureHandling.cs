namespace Rag.NET.Models;

/// <summary>
/// What an ingest-time model step does when its model call fails with a
/// <see cref="ModelCallException"/>. Each options class that offers the choice exposes it as an
/// <c>OnModelFailure</c> property and documents what its step skips.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only a <see cref="ModelCallException"/> is handled, and a refusal that allows
/// degradation.</b> The caller's cancellation and a <see cref="CallRefusedException"/> propagate: a
/// refusal is a decision, such as a spent cost budget, and degrading past it would ingest the
/// document in a form the decision was meant to prevent. The exception is a refusal whose
/// <see cref="CallRefusedException.AllowsDegradation"/> is <see langword="true"/>, such as a spent
/// per-document call budget, which asks for fewer calls rather than none (#1106); <see cref="Skip"/>
/// handles it as a model failure. Any other exception is a defect in the step itself and
/// propagates too.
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
