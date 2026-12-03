using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Pins a push timeout long enough for the largest package onto every <c>dotnet nuget push</c> in
/// <c>ci.yml</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> <c>dotnet nuget push</c> gives up on one package after 300 seconds by
/// default. Two releases stopped partway on it: 3.0.1 on <c>Rag.NET.Parsers.Pdf</c> after 57 of 74
/// packages, and 3.1.1 on <c>Rag.NET.Mcp.Tool</c> after 69. Each needed a re-run of the publish
/// job to push the rest.
/// </para>
/// <para>
/// The rehearsal pushes against a local feed carry the same flag, so the command rehearsed on every
/// push stays the command that publishes.
/// </para>
/// </remarks>
public sealed class NuGetPushTimeoutTests
{
    private const string Push = "dotnet nuget push \"artifacts/packages/*.nupkg\"";

    [Fact]
    public void EveryPushWaitsLongEnoughForTheLargestPackage()
    {
        var pushes = PushCommands(File.ReadLines(TestProject.WorkflowPath("ci.yml")));

        Assert.True(
            pushes.Count >= 3,
            $"ci.yml runs {pushes.Count} push(es) of artifacts/packages; expected the two rehearsals " +
            "and the nuget.org push. Either the workflow changed shape or this test is stale.");
        foreach (var push in pushes)
        {
            Assert.Contains("--skip-duplicate", push, StringComparison.Ordinal);
            Assert.Contains("--timeout 1200", push, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AFlagInALaterStepDoesNotCountForThePushBeforeIt()
    {
        string[] workflow =
        [
            "        run: |",
            "          dotnet nuget push \"artifacts/packages/*.nupkg\" \\",
            "            --source https://api.nuget.org/v3/index.json \\",
            "            --skip-duplicate",
            "      - name: Later step",
            "        run: printf '%s\\n' '--timeout 1200'",
        ];

        var push = Assert.Single(PushCommands(workflow));

        Assert.DoesNotContain("--timeout", push, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns each <c>dotnet nuget push</c> of <c>artifacts/packages</c> as one command: its line
    /// joined with the lines a trailing backslash continues it onto, and nothing after.
    /// </summary>
    internal static List<string> PushCommands(IEnumerable<string> workflowLines)
    {
        var pushes = new List<string>();
        List<string>? current = null;

        foreach (var line in workflowLines.Select(line => line.Trim()))
        {
            if (current is null && !line.StartsWith(Push, StringComparison.Ordinal))
            {
                continue;
            }

            current ??= [];
            var continues = line.EndsWith('\\');
            current.Add((continues ? line[..^1] : line).Trim());
            if (!continues)
            {
                pushes.Add(string.Join(' ', current));
                current = null;
            }
        }

        if (current is not null)
        {
            pushes.Add(string.Join(' ', current));
        }

        return pushes;
    }
}
