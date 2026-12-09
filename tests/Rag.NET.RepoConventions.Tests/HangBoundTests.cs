using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Asserts that neither test tier in <c>ci.yml</c> can hang for the whole job without naming a test,
/// and that the job still has time to upload the dump after one does.
/// </summary>
/// <remarks>
/// <para>
/// #1110: on PR #1109 one Docker-tier suite printed nothing for 32 minutes until the 45-minute job
/// timeout cancelled the leg, with no test named. The Docker tier got a hang dump and a step timeout.
/// </para>
/// <para>
/// #1216: the fast tier had neither. On PR #1214 the net11.0 run of <c>Rag.NET.GraphRag.Tests</c>
/// printed nothing for 37 minutes until the job timeout cancelled the leg, again with no test named.
/// A cancelled job runs no <c>failure()</c> step, so a step timeout must end a hang before the job
/// limit does, and the job limit must leave room for both tiers to hit theirs.
/// </para>
/// </remarks>
public sealed partial class HangBoundTests
{
    private const string Workflow = "ci.yml";
    private const string FastTier = "Test (fast tier)";
    private const string DockerTier = "Test (Docker tier)";
    private const string UploadStep = "Upload hang dumps";

    /// <summary>
    /// A whole suite takes about 1.5 minutes per target framework, so a longer hang timeout only
    /// delays the report and eats into the job's time for the rest.
    /// </summary>
    private const int LongestAcceptableHangTimeoutMinutes = 15;

    /// <summary>
    /// Checkout, .NET setup, the NuGet cache, restore and build: 3 to 5 minutes on main, measured on
    /// 2026-12-09 over three runs on both legs.
    /// </summary>
    private const int SetupMinutes = 5;

    /// <summary>
    /// The upload of a heap dump, the coverage gate and the Codecov upload, after a hang.
    /// </summary>
    private const int ReportingMinutes = 5;

    /// <summary>
    /// The longest a tier took on main, measured on 2026-12-09 over three runs on both legs: the fast
    /// tier 5 to 8 minutes, the Docker tier 9 to 10. A hang that starts in the tier's last suite
    /// fires its dump this long plus the hang timeout after the step starts.
    /// </summary>
    public static TheoryData<string, int> Tiers => new()
    {
        { FastTier, 8 },
        { DockerTier, 10 },
    };

    /// <summary>The steps that run test suites.</summary>
    public static TheoryData<string> TierSteps => new() { FastTier, DockerTier };

