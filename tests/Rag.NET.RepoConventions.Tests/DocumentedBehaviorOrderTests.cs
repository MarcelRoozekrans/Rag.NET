using System.Text.RegularExpressions;
using Rag.NET.DependencyInjection;
using Rag.NET.Retrieval.Behaviors;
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

    /// <summary>
    /// The page draws every step from reranking outwards, in the order they run: the reverse of the chain,
    /// which lists the outermost first.
    /// </summary>
    [Fact]
    public void PostRetrievalGuide_DrawsItsStepsInTheOrderTheyRun()
    {
        var chain = new RetrievalPipelineBuilder().GetBehaviorTypes().ToList();
        var outermost = chain.IndexOf(typeof(LostInTheMiddleBehavior));
        var innermost = chain.IndexOf(typeof(RerankingBehavior));

        Assert.Equal(
            Names(chain.GetRange(outermost, innermost - outermost + 1)).Reverse().ToArray(),
            BehaviorsAlongTheArrows(Block("post-retrieval.md", "## Execution order", "```mermaid", "```")));
    }

    private static string[] Names(IEnumerable<Type> behaviors) => [.. behaviors.Select(type => type.Name)];

    /// <summary>The behavior names in the first fenced block after a heading, in the order of the text.</summary>
    private static string[] BehaviorsIn(string page, string heading, string open, string close) =>
        [.. BehaviorName().Matches(Block(page, heading, open, close)).Select(match => match.Value)];

    /// <summary>The behavior names along the arrows of a diagram, which decide the drawn order.</summary>
    /// <remarks>
    /// Reads one form only, and fails on anything else rather than skip it: nodes as <c>ID["label"]</c>,
    /// each on its own line, and all arrows on one line that names each node once.
    /// </remarks>
    private static string[] BehaviorsAlongTheArrows(string diagram)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var arrows = new List<string>();

        foreach (var line in diagram.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("flowchart ", StringComparison.Ordinal) || line.StartsWith("style ", StringComparison.Ordinal))
                continue;

            var node = Node().Match(line);
            if (node.Success)
                labels.Add(node.Groups["id"].Value, node.Groups["label"].Value);
            else
                arrows.Add(line);
        }

        var path = Assert.Single(arrows).Split(" --> ");
        Assert.Equal(labels.Keys.Order(StringComparer.Ordinal), path.Order(StringComparer.Ordinal));

        return [.. path.SelectMany(id => BehaviorName().Matches(labels[id])).Select(match => match.Value)];
    }

    /// <summary>The text of the first fenced block after a heading.</summary>
    private static string Block(string page, string heading, string open, string close)
    {
        var text = File.ReadAllText(Path.Combine(TestProject.FindRepositoryRoot(), "docs", "guide", page));
        var section = IndexOf(text, heading, 0, page);
        var start = IndexOf(text, open, section, page) + open.Length;
        var end = IndexOf(text, close, start, page);

        return text[start..end];
    }

    private static int IndexOf(string text, string value, int from, string page)
    {
        var index = text.IndexOf(value, from, StringComparison.Ordinal);
        Assert.True(index >= 0, $"docs/guide/{page} no longer contains '{value}', which this test reads.");
        return index;
    }

    [GeneratedRegex(@"\b\w+Behavior\b", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BehaviorName();

    [GeneratedRegex(@"^(?<id>\w+)\[""(?<label>[^""]*)""\]$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Node();
}
