using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using Xunit;

namespace Rag.NET.PackageValidation.Tests;

/// <summary>
/// Validates the <c>.nupkg</c> files that <c>dotnet pack Rag.NET.slnx</c> actually produced.
/// </summary>
/// <remarks>
/// <para>
/// These checks are the only guard there is. Phase 4.1's Task 1 measured that <c>dotnet pack</c>
/// enforces none of its metadata: a missing licence, authors, URLs or tags emits nothing at all, a
/// missing README is a codeless advisory that fails nothing, and a missing description silently
/// ships as the literal string <c>"Package Description"</c>. The SDK's own <c>NU5xxx</c> surface
/// covers only structural defects (a file named by <c>PackageReadmeFile</c> but not packed, an
/// invalid version, a licence expression that does not parse) — everything asserted here is
/// enforced nowhere else.
/// </para>
/// <para>
/// The tests read <c>artifacts/packages</c> under the repository root and skip when it does not
/// exist, because on the CI matrix legs (and on a fresh checkout) nothing has packed. That skip
/// cannot rot into permanent green: <see cref="WorkflowWiringTests"/> runs unconditionally and
/// pins ci.yml to pack into exactly this directory and then run exactly this project.
/// </para>
/// </remarks>
public sealed class ProducedPackageTests
{
    /// <summary>
    /// What every Source Link URL in a shipped assembly must start with: this repository's raw
    /// content on GitHub. A map to a fork or another repository would send F12 to the wrong source.
    /// </summary>
    private const string ExpectedSourceLinkPrefix = "https://raw.githubusercontent.com/MarcelRoozekrans/Rag.NET/";

    /// <summary>
    /// The shippable set: the 67 packable projects under <c>src/</c> (68 minus
    /// <c>Rag.NET.Benchmarks.Quality</c>, which declares <c>IsPackable=false</c>). The
    /// decomposition arithmetic from the previous baseline of 70: plus three extracted satellites
    /// (<c>Rag.NET.Storage.Sqlite</c>, <c>Rag.NET.Resilience</c>, <c>Rag.NET.Caching</c>), minus
    /// seven packages the merges retired — Word/Excel/PowerPoint parsers became
    /// <c>Rag.NET.Parsers.Office</c> (3 gone, 1 new), the four Graph connectors became
    /// <c>Rag.NET.DataProviders.Microsoft365</c> (4 gone, 1 new), and Chunking.TokenAware plus
    /// Chunking.Semantic folded into the existing <c>Rag.NET.Chunking</c> (2 gone, 0 new) — so
    /// 70 + 3 − 7 = 66 as of Phase 4.1 — plus one more satellite Phase 4.4's Task 9 extracted,
    /// <c>Rag.NET.Telemetry</c> (the OpenTelemetry SDK wiring core stays free of). So
    /// 70 + 3 − 7 + 1 = 67, and Phase 4.6 added two more — <c>Rag.NET.Hosting</c> (the
    /// configuration-driven pipeline wiring both executables share) and <c>Rag.NET.Cli</c> (the
    /// <c>ragnet</c> tool built on it) — so 69; and Milestone 4's close added
    /// <c>Rag.NET.VectorStores.Redis</c> (issue #86), so <b>70</b>, measured by an actual
    /// <c>dotnet pack</c> of the solution. Exact on
    /// both sides deliberately — fewer means a project silently dropped out of the solution,
    /// which is precisely how <c>Rag.NET.WebSearch.Tavily.Tests</c> went unbuilt and untested for
    /// an unknown period; more means something unshippable is packing, which is how the sample
    /// and benchmark projects inflated the count before Task 1b. Adding or removing a package is
    /// a deliberate act; update this constant in the same commit.
    /// <para>
    /// <b>71 → 72 on 2026-08-25</b>: <c>Rag.NET.Security.Audit.Sqlite</c>, split out of
    /// <c>Rag.NET.Security</c> so that package stops shipping a native SQLite binary to
    /// everyone using <c>UseChunkSanitiser</c>, <c>UseRbac</c> or <c>UsePiiDetection</c>
    /// (#339). Verified by an actual <c>dotnet pack</c> of the solution, which produced 72.
    /// </para>
    /// <para>
    /// <b>72 → 73 on 2026-09-06</b>: <c>Rag.NET.Mcp.AspNetCore</c>, split out for the same reason
    /// as the line above — <c>Rag.NET.Mcp</c> must not reference
    /// <c>ModelContextProtocol.AspNetCore</c>, because that would force a web framework on every
    /// consumer hosting MCP tools in a non-web process. It ships the guarded HTTP transport that
    /// closes #198, where following the documented setup produced an unauthenticated remote
    /// <b>write</b> surface. Verified by an actual <c>dotnet pack</c> of the solution, which
    /// produced 73.
    /// </para>
    /// <para>
    /// <b>73 → 74 on 2026-10-21</b>: <c>Rag.NET.Parsers.AzureDocumentIntelligence</c>, a parser
    /// for TIFF and HEIF scans and other formats Azure Document Intelligence reads (#824). It is a
    /// package of its own, not part of <c>Rag.NET.Parsers.Pdf.AzureDocumentIntelligence</c>,
    /// because a consumer who only wants TIFF scans must not have to install PdfPig; the PDF OCR
    /// engine references it instead and delegates to its shared analyzer.
    /// </para>
    /// </summary>
    private const int ExpectedPackageCount = 74;

