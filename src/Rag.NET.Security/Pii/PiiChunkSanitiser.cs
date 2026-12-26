using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Telemetry;

namespace Rag.NET.Security;

public sealed partial class PiiChunkSanitiser : IChunkSanitiser
{
    private readonly ILogger<PiiChunkSanitiser> _logger;
    private readonly (Regex Regex, string Placeholder)[] _compiled;
    private readonly PiiDetectionOptions _options;

    public PiiChunkSanitiser(PiiDetectionOptions options, ILogger<PiiChunkSanitiser>? logger = null)
    {
        _logger = logger ?? NullLogger<PiiChunkSanitiser>.Instance;
        _options = options;
        _compiled = options.Patterns
            .Select(p => (
                PiiPatternRegex.Compile(p.RegexPattern),
                p.Placeholder))
            .ToArray();
    }

    public string Sanitise(string text, IReadOnlyDictionary<string, MetadataValue> metadata)
    {
        if (text is null) return string.Empty;

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.security.sanitize");
        activity?.SetRagNetTag("ragnet.security.sanitizer.type", "pii-chunk");

        var fileName = "<unknown>";
        var current = string.Empty;
        try
        {
            if (metadata.TryGetValue(ReservedMetadataKeys.FileName, out var fn))
                fileName = fn.ToString();
            var result = text;
            var matchCount = 0;
            foreach (var (regex, placeholder) in _compiled)
            {
                current = placeholder;
                result = regex.Replace(result, _ =>
                {
                    matchCount++;
                    LogPiiDetected(_logger, placeholder, fileName);
                    return placeholder;
                });
            }
            activity?.SetRagNetTag("ragnet.security.matches.count", matchCount);
            return result;
        }
        catch (RegexMatchTimeoutException ex)
        {
            if (_options.FailOnTimeout)
            {
                throw new SanitisationFailedException(
                    $"The PII pattern for '{current}' timed out on text from '{fileName}'. The document fails because "
                    + $"{nameof(PiiDetectionOptions)}.{nameof(PiiDetectionOptions.FailOnTimeout)} is on.", ex);
            }

            LogRegexTimeout(_logger, current, fileName, ex);
            return text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSanitiseFailed(_logger, ex);
            return text;
        }
    }

    [LoggerMessage(EventId = 1097036419, EventName = "log_pii_detected", Level = LogLevel.Warning,
        Message = "PII pattern '{Placeholder}' detected in chunk from '{FileName}'.")]
    private static partial void LogPiiDetected(ILogger logger, string placeholder, string fileName);

    [LoggerMessage(EventId = 1657271217, EventName = "log_regex_timeout", Level = LogLevel.Warning,
        Message = "PII pattern '{Placeholder}' timed out in chunk from '{FileName}'; the text is stored without any redaction. " +
                  "Set PiiDetectionOptions.FailOnTimeout to fail the document instead, as Rag.NET 4.0 does by default.")]
    private static partial void LogRegexTimeout(ILogger logger, string placeholder, string fileName, Exception ex);

    [LoggerMessage(EventId = 1287818186, EventName = "log_sanitise_failed", Level = LogLevel.Warning,
        Message = "PiiChunkSanitiser failed; returning original text.")]
    private static partial void LogSanitiseFailed(ILogger logger, Exception ex);
}
