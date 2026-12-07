using Microsoft.Extensions.AI;

namespace Rag.NET.Models.Options;

/// <summary>
/// Maps each <see cref="EmbeddingPurpose"/> onto the <see cref="EmbeddingGenerationOptions"/> that
/// Rag.NET passes to the embedding generator (#888). Register it with <c>UseEmbeddingPurpose</c>.
/// Without it, Rag.NET passes no options, as it always has.
/// </summary>
/// <remarks>
/// <para>
/// Rag.NET never changes the instance the hook returns, so the hook may return one cached instance
/// per purpose; concurrent calls share it. A hook that throws fails the embedding call, and the
/// failure is reported the way a failed model call at that site is.
/// </para>
/// <para>
/// The <see cref="Profile"/> names the mapping. It joins the embedding model identity that
/// embedding versioning stamps on each document, so <c>ReindexStaleAsync</c> finds documents
/// embedded before the hook was registered, or under another profile. Change the profile whenever
/// documents would embed differently: a different hook, different options from it, or different
/// prefixes on a <c>PrefixEmbeddingGenerator</c>, whose preset hook returns the same options
/// whatever the prefixes are.
/// </para>
/// </remarks>
public sealed class EmbeddingPurposeOptions
{
    /// <summary>Creates the options.</summary>
    /// <param name="profile">A non-empty name for the mapping, without <c>#</c>.</param>
    /// <param name="hook">Returns the options for a purpose, or <see langword="null"/> for none.</param>
    /// <exception cref="ArgumentException"><paramref name="profile"/> is empty, blank or contains <c>#</c>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="hook"/> is <see langword="null"/>.</exception>
    public EmbeddingPurposeOptions(string profile, Func<EmbeddingPurpose, EmbeddingGenerationOptions?> hook)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        if (profile.Contains('#', StringComparison.Ordinal))
            throw new ArgumentException("The embedding purpose profile must not contain '#'.", nameof(profile));
        ArgumentNullException.ThrowIfNull(hook);

        Profile = profile;
        Hook = hook;
    }

    /// <summary>The name of the mapping, appended to the embedding model identity.</summary>
    public string Profile { get; }

    /// <summary>Returns the options for a purpose, or <see langword="null"/> for none.</summary>
    public Func<EmbeddingPurpose, EmbeddingGenerationOptions?> Hook { get; }
}
