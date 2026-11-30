using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.GraphRag.Tests;

/// <summary>A guard that rewrites each chunk's text, or drops the chunk when the map returns null.</summary>
/// <param name="map">The text to keep for a chunk, or <see langword="null"/> to drop it.</param>
internal sealed class MappingGuard(Func<TextChunk, string?> map) : IRetrievalGuard
{
    public IReadOnlyList<SearchResult> Inspect(IReadOnlyList<SearchResult> results)
    {
        var kept = new List<SearchResult>(results.Count);
        foreach (var result in results)
        {
            if (map(result.Chunk) is { } text)
            {
                kept.Add(result with { Chunk = result.Chunk with { Text = text } });
            }
        }

        return kept;
    }
}
