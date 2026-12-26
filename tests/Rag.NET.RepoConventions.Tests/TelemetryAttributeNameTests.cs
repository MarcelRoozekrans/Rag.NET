using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Every attribute and metric tag the shipped source sets is prefixed <c>ragnet.</c>, or belongs
/// to an OpenTelemetry convention (#1072).
/// </summary>
/// <remarks>
/// The product-line conventions give each product a prefix, so one product can read what another
/// records. Until 4.0.0 <c>SetRagNetTag</c> and <c>AddRagNetTag</c> also write the name without the
/// prefix, for anyone who reads the names used before; call sites only ever spell the new one.
/// </remarks>
public sealed partial class TelemetryAttributeNameTests
{
    /// <summary>Far fewer than the source holds; below it the scan has stopped matching.</summary>
    private const int FewestPlausibleTags = 100;

    [Fact]
    public void EveryTagIsPrefixedOrDefinedByAnOpenTelemetryConvention()
    {
        var found = 0;
        var offenders = new List<string>();

        foreach (var (relativePath, fullPath) in TestProject.EnumerateSourceFiles("src"))
        {
            var source = File.ReadAllText(fullPath);
            foreach (Match match in TagCall().Matches(source))
            {
                found++;
                var name = match.Groups["name"].Value;
                var viaHelper = match.Groups["helper"].Success;
                if (name.StartsWith("ragnet.", StringComparison.Ordinal)
                    || (!viaHelper && IsConventionName(name)))
                {
                    continue;
                }

                var line = source.AsSpan(0, match.Index).Count('\n') + 1;
                offenders.Add(string.Create(CultureInfo.InvariantCulture, $"{relativePath}:{line} sets \"{name}\""));
            }
        }

        Assert.True(
            found >= FewestPlausibleTags,
            string.Create(CultureInfo.InvariantCulture,
                $"Found only {found} tags in src, expected at least {FewestPlausibleTags}: the scan no longer matches."));
        Assert.True(
            offenders.Count == 0,
            "A tag Rag.NET defines itself starts with \"ragnet.\"; see docs/reference/opentelemetry.md. "
            + string.Join("; ", offenders));
    }

    private static bool IsConventionName(string name) =>
        name.StartsWith("gen_ai.", StringComparison.Ordinal)
        || string.Equals(name, "error.type", StringComparison.Ordinal);

    [GeneratedRegex(
        @"(?:\.(?:SetTag|AddTag|(?<helper>SetRagNetTag|AddRagNetTag))|KeyValuePair<string, object\?>)\(\s*""(?<name>[^""]+)""",
        RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking)]
    private static partial Regex TagCall();
}
