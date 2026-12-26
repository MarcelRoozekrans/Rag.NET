using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Models;
using Rag.NET.Security;
using Xunit;

namespace Rag.NET.Security.Tests;

public class PiiChunkSanitiserTests
{
    private static PiiChunkSanitiser Sut(Action<PiiDetectionOptions>? configure = null)
    {
        var opts = new PiiDetectionOptions();
        configure?.Invoke(opts);
        return new PiiChunkSanitiser(opts, NullLogger<PiiChunkSanitiser>.Instance);
    }

    private static readonly Dictionary<string, MetadataValue> Meta =
        new(StringComparer.Ordinal) { ["file_name"] = "test.txt" };

    [Fact]
    public void Sanitise_Email_Redacted()
    {
        var result = Sut().Sanitise("Contact us at alice@example.com for help.", Meta);
        Assert.Contains("[EMAIL]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("alice@example.com", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_Phone_Redacted()
    {
        var result = Sut().Sanitise("Call us at 555-867-5309.", Meta);
        Assert.Contains("[PHONE]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("555-867-5309", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_Ssn_Redacted()
    {
        var result = Sut().Sanitise("SSN: 123-45-6789", Meta);
        Assert.Contains("[SSN]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("123-45-6789", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_CreditCard_Redacted()
    {
        var result = Sut().Sanitise("Card number 4111-1111-1111-1111 was charged.", Meta);
        Assert.Contains("[CREDIT_CARD]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("4111-1111-1111-1111", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_IpAddress_Redacted()
    {
        var result = Sut().Sanitise("Server IP is 192.168.1.1", Meta);
        Assert.Contains("[IP_ADDRESS]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.1", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_NoPii_ReturnsOriginal()
    {
        const string text = "The quick brown fox jumps over the lazy dog.";
        Assert.Equal(text, Sut().Sanitise(text, Meta));
    }

    [Fact]
    public void Sanitise_MultiplePiiInSameText_AllRedacted()
    {
        var result = Sut().Sanitise("Email alice@example.com, IP 10.0.0.1", Meta);
        Assert.Contains("[EMAIL]", result, StringComparison.Ordinal);
        Assert.Contains("[IP_ADDRESS]", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_CustomPattern_Redacted()
    {
        var result = Sut(o => o.Patterns.Add(new PiiPattern
        {
            Placeholder = "[EMPLOYEE_ID]",
            RegexPattern = @"\bEMP-\d{6}\b"
        })).Sanitise("Employee EMP-001234 is on leave.", Meta);
        Assert.Contains("[EMPLOYEE_ID]", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_RemovedBuiltIn_NotRedacted()
    {
        var email = "alice@example.com";
        var result = Sut(o => o.Patterns.Remove(PiiPatterns.Email))
            .Sanitise($"Email: {email}", Meta);
        Assert.Contains(email, result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_NullText_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, Sut().Sanitise(null!, Meta));
    }

    [Fact]
    public void Sanitise_LongTextThatNearlyMatchesAnEmail_IsStillRedacted()
    {
        // With backtracking the email pattern costs the square of the length of "a.a.a.": it hit
        // the one-second limit and the whole chunk came back unredacted (#1359).
        var nearlyAnEmail = string.Concat(Enumerable.Repeat("a.", 100_000)) + "@" + string.Concat(Enumerable.Repeat("1.", 100_000));

        var result = Sut().Sanitise($"Mail alice@example.com {nearlyAnEmail}", Meta);

        Assert.DoesNotContain("alice@example.com", result, StringComparison.Ordinal);
        Assert.StartsWith("Mail [EMAIL] ", result, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltInPatterns_HaveNoTimeLimit() =>
        Assert.All(PiiPatterns.Defaults, pattern =>
            Assert.Equal(Regex.InfiniteMatchTimeout, PiiPatternRegex.Compile(pattern.RegexPattern).MatchTimeout));

    [Theory]
    [InlineData(@"\bEMP-\d{6}\b")]
    [InlineData(@"(?<=BSN )\d{9}")]
    public void CustomPattern_KeepsATimeLimit(string pattern) =>
        Assert.Equal(TimeSpan.FromSeconds(1), PiiPatternRegex.Compile(pattern).MatchTimeout);

    [Fact]
    public void Sanitise_PhoneNumbersInProse_AllRedacted()
    {
        // RegexOptions.NonBacktracking skips all but the last of these (dotnet/runtime#139906).
        var text = string.Concat(Enumerable.Repeat("Call 555-867-5309, or see section 1.1 of 10.0. ", 50));

        Assert.DoesNotContain("555-867-5309", Sut().Sanitise(text, Meta), StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_CustomPatternWithANestedOptionalPart_RedactsEveryMatch()
    {
        // The same engine defect for a pattern a caller configures (dotnet/runtime#139906).
        var sut = Sut(o => o.Patterns = [new PiiPattern
        {
            Placeholder = "[MOBILE]",
            RegexPattern = @"(?:\+?31[\s\-]?)?0?6[\s\-]?\d{8}\b",
        }]);

        var result = sut.Sanitise("31 6 of 06-12345678, 0612345678 of +31 612345678. Kantoor 06 87654321.", Meta);

        Assert.Equal("31 6 of [MOBILE], [MOBILE] of [MOBILE]. Kantoor [MOBILE].", result);
    }

    [Fact]
    public void EmailPattern_WithoutBacktracking_FindsTheSameMatches()
    {
        // Every text of up to six of these characters, 137,256 in all.
        const string Alphabet = "a1.-@ é";
        var pattern = PiiPatterns.Email.RegexPattern;
        var backtracking = new Regex(pattern, RegexOptions.IgnoreCase, Regex.InfiniteMatchTimeout);
        var compiled = PiiPatternRegex.Compile(pattern);

        Assert.True(compiled.Options.HasFlag(RegexOptions.NonBacktracking));
        for (var length = 1; length <= 6; length++)
        {
            var text = new char[length];
            for (var n = 0; n < (int)Math.Pow(Alphabet.Length, length); n++)
            {
                for (int i = 0, rest = n; i < length; i++, rest /= Alphabet.Length)
                    text[i] = Alphabet[rest % Alphabet.Length];
                var input = new string(text);
                Assert.Equal(Spans(backtracking, input), Spans(compiled, input));
            }
        }

        static IEnumerable<(int, int)> Spans(Regex regex, string input) =>
            regex.Matches(input).Select(m => (m.Index, m.Length));
    }

    private static readonly string TextThatTimesOut = "alice@example.com " + new string('a', 60) + "!";

    private static PiiDetectionOptions SlowOptions(bool failOnTimeout) => new()
    {
        // Exponential time on a run of "a" that does not end the text.
        Patterns = [new PiiPattern { Placeholder = "[SLOW]", RegexPattern = "(?:a|aa)+$" }],
        FailOnTimeout = failOnTimeout,
    };

    [Fact]
    public void Sanitise_CustomPatternTimesOut_ReturnsTheTextAndWarnsByDefault()
    {
        var logger = new CapturingLogger();

        var result = new PiiChunkSanitiser(SlowOptions(new PiiDetectionOptions().FailOnTimeout), logger)
            .Sanitise(TextThatTimesOut, Meta);

        Assert.Equal(TextThatTimesOut, result);
        var (message, exception) = Assert.Single(logger.Entries);
        Assert.IsType<RegexMatchTimeoutException>(exception);
        Assert.Contains("FailOnTimeout", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_CustomPatternTimesOut_ThrowsWithFailOnTimeout()
    {
        var ex = Assert.Throws<SanitisationFailedException>(
            () => new PiiChunkSanitiser(SlowOptions(failOnTimeout: true)).Sanitise(TextThatTimesOut, Meta));

        Assert.IsType<RegexMatchTimeoutException>(ex.InnerException);
        Assert.Contains("[SLOW]", ex.Message, StringComparison.Ordinal);
        Assert.Contains("test.txt", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", ex.Message, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : ILogger<PiiChunkSanitiser>
    {
        public List<(string Message, Exception? Exception)> Entries { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((formatter(state, exception), exception));
    }
}
