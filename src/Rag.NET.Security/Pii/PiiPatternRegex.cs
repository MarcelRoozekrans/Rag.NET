using System.Text.RegularExpressions;

namespace Rag.NET.Security;

/// <summary>Compiles the patterns of <see cref="PiiDetectionOptions"/> (#1359).</summary>
/// <remarks>
/// <para>
/// A regex timeout is wall-clock time, so a machine that stalls for a second hits it on ordinary
/// text. The built-in patterns therefore have no limit, and each has a reason to be safe without one.
/// </para>
/// <para>
/// <see cref="PiiPatterns.Email"/> is the only one with unbounded repetition, which costs
/// quadratic time with backtracking, so it runs on <see cref="RegexOptions.NonBacktracking"/>. The
/// others only repeat a fixed number of times, so backtracking is linear for them. They must stay
/// on that engine: the other one skips matches of patterns such as <see cref="PiiPatterns.Phone"/>
/// (dotnet/runtime#139906), which would leave personal data in the text without an error.
/// </para>
/// <para>
/// A configured pattern keeps the backtracking engine for the same reason, and the limit because it
/// may take exponential time.
/// </para>
/// </remarks>
internal static class PiiPatternRegex
{
    private static readonly TimeSpan ConfiguredPatternLimit = TimeSpan.FromSeconds(1);

    /// <summary>Compiles <paramref name="pattern"/>, without a time limit when it is built in.</summary>
    /// <param name="pattern">The built-in or configured pattern.</param>
    internal static Regex Compile(string pattern)
    {
        const RegexOptions Options = RegexOptions.Compiled | RegexOptions.IgnoreCase;

        if (string.Equals(pattern, PiiPatterns.Email.RegexPattern, StringComparison.Ordinal))
            return new Regex(pattern, Options | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

        var builtIn = PiiPatterns.Defaults.Any(p => string.Equals(p.RegexPattern, pattern, StringComparison.Ordinal));
        return new Regex(pattern, Options, builtIn ? Regex.InfiniteMatchTimeout : ConfiguredPatternLimit);
    }
}