    /// <summary>
    /// What NuGet ships when a project declares no <c>Description</c>. Not a warning, not an
    /// error — the published package simply says this. Measured by Phase 4.1's Task 1.
    /// </summary>
    private const string SdkPlaceholderDescription = "Package Description";

    private const string ExpectedRepositoryUrl = "https://github.com/MarcelRoozekrans/Rag.NET";

    [Fact]
    public void ExactlyTheShippableSetIsPacked()
    {
        var packages = DiscoverPackages();

        Assert.True(
            packages.Count == ExpectedPackageCount,
            $"dotnet pack produced {packages.Count} packages, expected exactly " +
            $"{ExpectedPackageCount}. Fewer means a src/ project dropped out of the solution and " +
            "its package silently stopped shipping; more means something unshippable is packing " +
            "again, as samples/ and benchmarks/ did before Task 1b. If the shippable set really " +
            "changed, update ExpectedPackageCount in the same commit as the project.");
    }

    [Fact]
    public void EveryPackageDeclaresTheLicenceTheRepositoryShipsUnder()
    {
        // Both halves, so the two cannot drift apart: the repository's LICENSE file is MIT, and
        // every package must say the same thing in the machine-readable field nuget.org displays.
        var licenseFile = Path.Combine(FindRepositoryRoot(), "LICENSE");

        Assert.True(
            File.Exists(licenseFile),
            "The repository has no LICENSE file at its root, so there is nothing for the " +
            "packages' licence expression to match.");

        var firstLine = File.ReadLines(licenseFile).First().Trim();
        Assert.True(
            string.Equals(firstLine, "MIT License", StringComparison.Ordinal),
            $"LICENSE no longer starts with 'MIT License' (found '{firstLine}'). Every package " +
            "declares <license type=\"expression\">MIT</license>; if the repository relicensed, " +
            "Directory.Build.props and this test must change with it, deliberately.");

        foreach (var package in DiscoverPackages())
        {
            var license = ReadNuspecElement(package, "license");

            Assert.True(
                string.Equals(license, "MIT", StringComparison.Ordinal),
                $"{Path.GetFileName(package)} declares licence expression '{license}', expected " +
                "'MIT'. dotnet pack emits nothing at all for a missing licence — this check is " +
                "the only thing standing between an unlicensed package and nuget.org.");
        }
    }

