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
        var commands = TestProject.ReadWorkflowCommands(TestProject.WorkflowPath("ci.yml"));

        var pushes = commands.Split(Push, StringSplitOptions.None).Skip(1).ToList();

        Assert.True(
            pushes.Count >= 3,
            $"ci.yml runs {pushes.Count} push(es) of artifacts/packages; expected the two rehearsals " +
            "and the nuget.org push. Either the workflow changed shape or this test is stale.");
        foreach (var push in pushes)
        {
            // The flags of one push end where the next shell statement starts.
            var flags = push.Split([" if ", " for ", " after=", " echo "], StringSplitOptions.None)[0];
            Assert.Contains("--skip-duplicate", flags, StringComparison.Ordinal);
            Assert.Contains("--timeout 1200", flags, StringComparison.Ordinal);
        }
    }
}
