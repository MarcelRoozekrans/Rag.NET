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
        var documented = BehaviorsAlongTheArrows(
            Block("post-retrieval.md", "## Execution order", "```mermaid", "```"));

        var expected = Names(new RetrievalPipelineBuilder().GetBehaviorTypes())
            .Reverse()
            .Where(name => documented.Contains(name, StringComparer.Ordinal))
            .ToArray();

        Assert.NotEmpty(documented);
        Assert.Equal(expected, documented);
    }

    private static string[] Names(IEnumerable<Type> behaviors) => [.. behaviors.Select(type => type.Name)];

    /// <summary>The behavior names in the first fenced block after a heading, in the order of the text.</summary>
    private static string[] BehaviorsIn(string page, string heading, string open, string close) =>
        [.. BehaviorName().Matches(Block(page, heading, open, close)).Select(match => match.Value)];

    /// <summary>
    /// The behavior names along the arrows of a diagram, which decide the drawn order. The order in which
    /// the nodes are declared does not. Fails unless the arrows form one path.
    /// </summary>
    private static string[] BehaviorsAlongTheArrows(string diagram)
    {
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in diagram.Split('\n').Where(line => line.Contains("-->", StringComparison.Ordinal)))
        {
            var ids = line.Split("-->", StringSplitOptions.TrimEntries);
            for (var i = 1; i < ids.Length; i++)
                Assert.True(next.TryAdd(ids[i - 1], ids[i]), $"'{ids[i - 1]}' has more than one arrow out of it.");
        }

        var labels = NodeWithBehavior().Matches(diagram)
            .ToDictionary(match => match.Groups["id"].Value, match => match.Groups["name"].Value, StringComparer.Ordinal);

        var path = new List<string>();
        var node = Assert.Single(next.Keys.Except(next.Values, StringComparer.Ordinal));
        for (var steps = 0; steps <= next.Count; steps++)
        {
            path.Add(node);
            if (!next.TryGetValue(node, out var following))
                break;
            node = following;
        }

        Assert.Equal(next.Count + 1, path.Count);
        Assert.All(labels.Keys, id => Assert.Contains(id, path, StringComparer.Ordinal));
        return [.. path.Where(labels.ContainsKey).Select(id => labels[id])];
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

    [GeneratedRegex(@"^\s*(?<id>\w+)\[""(?<name>\w+Behavior)\b", RegexOptions.ExplicitCapture | RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NodeWithBehavior();
}