    [Fact]
    public void EveryPackageCarriesTheReadmeItNames()
    {
        // PackageReadmeFile only names a file; packing it is a separate act, and forgetting the
        // second half is a codeless advisory that fails nothing. Task 1 shipped exactly that
        // defect, so this asserts the file is inside the package, not merely named by it.
        foreach (var package in DiscoverPackages())
        {
            var readme = ReadNuspecElement(package, "readme");
            Assert.True(
                string.Equals(readme, "README.md", StringComparison.Ordinal),
                $"{Path.GetFileName(package)} names '{readme}' as its readme, expected " +
                "'README.md' from Directory.Build.props.");

            Assert.True(
                HasEntry(package, static entry => string.Equals(entry, "README.md", StringComparison.Ordinal)),
                $"{Path.GetFileName(package)} names README.md but does not contain it. " +
                "PackageReadmeFile without the Pack=\"true\" item is a codeless advisory; the " +
                "package would reach nuget.org with no readme at all.");
        }
    }

    [Fact]
    public void EveryPackageCarriesTheBrandIcon()
    {
        // Same two halves as the readme above — PackageIcon names a file, packing it is a separate
        // act — plus the bytes: the packed icon must be assets/brand/icon-128.png, the raster
        // docs/design/LOGO.md records, not some other file that happens to be called icon.png.
        var expected = File.ReadAllBytes(
            Path.Combine(FindRepositoryRoot(), "assets", "brand", "icon-128.png"));

        foreach (var package in DiscoverPackages())
        {
            var name = Path.GetFileName(package);
            var icon = ReadNuspecElement(package, "icon");
            Assert.True(
                string.Equals(icon, "icon.png", StringComparison.Ordinal),
                $"{name} names '{icon}' as its icon, expected 'icon.png' from Directory.Build.props.");

            using var archive = ZipFile.OpenRead(package);
            var entry = archive.GetEntry("icon.png");
            if (entry is null)
            {
                Assert.Fail($"{name} names icon.png but does not contain it.");
            }

            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            Assert.True(
                PackageReadmeTests.BytesEqual(buffer.ToArray(), expected),
                $"{name} packs an icon.png that is not assets/brand/icon-128.png.");
        }
    }

