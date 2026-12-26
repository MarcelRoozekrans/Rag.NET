namespace Rag.NET.Security;

/// <summary>
/// Configures which PII patterns <see cref="PiiChunkSanitiser"/> detects and redacts.
/// Pre-populated with <see cref="PiiPatterns.Defaults"/>. Add or remove entries to customise.
/// </summary>
public sealed class PiiDetectionOptions
{
    /// <summary>
    /// The active PII patterns. Patterns are compiled at <see cref="PiiChunkSanitiser"/> construction time.
    /// </summary>
    public IList<PiiPattern> Patterns { get; set; } = PiiPatterns.Defaults.ToList();

    /// <summary>
    /// Whether a pattern that times out fails the document. <see langword="false"/> by default: the
    /// text is then stored <b>without any redaction</b>, and a warning is logged. Rag.NET 4.0 makes
    /// <see langword="true"/> the default.
    /// </summary>
    /// <remarks>
    /// Only a pattern you add can time out, after a second per match; the built-in ones have no time
    /// limit. With this on, the sanitiser throws <see cref="Models.SanitisationFailedException"/>, and
    /// <c>IngestAsync</c> does not store the text and returns <see cref="Models.RagError.SanitisationFailed"/>.
    /// </remarks>
    public bool FailOnTimeout { get; set; }
}
