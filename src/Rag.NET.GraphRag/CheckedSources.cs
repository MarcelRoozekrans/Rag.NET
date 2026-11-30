using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>The source chunks that were read, and those the caller may see after the guards ran.</summary>
/// <param name="read">Provenance ids of every chunk the lookup returned.</param>
/// <param name="permitted">Permitted chunks by provenance id, redacted as the guards left them.</param>
internal sealed class CheckedSources(IReadOnlySet<string> read, IReadOnlyDictionary<string, TextChunk> permitted)
{
    /// <summary>Nothing could be read, so nothing is permitted.</summary>
    public static CheckedSources None { get; } = new(
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, TextChunk>(StringComparer.Ordinal));

    /// <summary>Permitted chunks by provenance id.</summary>
    public IReadOnlyDictionary<string, TextChunk> Permitted { get; } = permitted;

    /// <summary>Judges an item by its sources: at least one, every one read, every one permitted.</summary>
    /// <param name="ids">The item's source chunk ids.</param>
    /// <param name="first">
    /// The first permitted source when the item is permitted, for presenting the item's own text to
    /// the guards; otherwise <see langword="null"/>.
    /// </param>
    /// <returns>The verdict. Anything but <see cref="GraphItemAccess.Permitted"/> hides the item.</returns>
    public GraphItemAccess Judge(IReadOnlyList<string> ids, out TextChunk? first)
    {
        first = null;
        if (ids.Count == 0)
        {
            return GraphItemAccess.Uncheckable;
        }

        var denied = false;
        TextChunk? candidate = null;
        for (var i = 0; i < ids.Count; i++)
        {
            if (!read.Contains(ids[i]))
            {
                return GraphItemAccess.Uncheckable;
            }

            if (Permitted.TryGetValue(ids[i], out var chunk))
            {
                candidate ??= chunk;
            }
            else
            {
                denied = true;
            }
        }

        if (denied)
        {
            return GraphItemAccess.Denied;
        }

        first = candidate;
        return GraphItemAccess.Permitted;
    }
}
