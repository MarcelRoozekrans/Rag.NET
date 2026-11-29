using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Asserts that every container image a test starts is pinned to a tag plus digest in
/// <c>Directory.Packages.props</c>, that Renovate can bump each pin, and that the Docker tier in
/// <c>ci.yml</c> cannot hang for the whole job.
/// </summary>
/// <remarks>
/// #1110: on PR #1109 one Docker-tier suite printed nothing for 32 minutes until the 45-minute job
/// timeout cancelled the leg. No test had failed, nothing named the stalled test, and every image
/// the tier pulled floated on <c>:latest</c>, so the run could not even say which images it tested.
/// </remarks>
public sealed partial class ContainerImagePinningTests
{
    private const string CentralVersionsFileName = "Directory.Packages.props";

    /// <summary>
    /// Eleven images are pinned today. Far fewer means the read went wrong, and every assertion over
    /// the pins would pass vacuously.
    /// </summary>
    private const int FewestPlausiblePins = 10;

    /// <summary>
    /// The Docker tier ran in 9 minutes on main, and one suite takes about 1.5 minutes per target
    /// framework. The timeout must leave room for the rest of the 45-minute job after a dump.
    /// </summary>
    private const int LongestAcceptableHangTimeoutMinutes = 15;

    /// <summary>
    /// Images whose publisher has no version tag, so <c>latest</c> plus a digest is the only pin
    /// there is. The digest still fixes the bits; Renovate raises a PR when it moves.
    /// </summary>
    private static readonly Dictionary<string, string> LatestOnlyImages = new(StringComparer.Ordinal)
    {
        ["ghcr.io/ellerbach/azure-ai-search-simulator"] =
            "the registry publishes only the latest tag, checked 2026-11-29",
    };

