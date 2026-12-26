using System.Text.RegularExpressions;

namespace Rag.NET.Chunking;

/// <summary>Compiles the heading patterns a caller configures (#1350).</summary>
/// <remarks>
/// <para>
/// A regex timeout is wall-clock time, so a machine that stalls for a second fails a document that
/// has nothing wrong with it. The limit exists because a backtracking pattern can take exponential
/// time. <see cref="RegexOptions.NonBacktracking"/> takes linear time, so it needs no limit.
/// </para>
/// <para>
/// Linked into <c>Rag.NET.Chunking</c> and <c>Rag.NET.Chunking.Templates</c>: one definition, and
/// nothing added to either package's public surface.
/// </para>
/// </remarks>
internal static class HeadingPattern
{
    private static readonly TimeSpan BacktrackingLimit = TimeSpan.FromSeconds(1);

    /// <summary>Compiles <paramref name="pattern"/> without backtracking where the engine supports it.</summary>
    /// <param name="pattern">The configured pattern.</param>
    /// <param name="options">Options that apply with either engine.</param>
    /// <returns>
    /// A regex without a time limit, or one limited to a second per match for a pattern that needs
    /// backtracking, such as a lookaround or a backreference.
    /// </returns>
    internal static Regex Compile(string pattern, RegexOptions options = RegexOptions.None)
    {
        try
        {
            return new Regex(pattern, options | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, options, BacktrackingLimit);
        }
    }
}
