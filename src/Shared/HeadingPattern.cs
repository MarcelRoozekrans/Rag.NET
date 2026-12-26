using System.Text.RegularExpressions;

namespace Rag.NET.Chunking;

/// <summary>Compiles the heading patterns of the chunking strategies (#1350, #1359).</summary>
/// <remarks>
/// <para>
/// A regex timeout is wall-clock time, so a machine that stalls for a second fails a document that
/// has nothing wrong with it. The limit exists because a backtracking pattern can take exponential
/// time. <see cref="RegexOptions.NonBacktracking"/> takes linear time and needs no limit, but it
/// misses matches for some patterns (dotnet/runtime#138416 and #139906). So only the built-in
/// patterns, which were checked to match the same with it, run without a limit. A configured
/// pattern keeps the backtracking engine and the limit.
/// </para>
/// <para>
/// Linked into <c>Rag.NET.Chunking</c> and <c>Rag.NET.Chunking.Templates</c>: one definition, and
/// nothing added to either package's public surface.
/// </para>
/// </remarks>
internal static class HeadingPattern
{
    /// <summary>The default patterns of <c>UseBookChunking</c>, one per level.</summary>
    internal static readonly string[] BookDefaults =
    [
        @"^\s*(?:#\s+|CHAPTER\b|Chapter\b)",
        @"^\s*(?:##\s+|PART\b|Part\b|SECTION\b|Section\b)",
    ];

    /// <summary>The default patterns of <c>UseLegalChunking</c>, one per level.</summary>
    internal static readonly string[] LegalDefaults =
    [
        @"^\s*\d+\.\s",
        @"^\s*\d+\.\d+\s",
        @"^\s*\d+\.\d+\.\d+\s",
    ];

    private static readonly TimeSpan ConfiguredPatternLimit = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Compiles <paramref name="pattern"/>: without backtracking and without a time limit when it is
    /// one of the built-in patterns, otherwise with backtracking and a limit of a second per match.
    /// </summary>
    /// <param name="pattern">The built-in or configured pattern.</param>
    /// <param name="options">Options that apply with either engine.</param>
    internal static Regex Compile(string pattern, RegexOptions options = RegexOptions.None) =>
        BookDefaults.Contains(pattern, StringComparer.Ordinal) || LegalDefaults.Contains(pattern, StringComparer.Ordinal)
            ? new Regex(pattern, options | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout)
            : new Regex(pattern, options, ConfiguredPatternLimit);
}
