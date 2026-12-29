using System.Text.RegularExpressions;
using Rag.NET.DependencyInjection;
using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// The guides name the behaviors of the default chains in the order the code runs them. Three pages had
/// the order of the post-retrieval steps wrong until #1105, and nothing compared them with the code.
/// </summary>
/// <remarks>
/// Covers the default chains only: not the behaviors other <c>Use*</c> calls insert, and not claims in prose.
/// </remarks>
public sealed partial class DocumentedBehaviorOrderTests
{
    [Fact]
    public void ArchitectureGuide_ListsTheDefaultRetrievalChain() =>
        Assert.Equal(
            Names(new RetrievalPipelineBuilder().GetBehaviorTypes()),
            BehaviorsIn("architecture.md", "### Retrieval behavior chain", "```", "```"));

    [Fact]
    public void ArchitectureGuide_ListsTheDefaultIngestionChain() =>
        Assert.Equal(
            Names(new IngestionPipelineBuilder().GetBehaviorTypes()),
            BehaviorsIn("architecture.md", "### Ingestion behavior chain", "```", "```"));

    /// <summary>The page draws the steps in the order they run, the reverse of the chain's outermost first.</summary>
    [Fact]
    public void PostRetrievalGuide_DrawsItsStepsInTheOrderTheyRun()
    {
        var documented = BehaviorsIn("post-retrieval.md", "## Execution order", "```mermaid", "```");

        var expected = Names(new RetrievalPipelineBuilder().GetBehaviorTypes())
            .Reverse()
            .Where(name => documented.Contains(name, StringComparer.Ordinal))
            .ToArray();

        Assert.NotEmpty(documented);
        Assert.Equal(expected, documented);
    }

    private static string[] Names(IEnumerable<Type> behaviors) => [.. behaviors.Select(type => type.Name)];

    /// <summary>The behavior names in the first fenced block after a heading, in the order of the text.</summary>
    private static string[] BehaviorsIn(string page, string heading, string open, string close)
    {
        var text = File.ReadAllText(Path.Combine(TestProject.FindRepositoryRoot(), "docs", "guide", page));
        var section = IndexOf(text, heading, 0, page);
        var start = IndexOf(text, open, section, page) + open.Length;
        var end = IndexOf(text, close, start, page);

        return [.. BehaviorName().Matches(text[start..end]).Select(match => match.Value)];
    }

    private static int IndexOf(string text, string value, int from, string page)
    {
        var index = text.IndexOf(value, from, StringComparison.Ordinal);
        Assert.True(index >= 0, $"docs/guide/{page} no longer contains '{value}', which this test reads.");
        return index;
    }

    [GeneratedRegex(@"\b\w+Behavior\b", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BehaviorName();
}
