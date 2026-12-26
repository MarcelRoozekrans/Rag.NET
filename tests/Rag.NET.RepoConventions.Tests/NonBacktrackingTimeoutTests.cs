using System.Text.RegularExpressions;
using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Keeps every <c>[GeneratedRegex]</c> on <c>RegexOptions.NonBacktracking</c> free of a time limit
/// it did not ask for (#1359).
/// </summary>
/// <remarks>
/// The generator cannot emit code for that engine, so it creates a <c>Regex</c> at run time, and
/// without an explicit timeout that takes the host's <c>REGEX_DEFAULT_MATCH_TIMEOUT</c>. A stalled
/// machine then fails a match on an engine that needs no limit. .NET reads the default once per
/// process, so no test can set it reliably; this reads the source instead.
/// </remarks>
public sealed partial class NonBacktrackingTimeoutTests
{
    [Fact]
    public void AGeneratedRegexWithoutBacktracking_SetsAnInfiniteTimeout()
    {
        var root = TestProject.FindRepositoryRoot();
        var obj = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}";
        var declarations = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(obj, StringComparison.Ordinal))
            .SelectMany(file => HasInfiniteTimeout(File.ReadAllText(file))
                .Select(infinite => (File: Path.GetRelativePath(root, file), Infinite: infinite)))
            .ToList();

        Assert.True(declarations.Count >= 10, $"Only {declarations.Count} declarations found; the scan lost the tree.");
        var offenders = declarations.Where(d => !d.Infinite)
            .Select(d => d.File).Distinct(StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0,
            $"Add 'matchTimeoutMilliseconds: -1' after RegexOptions.NonBacktracking in: {string.Join(", ", offenders)}.");
    }

    [Theory]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.NonBacktracking)]", false)]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.NonBacktracking)\n]", false)]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.NonBacktracking\n    )\n]", false)]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase)]", false)]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.NonBacktracking,\n    matchTimeoutMilliseconds: -1)\n]", true)]
    public void TheScan_FindsADeclarationHoweverItIsLaidOut(string source, bool infinite) =>
        Assert.Equal([infinite], HasInfiniteTimeout(source));

    /// <summary>One entry per declaration in <paramref name="source"/>: whether it sets the timeout.</summary>
    private static IEnumerable<bool> HasInfiniteTimeout(string source) =>
        NonBacktrackingAttribute().Matches(source)
            .Select(match => match.Groups["tail"].Value.Contains("matchTimeoutMilliseconds: -1", StringComparison.Ordinal));

    [GeneratedRegex(@"RegexOptions\.NonBacktracking(?<tail>[^)\]]*)\)\s*\]", RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: -1)]
    private static partial Regex NonBacktrackingAttribute();
}
