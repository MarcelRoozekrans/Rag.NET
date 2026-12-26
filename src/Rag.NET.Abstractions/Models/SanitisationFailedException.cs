using Rag.NET.Abstractions;

namespace Rag.NET.Models;

/// <summary>
/// Thrown by an <see cref="IChunkSanitiser"/> that could not sanitise a text and is configured to
/// fail rather than return it unsanitised, as <c>PiiDetectionOptions.FailOnTimeout</c> does.
/// </summary>
/// <remarks>
/// <c>IngestAsync</c> reports it as <see cref="RagError.SanitisationFailed"/>. Do not catch it to carry on with the text: that would store what the
/// configuration says must not be stored (#1359).
/// </remarks>
public sealed class SanitisationFailedException : Exception
{
    /// <summary>Creates the exception with a generic message. Prefer one that says what failed.</summary>
    public SanitisationFailedException()
        : base("A text could not be sanitised.")
    {
    }

    /// <summary>Creates the exception with a message saying what failed and on which text.</summary>
    /// <param name="message">What failed, without quoting the text itself.</param>
    public SanitisationFailedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with the failure that caused it.</summary>
    /// <param name="message">What failed, without quoting the text itself.</param>
    /// <param name="innerException">The failure, such as a regex match timeout.</param>
    public SanitisationFailedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