    /// <summary>Each tier must dump and kill a hung test app, and the dump must hold the heap.</summary>
    [Theory]
    [MemberData(nameof(TierSteps))]
    public void EveryTierDumpsAndStopsAHungSuite(string stepName)
    {
        var arguments = TestArguments(stepName);

        Assert.Contains("--hangdump ", arguments + " ", StringComparison.Ordinal);
        Assert.InRange(HangTimeoutMinutes(stepName), 1, LongestAcceptableHangTimeoutMinutes);
        // A mini dump of the #1128 hang showed every thread idle and could not show which await
        // never finished; a heap dump can.
        Assert.Contains("--hangdump-type Heap", arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("--hangdump-type Mini", arguments, StringComparison.Ordinal);

        var testProps = XDocument.Load(Path.Combine(TestProject.FindRepositoryRoot(), "tests", "Directory.Build.props"));
        Assert.Contains(
            testProps.Descendants("PackageReference"),
            static reference => string.Equals(reference.Attribute("Include")?.Value, "Microsoft.Testing.Extensions.HangDump", StringComparison.Ordinal));
    }

    /// <summary>
    /// A tier's step timeout must outlast a hang in its last suite, or the step dies before the dump
    /// is written and the run names no test.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tiers))]
    public void EveryTierStepOutlastsAHangInItsLastSuite(string stepName, int longestMeasuredMinutes)
    {
        var stepTimeout = TimeoutMinutes(Step(stepName));
        var needed = longestMeasuredMinutes + HangTimeoutMinutes(stepName);

        Assert.True(
            stepTimeout >= needed,
            $"'{stepName}' has timeout-minutes {stepTimeout}. A hang in its last suite fires the dump " +
            $"after about {needed} minutes, so the step would end first and the dump would never be written.");
    }

    /// <summary>
    /// The job limit must leave room for both tiers to run to their step timeouts and for the dump
    /// upload after them. A cancelled job runs no <c>failure()</c> step.
    /// </summary>
    [Fact]
    public void TheJobOutlastsBothTierTimeoutsAndTheUpload()
    {
        var jobTimeout = JobTimeoutMinutes("build-test");
        var fast = TimeoutMinutes(Step(FastTier));
        var docker = TimeoutMinutes(Step(DockerTier));
        var needed = SetupMinutes + fast + docker + ReportingMinutes;

        Assert.True(
            jobTimeout >= needed,
            $"build-test has timeout-minutes {jobTimeout}, but setup ({SetupMinutes}), the fast tier ({fast}), " +
            $"the Docker tier ({docker}) and the reporting steps ({ReportingMinutes}) need {needed}. " +
            "A hang in both tiers would let the job limit cancel the leg before the dump upload ran.");
    }

    /// <summary>
    /// A failed or timed-out fast tier must not keep the Docker tier from running. A step without an
    /// <c>if:</c> status function gets an implicit <c>success()</c>, so before #1216 a fast-tier hang
    /// also skipped every Docker suite. A cancelled run still skips it.
    /// </summary>
    [Fact]
    public void TheDockerTierRunsAfterAFailedFastTier()
    {
        var condition = Step(DockerTier).Split(Environment.NewLine).Single(static line => line.StartsWith("if:", StringComparison.Ordinal));

        Assert.Contains("!cancelled()", condition, StringComparison.Ordinal);
        Assert.Contains("matrix.os == 'ubuntu-latest'", condition, StringComparison.Ordinal);
    }

    /// <summary>
    /// The fast tier runs on both legs, so both legs upload their dumps, each under its own name,
    /// from a path that holds the results directory of both tiers.
    /// </summary>
    [Fact]
    public void BothLegsUploadTheDumpsOfBothTiers()
    {
        var upload = Step(UploadStep);

        var condition = upload.Split(Environment.NewLine).Single(static line => line.StartsWith("if:", StringComparison.Ordinal));
        Assert.Contains("failure()", condition, StringComparison.Ordinal);
        Assert.DoesNotContain("matrix.os", condition, StringComparison.Ordinal);
        Assert.DoesNotContain("runner.os", condition, StringComparison.Ordinal);

        // upload-artifact refuses a second artifact of the same name in one run, so a fixed name
        // would fail the second leg's upload.
        Assert.Contains("name: hang-dumps-${{ matrix.os }}", upload, StringComparison.Ordinal);
        Assert.Contains("path: tests/*/bin/Release/**/TestResults/*_hang.dmp", upload, StringComparison.Ordinal);

        foreach (var tier in new[] { FastTier, DockerTier })
        {
            Assert.Contains("--results-directory \"$(dirname \"$project\")/bin/Release/", Step(tier), StringComparison.Ordinal);
        }
    }

    private static string Step(string stepName)
    {
        var step = TestProject.ReadWorkflowStep(TestProject.WorkflowPath(Workflow), $"- name: {stepName}");
        Assert.False(
            string.IsNullOrEmpty(step),
            $"{Workflow} has no step named '{stepName}', so this guard is asserting nothing. " +
            "Either the step was renamed or this test is stale.");
        return step;
    }

    private static string TestArguments(string stepName)
    {
        const string Key = "TestingPlatformCommandLineArguments:";
        var line = Step(stepName).Split(Environment.NewLine).SingleOrDefault(static line => line.StartsWith(Key, StringComparison.Ordinal));
        Assert.True(line is not null, $"'{stepName}' sets no {Key}");
        return line[Key.Length..].Trim();
    }

    private static int HangTimeoutMinutes(string stepName)
    {
        var arguments = TestArguments(stepName);
        var match = HangTimeoutPattern().Match(arguments);
        Assert.True(match.Success, $"'{stepName}' sets no --hangdump-timeout in minutes: '{arguments}'.");
        return int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture);
    }

    private static int TimeoutMinutes(string step)
    {
        var match = TimeoutPattern().Match(step);
        Assert.True(match.Success, $"This step sets no timeout-minutes:\n{step}");
        return int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Reads a job's own <c>timeout-minutes</c>, the one indented at the job's level.</summary>
    private static int JobTimeoutMinutes(string job)
    {
        var inJob = false;
        foreach (var line in File.ReadLines(TestProject.WorkflowPath(Workflow)))
        {
            if (line.StartsWith("  ", StringComparison.Ordinal) && !line.StartsWith("   ", StringComparison.Ordinal) && line.TrimEnd().EndsWith(':'))
            {
                inJob = string.Equals(line.Trim(), job + ":", StringComparison.Ordinal);
                continue;
            }

            if (inJob && line.StartsWith("    timeout-minutes:", StringComparison.Ordinal))
            {
                return int.Parse(line["    timeout-minutes:".Length..].Trim(), CultureInfo.InvariantCulture);
            }
        }

        throw new InvalidOperationException($"{Workflow} has no job '{job}' with a timeout-minutes of its own.");
    }

    [GeneratedRegex(@"--hangdump-timeout (?<minutes>\d+)m(\s|$)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex HangTimeoutPattern();

    [GeneratedRegex(@"^timeout-minutes: (?<minutes>\d+)\s*$", RegexOptions.ExplicitCapture | RegexOptions.Multiline, 1000)]
    private static partial Regex TimeoutPattern();
}
