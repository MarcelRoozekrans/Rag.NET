using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.GraphRag.Tests;

/// <summary>A retrieval guard that drops every chunk a predicate matches, as RBAC does.</summary>
/// <param name="drop">Which chunks the caller may not see.</param>
internal sealed class DroppingGuard(Func<TextChunk, bool> drop) : IRetrievalGuard
{
    /// <summary>Every chunk text the guard was shown, in order.</summary>
    public List<string> Inspected { get; } = [];

    public IReadOnlyList<SearchResult> Inspect(IReadOnlyList<SearchResult> results)
    {
        var kept = new List<SearchResult>(results.Count);
        foreach (var result in results)
        {
            Inspected.Add(result.Chunk.Text);
            if (!drop(result.Chunk))
            {
                kept.Add(result);
            }
        }

        return kept;
    }
}