    [Fact]
    public void EveryPackageDescribesItself()
    {
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in DiscoverPackages())
        {
            var name = Path.GetFileName(package);
            var description = ReadNuspecElement(package, "description")?.Trim();

            Assert.False(
                string.IsNullOrEmpty(description),
                $"{name} has an empty description. dotnet pack does not enforce this; " +
                "nuget.org would simply show nothing.");

            Assert.False(
                string.Equals(description, SdkPlaceholderDescription, StringComparison.OrdinalIgnoreCase),
                $"{name} shipped the SDK placeholder \"{SdkPlaceholderDescription}\" — the " +
                "string dotnet pack substitutes, without warning, when a project declares no " +
                "Description.");

            Assert.False(
                descriptions.TryGetValue(description!, out var earlier),
                $"{name} and {earlier} ship the same description: \"{description}\". A " +
                "description two packages share is boilerplate describing neither.");

            descriptions[description!] = name;
        }
    }

    [Fact]
    public void EveryPackageRecordsItsRepositoryAndCommit()
    {
        foreach (var package in DiscoverPackages())
        {
            var name = Path.GetFileName(package);
            var repository = ReadNuspecRepository(package);

            Assert.True(
                string.Equals(repository.Url, ExpectedRepositoryUrl, StringComparison.Ordinal),
                $"{name} records repository URL '{repository.Url}', expected " +
                $"'{ExpectedRepositoryUrl}'. Without it nobody can get from the package back to " +
                "the source.");

            Assert.True(
                !string.IsNullOrEmpty(repository.Commit),
                $"{name} records no repository commit. The SDK's SourceLink stamps one whenever " +
                "pack runs inside a git checkout, so an empty commit means the package was built " +
                "from sources no one can identify — unbuildable-from-source is not shippable.");
        }
    }

    [Fact]
    public void EveryPackageShipsItsSymbolsInsideItsAssemblies()
    {
        // The PDB is embedded in each DLL (DebugType=embedded in Directory.Build.props), not
        // shipped as a separate .snupkg. Visual Studio and Rider read an embedded PDB with no extra
        // setting; a .snupkg is only fetched when the NuGet.org symbol server is enabled, which is
        // off by default, so F12 into this library showed decompiled code (#1030). dotnet pack says
        // nothing when a DLL has no PDB, so this reads each shipped assembly's debug directory
        // rather than trusting the property. No exemption for the DotnetTool packages: their
        // assemblies sit under tools/ and are checked exactly like lib/.
        //
        // A PDB being there is not enough for F12 to land in the source: an embedded PDB with no
        // Source Link map, or with the runner's paths, still shows decompiled code. So each assembly
        // must also be a deterministic build, and on a CI build, which is the only one that
        // writes /_/ document roots, carry a Source Link map that sends every document to this
        // repository. A local pack skips those two checks, because it is not a CI build.
        var continuousIntegrationBuild = string.Equals(
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS"),
            "true",
            StringComparison.Ordinal);

        foreach (var package in DiscoverPackages())
        {
            var name = Path.GetFileName(package);
            var assemblies = 0;

            using var archive = ZipFile.OpenRead(package);
            foreach (var entry in archive.Entries)
            {
                if (!IsShippedAssembly(entry.FullName))
                {
                    continue;
                }

                assemblies++;

                // PEReader needs a seekable stream; a zip entry stream is not, so copy it first.
                using var buffer = new MemoryStream();
                using (var stream = entry.Open())
                {
                    stream.CopyTo(buffer);
                }

                buffer.Position = 0;
                var problems = EmbeddedPdbInspector.FindProblems(
                    buffer,
                    ExpectedSourceLinkPrefix,
                    continuousIntegrationBuild);

                Assert.True(
                    problems.Count == 0,
                    $"{name} ships {entry.FullName}, which {string.Join("; which ", problems)}. " +
                    "Without an embedded, deterministic PDB whose Source Link map points at this " +
                    "repository, F12 into this library shows decompiled code. DebugType=embedded " +
                    "and ContinuousIntegrationBuild in Directory.Build.props produce it.");
            }

            Assert.True(
                assemblies > 0,
                $"{name} contains no assemblies under lib/ or tools/, so there is nothing to " +
                "hold an embedded PDB against. NoPackageIsEmpty reports the same shape.");
        }
    }

    [Fact]
    public void NoPackageShipsASeparateSymbolPackage()
    {
        // A .snupkg beside the .nupkg means IncludeSymbols or SymbolPackageFormat crept back into
        // the build. It would not break anything — the embedded PDB still wins in the debugger —
        // but it would push a second copy of the symbols to nuget.org for no consumer to read, and
        // the symbol server it needs is the very setting this change exists to make unnecessary.
        var directory = Path.Combine(FindRepositoryRoot(), "artifacts", "packages");

        // DiscoverPackages skips when nothing has packed; do the same before reading the folder.
        _ = DiscoverPackages();

        var symbolPackages = Directory
            .EnumerateFiles(directory, "*.snupkg", SearchOption.TopDirectoryOnly)
            .Select(static file => Path.GetFileName(file))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            symbolPackages.Count == 0,
            $"artifacts/packages holds {symbolPackages.Count} symbol package(s): " +
            $"{string.Join(", ", symbolPackages.Take(5))}. dotnet pack does not clear that folder, so " +
            "they may be left from an older pack: delete the folder and pack again. If they come " +
            "back, IncludeSymbols or SymbolPackageFormat is set somewhere; remove it, because the " +
            "symbols live inside each DLL as an embedded PDB.");
    }

    [Fact]
    public void EveryPackageCarriesTheVersionGitVersionDerives()
    {
        // The version is derived by GitVersion (GitVersion.yml, the pinned local tool) and
        // handed to pack as -p:Version — see ci.yml's derive steps. Every failure mode of that
        // wiring is silent: no GitVersion.yml, no derive step, no -p:Version flag, an empty
        // value — each packs the SDK default 1.0.0 and exits 0. So this test re-derives the
        // version here, after the pack, and reads what the packages actually say. Asserting
        // "not 1.0.0" instead was considered and rejected: the day a tag makes 1.0.0 the real
        // derived version, that assertion fails the release itself.
        var packages = DiscoverPackages();
        var derived = DeriveVersionFromGitHistory();
        var versions = new List<string>(packages.Count);
        foreach (var package in packages)
        {
            // Null lands as empty, which can never match the derived MajorMinorPatch, so a
            // package with no version element falls through to the assertion below rather
            // than being mistaken for staleness.
            versions.Add(ReadNuspecElement(package, "version") ?? string.Empty);
        }

        Assert.SkipWhen(
            IsAnotherBranchsPack(versions, derived),
            $"artifacts/packages holds a consistent '{(versions.Count > 0 ? versions[0] : string.Empty)}' " +
            $"build while GitVersion derives '{derived}' here. GitVersion takes the prerelease " +
            "label from the BRANCH NAME, so every branch switch invalidates the directory without " +
            "anything being wrong with it. Nothing was validated, because nothing current was " +
            "packed. Repack with: dotnet pack Rag.NET.slnx -c Release -o artifacts/packages " +
            "-p:Version=\"$(dotnet dotnet-gitversion --output json --show-variable SemVer)\". CI " +
            "always packs on the commit it checks, so this skip cannot fire there. See #587.");

        foreach (var package in packages)
        {
            var version = ReadNuspecElement(package, "version");

            Assert.True(
                string.Equals(version, derived, StringComparison.Ordinal),
                $"{Path.GetFileName(package)} carries version '{version}' but GitVersion " +
                $"derives '{derived}' for this commit. Either the pack ran without " +
                "-p:Version (the SDK default 1.0.0 is silent), or the packages were packed on " +
                "a different commit than this test is checking. Repack with the two steps ci.yml " +
                "runs: the id listing piped into .github/scripts/package-baselines.sh, then " +
                "dotnet pack Rag.NET.slnx -c Release -o artifacts/packages -p:Version=<derived> " +
                "-p:RagNetPackageBaselines=\"$PWD/artifacts/package-baselines.props\" (after " +
                "`dotnet tool restore`).");
        }
    }

    [Fact]
    public void EveryProducedPackageWasValidatedOrIsUnpublished()
    {
        var packages = DiscoverPackages();
        var propsPath = Path.Combine(FindRepositoryRoot(), "artifacts", "package-baselines.props");

        Assert.True(
            File.Exists(propsPath),
            $"'{propsPath}' does not exist although packages were produced. The lookup step " +
            "writes it before the pack; without it package validation is off for every package.");

        var accounted = ReadAccountedPackageIds(propsPath);

        foreach (var package in packages)
        {
            var id = ReadNuspecElement(package, "id");

            Assert.True(
                id is not null && accounted.Contains(id),
                $"{Path.GetFileName(package)} has neither a baseline PropertyGroup nor a " +
                "RagNetUnpublishedPackage item in artifacts/package-baselines.props: it was " +
                "packed without its public API being checked against anything.");
        }
    }

    /// <summary>
    /// Reads the package ids the baseline lookup accounted for: validated ones carry a
    /// <c>PropertyGroup</c> conditioned on the id, unpublished ones a
    /// <c>RagNetUnpublishedPackage</c> item.
    /// </summary>
    /// <param name="propsPath">The absolute path of the generated props file.</param>
    /// <returns>The accounted package ids, compared case-insensitively.</returns>
    private static HashSet<string> ReadAccountedPackageIds(string propsPath)
    {
        var accounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in XDocument.Load(propsPath).Descendants())
        {
            if (string.Equals(element.Name.LocalName, "RagNetUnpublishedPackage", StringComparison.Ordinal) &&
                element.Attribute("Include")?.Value is { } include)
            {
                _ = accounted.Add(include);
            }
            else if (string.Equals(element.Name.LocalName, "PropertyGroup", StringComparison.Ordinal) &&
                     element.Attribute("Condition")?.Value.Split('\'') is { Length: >= 4 } parts)
            {
                // Condition="'$(PackageId)' == '<id>'" splits to "", "$(PackageId)", " == ", "<id>".
                _ = accounted.Add(parts[3]);
            }
        }

        return accounted;
    }

    [Fact]
    public void NoPackageIsEmpty()
    {
        // A .nupkg with neither lib/ nor tools/ is metadata wrapped around nothing — the shape a
        // misconfigured project produces while exiting 0.
        foreach (var package in DiscoverPackages())
        {
            Assert.True(
                HasEntry(package, static entry =>
                    entry.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) ||
                    entry.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)),
                $"{Path.GetFileName(package)} contains no lib/ and no tools/ entries: it is a " +
                "package of pure metadata. Almost certainly a project misconfiguration that " +
                "dotnet pack was happy to ship.");
        }
    }

    /// <summary>
    /// Finds the produced packages, or skips when nothing has packed — see the class remarks for
    /// why that skip cannot become permanent.
    /// </summary>
    /// <returns>The absolute paths of the <c>.nupkg</c> files.</returns>
    internal static IReadOnlyList<string> DiscoverPackages()
    {
        var directory = Path.Combine(FindRepositoryRoot(), "artifacts", "packages");

        Assert.SkipWhen(
            !Directory.Exists(directory),
            $"'{directory}' does not exist: nothing has packed. Produce it with " +
            "the two steps ci.yml's pack-validate job runs before this project: the id listing " +
            "piped into .github/scripts/package-baselines.sh, then `dotnet pack Rag.NET.slnx " +
            "-c Release -o artifacts/packages -p:Version=<derived> " +
            "-p:RagNetPackageBaselines=\"$PWD/artifacts/package-baselines.props\"`. " +
            "WorkflowWiringTests pins that wiring so this skip cannot rot silently.");

        // The pattern does not match .snupkg files: their extension only ends in the same letters.
        var packages = new List<string>(
            Directory.EnumerateFiles(directory, "*.nupkg", SearchOption.TopDirectoryOnly));
        packages.Sort(StringComparer.Ordinal);
        return packages;
    }

    /// <summary>
    /// Runs the pinned GitVersion tool against the repository and returns the SemVer it
    /// derives — the same command ci.yml's derive steps run, so the comparison in
    /// <see cref="EveryPackageCarriesTheVersionGitVersionDerives"/> is against the wiring's
    /// own source of truth rather than a copy of its rules.
    /// </summary>
    /// <returns>The derived semantic version, for example <c>0.1.0-preview.1496</c>.</returns>
    /// <summary>
    /// Whether the packed versions are a consistent build of another branch rather than a defect.
    /// </summary>
    /// <param name="versions">Every produced package's declared version.</param>
    /// <param name="derived">What GitVersion derives for the current commit.</param>
    /// <returns><see langword="true"/> only when staleness explains the mismatch.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why this distinction is worth drawing.</b> GitVersion takes the prerelease label from the
    /// branch name, so switching branches invalidates <c>artifacts/packages</c> wholesale — six
    /// times in one day's work, each costing a full repack of 73 packages to satisfy a check about
    /// something the branch never touched. Reporting routine staleness as a failure trains a reader
    /// to repack reflexively, which is the habit that makes a real mismatch easy to miss. #587.
    /// </para>
    /// <para>
    /// <b>What it deliberately does not excuse.</b> The defect this guard exists for is a pack that
    /// silently fell back to the SDK default <c>1.0.0</c>, and <c>1.0.0</c> differs in
    /// <c>MajorMinorPatch</c> rather than only in the prerelease label, so it still fails. So does
    /// any set whose versions disagree with each other — one package carrying a different version
    /// from its siblings is a real defect however it arose, and is never staleness.
    /// </para>
    /// <para>
    /// <b>CI is unaffected.</b> Both workflows pack on the commit they then check, so the versions
    /// match and this returns <see langword="false"/> there. The relaxation is local only.
    /// </para>
    /// </remarks>
    internal static bool IsAnotherBranchsPack(IReadOnlyList<string> versions, string derived)
    {
        if (versions.Count == 0)
        {
            return false;
        }

        var first = versions[0];
        foreach (var version in versions)
        {
            if (!string.Equals(version, first, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (string.Equals(first, derived, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(
            MajorMinorPatchOf(first), MajorMinorPatchOf(derived), StringComparison.Ordinal);
    }

    /// <summary>Takes the version up to its prerelease label.</summary>
    /// <param name="version">A semantic version.</param>
    /// <returns>The <c>Major.Minor.Patch</c> portion.</returns>
    private static string MajorMinorPatchOf(string version)
    {
        var dash = version.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? version : version[..dash];
    }

    private static string DeriveVersionFromGitHistory()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = FindRepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("dotnet-gitversion");
        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("--show-variable");
        startInfo.ArgumentList.Add("SemVer");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Process.Start returned null for dotnet.");

        var output = process.StandardOutput.ReadToEnd().Trim();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(
            process.ExitCode == 0,
            $"`dotnet dotnet-gitversion` exited {process.ExitCode}: {error}. The tool is " +
            "pinned in .config/dotnet-tools.json; run `dotnet tool restore` first. Without a " +
            "derivable version there is nothing to hold the packed version against.");

        Assert.False(
            string.IsNullOrEmpty(output),
            "GitVersion exited 0 but printed no version — nothing to hold the packed version " +
            "against.");

        return output;
    }

    private static string? ReadNuspecElement(string packagePath, string localName)
    {
        var nuspec = ReadNuspec(packagePath);

        foreach (var element in nuspec.Descendants())
        {
            if (string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal))
            {
                return element.Value;
            }
        }

        return null;
    }

    private static (string? Url, string? Commit) ReadNuspecRepository(string packagePath)
    {
        foreach (var element in ReadNuspec(packagePath).Descendants())
        {
            if (string.Equals(element.Name.LocalName, "repository", StringComparison.Ordinal))
            {
                return (element.Attribute("url")?.Value, element.Attribute("commit")?.Value);
            }
        }

        return (null, null);
    }

    internal static XDocument ReadNuspec(string packagePath)
    {
        using var archive = ZipFile.OpenRead(packagePath);

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) &&
                !entry.FullName.Contains('/', StringComparison.Ordinal))
            {
                using var stream = entry.Open();
                return XDocument.Load(stream);
            }
        }

        throw new InvalidOperationException(
            $"'{packagePath}' contains no root-level .nuspec entry — it is not a NuGet package.");
    }

    /// <summary>
    /// Whether a package entry is an assembly the package ships: a <c>.dll</c> under <c>lib/</c>
    /// or <c>tools/</c>. Satellite resource assemblies and reference assemblies carry no code to
    /// debug, so <c>ref/</c> and <c>*.resources.dll</c> are not held to the embedded-PDB rule.
    /// </summary>
    /// <param name="entryName">The entry's full name inside the package.</param>
    /// <returns><see langword="true"/> for an assembly that must carry an embedded PDB.</returns>
    private static bool IsShippedAssembly(string entryName)
    {
        if (!entryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            entryName.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Only this repository's own assemblies are held to the rule. A DotnetTool package carries
        // its dependencies under tools/, and those are other people's builds.
        var file = Path.GetFileName(entryName);
        if (!file.StartsWith("Rag.NET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return entryName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) ||
               entryName.StartsWith("tools/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasEntry(string packagePath, Func<string, bool> predicate)
    {
        using var archive = ZipFile.OpenRead(packagePath);

        foreach (var entry in archive.Entries)
        {
            if (predicate(entry.FullName))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Walks up from <see cref="AppContext.BaseDirectory"/> to the directory holding
    /// <c>Rag.NET.slnx</c>. Duplicated from <c>Rag.NET.RepoConventions.Tests</c> deliberately —
    /// this project references nothing in the repository; see the csproj comment.
    /// </summary>
    /// <returns>The absolute path of the repository root.</returns>
    /// <exception cref="InvalidOperationException">The solution file was not found.</exception>
    internal static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Rag.NET.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            $"Could not find 'Rag.NET.slnx' in any ancestor of '{AppContext.BaseDirectory}'. " +
            "The package-validation tests read the working tree at run time and cannot run without it.");
    }
}