    [Fact]
    public void EveryContainerImageIsPinnedToATagAndADigest()
    {
        var pins = LoadPins();
        Assert.True(pins.Count >= FewestPlausiblePins, $"Read only {pins.Count} ContainerImage items from {CentralVersionsFileName}.");

        var offenders = new List<string>();
        foreach (var pin in pins)
        {
            if (string.IsNullOrWhiteSpace(pin.Tag))
            {
                offenders.Add($"{pin.Repository}: no Version");
            }
            else if (string.Equals(pin.Tag, "latest", StringComparison.Ordinal) && !LatestOnlyImages.ContainsKey(pin.Repository))
            {
                offenders.Add($"{pin.Repository}: Version is latest, but the image publishes version tags");
            }

            if (!DigestPattern().IsMatch(pin.Digest))
            {
                offenders.Add($"{pin.Repository}: Digest '{pin.Digest}' is not sha256: plus 64 hex digits");
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"Every ContainerImage in {CentralVersionsFileName} needs a version tag and a sha256 digest, " +
            "so a run tests the same image as the run before it:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void NoTestNamesAnImageInline()
    {
        var offenders = new List<string>();
        foreach (var (relativePath, fullPath) in TestProject.EnumerateSourceFiles("tests"))
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(fullPath))
            {
                lineNumber++;
                if (InlineImagePattern().IsMatch(line))
                {
                    offenders.Add($"{relativePath}:{lineNumber.ToString(CultureInfo.InvariantCulture)}: {line.Trim()}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "These lines hand a container builder an image string. Pin the image as a ContainerImage " +
            $"item in {CentralVersionsFileName} and pass ContainerImages.For(\"<repository>\"):\n" +
            string.Join('\n', offenders));
    }

    [Fact]
    public void EveryLookupNamesAPinAndEveryPinIsLookedUp()
    {
        var pinned = LoadPins().Select(static pin => pin.Repository).ToHashSet(StringComparer.Ordinal);
        var lookedUp = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new List<string>();

        foreach (var (relativePath, fullPath) in TestProject.EnumerateSourceFiles("tests"))
        {
            foreach (Match match in LookupPattern().Matches(File.ReadAllText(fullPath)))
            {
                var repository = match.Groups["repository"].Value;
                lookedUp.Add(repository);
                if (!pinned.Contains(repository))
                {
                    unknown.Add($"{relativePath}: {repository}");
                }
            }
        }

        Assert.True(unknown.Count == 0, "These lookups name no ContainerImage pin and throw at run time:\n" + string.Join('\n', unknown));

        var unused = pinned.Where(repository => !lookedUp.Contains(repository)).Order(StringComparer.Ordinal).ToList();
        Assert.True(
            unused.Count == 0,
            "These pins are looked up nowhere, so Renovate would keep bumping images no test runs. Remove them:\n" +
            string.Join('\n', unused));
    }

    [Fact]
    public void TheBuildHandsEveryPinToTheLookup()
    {
        foreach (var pin in LoadPins())
        {
            Assert.Equal($"{pin.Repository}:{pin.Tag}@{pin.Digest}", ContainerImages.For(pin.Repository));
        }

        // Through a local, so LookupPattern does not count this deliberate miss as a lookup.
        var notPinned = "example/not-pinned";
        Assert.Throws<InvalidOperationException>(() => ContainerImages.For(notPinned));
    }

    [Fact]
    public void RenovateUpdatesEveryPin()
    {
        var root = TestProject.FindRepositoryRoot();
        var pins = LoadPins();
        var props = File.ReadAllText(Path.Combine(root, CentralVersionsFileName));

        using var renovate = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "renovate.json")));
        var managers = renovate.RootElement.TryGetProperty("customManagers", out var list)
            ? list.EnumerateArray().Where(static manager =>
                manager.TryGetProperty("managerFilePatterns", out var files) &&
                files.EnumerateArray().Any(static file => file.GetString()!.Contains(CentralVersionsFileName, StringComparison.Ordinal)) &&
                manager.TryGetProperty("datasourceTemplate", out var datasource) &&
                string.Equals(datasource.GetString(), "docker", StringComparison.Ordinal)).ToList()
            : [];
        Assert.True(managers.Count == 1, $"renovate.json needs exactly one docker custom manager over {CentralVersionsFileName}; found {managers.Count}.");

        var found = new Dictionary<string, (string Tag, string Digest)>(StringComparer.Ordinal);
        foreach (var matchString in managers[0].GetProperty("matchStrings").EnumerateArray())
        {
            foreach (Match match in new Regex(matchString.GetString()!, RegexOptions.None, TimeSpan.FromSeconds(5)).Matches(props))
            {
                found[match.Groups["depName"].Value] = (match.Groups["currentValue"].Value, match.Groups["currentDigest"].Value);
            }
        }

        foreach (var pin in pins)
        {
            Assert.True(found.TryGetValue(pin.Repository, out var seen), $"Renovate's matchStrings do not match the pin for {pin.Repository}.");
            Assert.Equal((pin.Tag, pin.Digest), seen);
        }
    }

    /// <summary>
    /// Renovate reads release timestamps from Docker Hub only, and its default minimumReleaseAgeBehaviour
    /// holds an update without one forever. A pin on any other registry must therefore be covered
    /// by a rule that sets timestamp-optional, or it never moves.
    /// </summary>
    [Fact]
    public void RenovateCanMoveEveryPinOffDockerHub()
    {
        using var renovate = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestProject.FindRepositoryRoot(), "renovate.json")));
        var optionalPrefixes = renovate.RootElement.GetProperty("packageRules").EnumerateArray()
            .Where(static rule =>
                rule.TryGetProperty("minimumReleaseAgeBehaviour", out var behaviour) &&
                string.Equals(behaviour.GetString(), "timestamp-optional", StringComparison.Ordinal) &&
                rule.TryGetProperty("matchDepNames", out _))
            .SelectMany(static rule => rule.GetProperty("matchDepNames").EnumerateArray())
            .Select(static name => name.GetString()!)
            .Where(static name => name.EndsWith("/**", StringComparison.Ordinal))
            .Select(static name => name[..^2])
            .ToList();

        var offenders = LoadPins()
            .Select(static pin => pin.Repository)
            .Where(static repository => repository.Split('/')[0].Contains('.', StringComparison.Ordinal))
            .Where(repository => !optionalPrefixes.Any(prefix => repository.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "These pins are on a registry Renovate gets no release timestamp from, and no packageRule " +
            "sets minimumReleaseAgeBehaviour to timestamp-optional for them, so Renovate would never " +
            "raise their updates:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void TheDockerTierDumpsAndStopsAHungSuite()
    {
        var arguments = DockerTierTestArguments();

        Assert.Contains("--hangdump ", arguments + " ", StringComparison.Ordinal);
        var timeout = HangTimeoutPattern().Match(arguments);
        Assert.True(timeout.Success, $"The Docker tier's test arguments set no --hangdump-timeout in minutes: '{arguments}'.");
        var minutes = int.Parse(timeout.Groups["minutes"].Value, CultureInfo.InvariantCulture);
        Assert.InRange(minutes, 1, LongestAcceptableHangTimeoutMinutes);

        var testProps = XDocument.Load(Path.Combine(TestProject.FindRepositoryRoot(), "tests", "Directory.Build.props"));
        Assert.Contains(
            testProps.Descendants("PackageReference"),
            static reference => string.Equals(reference.Attribute("Include")?.Value, "Microsoft.Testing.Extensions.HangDump", StringComparison.Ordinal));
    }

    /// <summary>
    /// Reads the <c>TestingPlatformCommandLineArguments</c> of the Docker-tier step in <c>ci.yml</c>.
    /// </summary>
    private static string DockerTierTestArguments()
    {
        var inStep = false;
        foreach (var line in File.ReadLines(TestProject.WorkflowPath("ci.yml")))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("- name:", StringComparison.Ordinal))
            {
                inStep = string.Equals(trimmed, "- name: Test (Docker tier)", StringComparison.Ordinal);
                continue;
            }

            const string Key = "TestingPlatformCommandLineArguments:";
            if (inStep && trimmed.StartsWith(Key, StringComparison.Ordinal))
            {
                return trimmed[Key.Length..].Trim();
            }
        }

        throw new InvalidOperationException("ci.yml has no 'Test (Docker tier)' step that sets TestingPlatformCommandLineArguments.");
    }

    private static List<(string Repository, string Tag, string Digest)> LoadPins()
    {
        var document = XDocument.Load(Path.Combine(TestProject.FindRepositoryRoot(), CentralVersionsFileName));
        return document.Descendants("ContainerImage")
            .Select(static item => (
                item.Attribute("Include")?.Value ?? string.Empty,
                item.Attribute("Version")?.Value ?? string.Empty,
                item.Attribute("Digest")?.Value ?? string.Empty))
            .ToList();
    }

    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.None, 1000)]
    private static partial Regex DigestPattern();

    // A builder constructor or WithImage call handed a string literal with a ':' or '/', the shape
    // every inline image took before #1110. StringBuilder and UriBuilder take such strings too.
    [GeneratedRegex(@"((?<!String|Uri)Builder|WithImage)\(\s*""[^""]*[:/][^""]*""", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex InlineImagePattern();

    [GeneratedRegex("""ContainerImages\.For\("(?<repository>[^"]+)"\)""", RegexOptions.None, 1000)]
    private static partial Regex LookupPattern();

    [GeneratedRegex(@"--hangdump-timeout (?<minutes>\d+)m(\s|$)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex HangTimeoutPattern();
}
