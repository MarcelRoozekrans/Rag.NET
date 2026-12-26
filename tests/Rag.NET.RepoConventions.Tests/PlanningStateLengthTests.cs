using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Asserts that <c>docs/planning/STATE.md</c> stays short enough to read in full.
/// </summary>
/// <remarks>
/// A session that resumes work reads this file first and needs only the current position. Every
/// session added an entry and none removed one, so by 2026-12-26 the file held 3,850 lines, most
/// of them about work finished months before.
/// </remarks>
public sealed class PlanningStateLengthTests
{
    private const string StateRelativePath = "docs/planning/STATE.md";

    private const string ArchiveRelativePath = "docs/planning/STATE-archive.md";

    private const int MaximumLines = 200;

    [Fact]
    public void TheStateFileHoldsOnlyCurrentWork()
    {
        var path = Path.Combine(TestProject.FindRepositoryRoot(), StateRelativePath);

        var lines = File.ReadAllLines(path).Length;

        Assert.True(
            lines <= MaximumLines,
            $"{StateRelativePath} has {lines} lines and may have {MaximumLines}. Move the entries " +
            $"about finished work, unchanged, to the top of {ArchiveRelativePath}, below its " +
            "introduction, and keep the current position and what is still open.");
    }
}
