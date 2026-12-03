using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Pins a bounded container wait, and a readable hang dump, onto every workflow step that starts
/// Testcontainers suites.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> #1128: the Azure AI Search suite hung on net10.0 until the 10-minute hang
/// dump killed it. Testcontainers 4.17 gives a wait strategy one hour by default, so a container
/// that never logs its ready message keeps <c>StartAsync</c> polling long after the hang dump fires,
/// and the leg reports a hang instead of the container that never came up.
/// <c>TESTCONTAINERS_WAIT_STRATEGY_TIMEOUT</c> bounds every wait strategy that sets no timeout of
/// its own, in every suite at once.
/// </para>
/// <para>
/// The hang dump of that run was a mini dump. It holds no managed heap, so it could show that no
/// thread was running test code but not which await never finished. A heap dump can.
/// </para>
/// </remarks>
public sealed class ContainerWaitTimeoutTests
{
    /// <summary>The steps that run suites declaring <c>RequiresDocker</c>.</summary>
    public static TheoryData<string, string> StepsThatStartContainers => new()
    {
        { "ci.yml", "Test (Docker tier)" },
        { "nightly.yml", "Test (LLM tier)" },
    };

    /// <summary>A container that never becomes ready must fail the step, not hang it.</summary>
    [Theory]
    [MemberData(nameof(StepsThatStartContainers))]
    public void EveryStepThatStartsContainersBoundsTheWait(string workflow, string stepName)
    {
        var step = TestProject.ReadWorkflowStep(TestProject.WorkflowPath(workflow), stepName);

        Assert.False(
            string.IsNullOrEmpty(step),
            $"{workflow} has no step named '{stepName}', so this guard is asserting nothing. " +
            "Either the step was renamed or this test is stale.");
        Assert.Contains("TESTCONTAINERS_WAIT_STRATEGY_TIMEOUT: \"00:03:00\"", step, StringComparison.Ordinal);
    }

    /// <summary>The hang dump must hold the heap, so a hung await can be found in it.</summary>
    [Fact]
    public void TheDockerTierHangDumpHoldsTheHeap()
    {
        var step = TestProject.ReadWorkflowStep(TestProject.WorkflowPath("ci.yml"), "Test (Docker tier)");

        Assert.Contains("--hangdump-type Heap", step, StringComparison.Ordinal);
        Assert.DoesNotContain("--hangdump-type Mini", step, StringComparison.Ordinal);
    }
}
