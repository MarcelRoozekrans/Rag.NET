using System.Text.Json;
using Xunit;

namespace Rag.NET.RepoConventions.Tests;

/// <summary>
/// Asserts that no <c>src/</c> project's <c>net10.0</c> restore graph holds a .NET runtime package
/// from the 11.x line.
/// </summary>
/// <remarks>
/// <para>
/// <c>Directory.Packages.props</c> pins the runtime packages once per target framework, so a
/// consumer on .NET 10 keeps the 10.x packages. A third-party dependency can undo that from below:
/// Npgsql 11.0.0's <c>net10.0</c> assets depend on
/// <c>Microsoft.Extensions.DependencyInjection.Abstractions</c> and
/// <c>Microsoft.Extensions.Logging.Abstractions</c> 11.0.0, and OpenTelemetry 1.21.0 does the same
/// with <c>System.Diagnostics.DiagnosticSource</c>. NuGet takes the higher transitive version
/// without a warning, the build stays green, and every .NET 10 consumer of the package is moved
/// onto 11.0. The pins alone cannot see it, so this guard reads what restore actually resolved.
/// </para>
/// <para>
/// The fix for a failure is a per-target-framework pin that keeps the <c>net10.0</c> entry on the
/// dependency's last version built against the 10.x line, plus the matching rule in
/// <c>renovate.json</c>. Delete this guard when <c>net10.0</c> leaves TargetFrameworks.
/// </para>
/// </remarks>
public sealed class RuntimePackageLineTests
{
    /// <summary>
    /// <c>src/</c> holds 75 projects today. Far fewer means the scan lost the tree.
    /// </summary>
    private const int FewestPlausibleProjects = 60;

    private static readonly string[] s_runtimePackagePrefixes =
    [
        "Microsoft.Extensions.", "System.", "Microsoft.Bcl.", "Microsoft.AspNetCore.",
    ];

    [Fact]
    public void NoNet10RestoreGraphHoldsAnElevenLineRuntimePackage()
    {
        var root = FindRepositoryRoot();
        var projects = Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories);
        Assert.True(
            projects.Length >= FewestPlausibleProjects,
            $"Found {projects.Length} projects under src/. The scan lost the tree, and the assertion " +
            "below would hold over nothing.");

        var assetsFiles = projects
            .Select(p => Path.Combine(Path.GetDirectoryName(p)!, "obj", "project.assets.json"))
            .ToList();

        // Every project is read, not a count of whichever files exist: a project skipped here is
        // the one whose graph went unchecked.
        var unread = assetsFiles
            .Where(file => !File.Exists(file) || !HasNet10Target(file))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();
        Assert.True(
            unread.Count == 0,
            "These src/ projects have no restored net10.0 graph, so this guard cannot read what they " +
            "resolve. Run `dotnet restore Rag.NET.slnx` first. A project that drops net10.0 on purpose " +
            "needs an explicit exclusion added to this guard:\n" + string.Join("\n", unread));

        var offenders = assetsFiles
            .SelectMany(file => ElevenLineRuntimePackagesOnNet10(file)
                .Select(package => $"{Path.GetRelativePath(root, file)}: {package}"))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A net10.0 restore graph holds 11.x runtime packages, so .NET 10 consumers would be moved " +
            "onto the 11.0 line. Find the dependency that pulls them in and pin its net10.0 entry in " +
            "Directory.Packages.props to its last 10.x-compatible version, with the matching " +
            "renovate.json rule:\n" + string.Join("\n", offenders));
    }

    private static bool HasNet10Target(string assetsFile)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
        foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
        {
            if (target.Name.StartsWith("net10.0", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> ElevenLineRuntimePackagesOnNet10(string assetsFile)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
        foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
        {
            if (!target.Name.StartsWith("net10.0", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var library in target.Value.EnumerateObject())
            {
                var slash = library.Name.IndexOf('/', StringComparison.Ordinal);
                var id = library.Name[..slash];
                var version = library.Name[(slash + 1)..];
                if (string.Equals(library.Value.GetProperty("type").GetString(), "package", StringComparison.Ordinal)
                    && IsRuntimePackage(id)
                    && int.Parse(version.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture) >= 11)
                {
                    yield return library.Name;
                }
            }
        }
    }

    private static bool IsRuntimePackage(string id)
    {
        foreach (var prefix in s_runtimePackagePrefixes)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Rag.NET.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Rag.NET.slnx not found above " + AppContext.BaseDirectory);
    }
}
