using System.Reflection;

namespace Rag.NET.Testing;

/// <summary>
/// Resolves a container image to the exact reference, tag plus digest, pinned in
/// <c>Directory.Packages.props</c>.
/// </summary>
/// <remarks>
/// <para>
/// The pins are <c>ContainerImage</c> items in <c>Directory.Packages.props</c>, beside the package
/// versions, and Renovate bumps them there through the custom manager in <c>renovate.json</c>.
/// <c>Directory.Build.targets</c> writes each pin into the assembly as an
/// <see cref="AssemblyMetadataAttribute"/> keyed <c>ContainerImage:&lt;repository&gt;</c>, and
/// links this file into every project that sets <c>RequiresDocker</c> or
/// <c>RagNetUsesContainerImages</c>. No test names an image inline, which
/// <c>ContainerImagePinningTests</c> enforces.
/// </para>
/// <para>
/// Before #1110 every image floated on <c>:latest</c>, so a run could test against a different
/// image than the run before it with nothing in the diff to show it.
/// </para>
/// </remarks>
internal static class ContainerImages
{
    /// <summary>The prefix of the assembly metadata keys the build writes for each pin.</summary>
    internal const string MetadataKeyPrefix = "ContainerImage:";

    /// <summary>Gets the pinned reference for an image repository.</summary>
    /// <param name="repository">
    /// The repository as written in the <c>Include</c> of its <c>ContainerImage</c> item, for
    /// example <c>qdrant/qdrant</c>.
    /// </param>
    /// <returns>The reference to pull, in the form <c>repository:tag@sha256:digest</c>.</returns>
    /// <exception cref="InvalidOperationException">No pin exists for <paramref name="repository"/>.</exception>
    public static string For(string repository)
    {
        var key = MetadataKeyPrefix + repository;
        foreach (var attribute in typeof(ContainerImages).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, key, StringComparison.Ordinal) && !string.IsNullOrEmpty(attribute.Value))
            {
                return attribute.Value;
            }
        }

        throw new InvalidOperationException(
            $"No container image is pinned for '{repository}'. Add a <ContainerImage Include=\"{repository}\" " +
            "Version=\"<tag>\" Digest=\"sha256:<digest>\" /> item to Directory.Packages.props.");
    }
}
